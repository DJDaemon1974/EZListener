using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace EZListener.Core;

/// <summary>
/// The player's state and behaviour, independent of any window: the three sockets, the REST
/// client, the audio engine, the signed-in user and what is on air. Every event and every
/// collection change happens on the UI thread.
/// </summary>
public sealed class PlayerCore : IDisposable
{
    private const int MaxActivity = 300;
    private const int MaxChat = 300;
    private const int MaxAlerts = 200;

    private sealed class StationState
    {
        public Track? NowPlaying;
        public Track? NextUp;
        public string PlaylistNow = "";
        public string RequestQueue = "";
        public int Sequence;
    }

    private readonly Dispatcher _ui;
    private readonly Dictionary<int, StationState> _stations = [];
    private readonly DispatcherTimer _sessionTimer;
    private bool _wantLive;
    private bool _stationSocketWasReady;
    private int _liveRetries;
    private bool _disposed;

    // How far the server's clock is ahead of ours. Server epochs (StartedAt, TimeStamp) are
    // turned into local time with it, or a skewed PC clock shifts the display and the clock.
    private TimeSpan _serverAhead;
    private bool _serverAheadKnown;

    public Settings Settings { get; }
    public EricadeApi Api { get; } = new();
    public AudioPlayer Audio { get; } = new();
    public StationDataSocket StationSocket { get; } = new();
    public ChatSocket Chat { get; }
    public AdminDataSocket Admin { get; }

    public ObservableCollection<Station> Stations { get; } = [];
    public ObservableCollection<ActivityItem> Activity { get; } = [];
    public ObservableCollection<ChatMessage> ChatMessages { get; } = [];
    public ObservableCollection<AdminAlert> Alerts { get; } = [];

    public int StationId { get; private set; }
    public bool PodcastMode { get; private set; }
    public Track? CurrentTrack { get; private set; }
    public UserSession? User { get; private set; }
    public ChatReady? ChatInfo { get; private set; }
    public int ChatUsers { get; private set; }
    public bool ChatCanSend { get; private set; }
    public bool? DiscordConnected { get; private set; }
    public int UnreadChat { get; set; }
    public int UnreadAlerts { get; set; }

    /// <summary>The display should be redrawn (track, state, sockets, user…).</summary>
    public event Action? Changed;

    /// <summary>A new track started on the station being listened to (not a replay or a station switch).</summary>
    public event Action<Track>? TrackStarted;

    /// <summary>Something the tray should tell the user: title, text, isWarning.</summary>
    public event Action<string, string, bool>? Notify;

    /// <summary>The chat server refused something: a sentence for the chat window.</summary>
    public event Action<string>? ChatError;

    public PlayerCore(Settings settings)
    {
        Settings = settings;
        _ui = Dispatcher.CurrentDispatcher;
        StationId = settings.StationID <= 0 ? 1 : settings.StationID;
        Audio.Volume = (float)(settings.Volume / 100.0);

        Stations.Add(new Station { StationID = 1, Name = "24/7 tracked music", StreamUrl = "https://radio.ericade.net/sc/stream/1/" });
        Stations.Add(new Station { StationID = 2, Name = "Best of ERICADE.radio", StreamUrl = "" });

        Chat = new ChatSocket(ct => Api.ChatTicketAsync(User?.UserToken ?? throw new ApiException("Sign in to chat.", 401), ct));
        Admin = new AdminDataSocket(ct => Api.AdminTicketAsync(User?.UserToken ?? throw new ApiException("Sign in first.", 401), ct));
        Chat.Origin = Admin.Origin = settings.WebSocketOrigin;

        StationSocket.StateChanged += () => Ui(OnStationSocketStateChanged);
        StationSocket.Event += e => Ui(() => OnStationEvent(e));

        Chat.StateChanged += () => Ui(RaiseChanged);
        Chat.Ready += r => Ui(() => OnChatReady(r));
        Chat.Message += m => Ui(() => OnChatMessage(m));
        Chat.History += h => Ui(() => MergeChatHistory(h));
        Chat.Reactions += (id, r) => Ui(() => OnChatReactions(id, r));
        Chat.Users += n => Ui(() => { ChatUsers = n; RaiseChanged(); });
        Chat.You += (_, _, canSend) => Ui(() => { ChatCanSend = canSend; RaiseChanged(); });
        Chat.Bridge += up => Ui(() => { DiscordConnected = up; RaiseChanged(); });
        Chat.Error += (code, message, retry) => Ui(() =>
            ChatError?.Invoke(retry > 0 ? $"{message} (wait {retry} s)" : message.Length > 0 ? message : code));
        Chat.LoginRequired += () => Ui(() => _ = VerifySessionAsync());

        Admin.StateChanged += () => Ui(RaiseChanged);
        Admin.Alert += a => Ui(() => OnAdminAlert(a));
        Admin.Ready += (_, _) => Ui(() => _ = LoadAlertHistoryAsync());

        Audio.StateChanged += () => Ui(RaiseChanged);
        Audio.Ended += reachedEnd => Ui(() => OnAudioEnded(reachedEnd));

        _sessionTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _sessionTimer.Tick += (_, _) => _ = KeepSessionFreshAsync();
    }

    public Station? CurrentStation => Stations.FirstOrDefault(s => s.StationID == StationId);
    public Track? NextUp => PodcastMode ? null : StateOf(StationId).NextUp;
    public string PlaylistNow => PodcastMode ? "" : StateOf(StationId).PlaylistNow;
    public string RequestQueue => StateOf(StationId).RequestQueue;

    /// <summary>
    /// What is on in the podcast episode at the playback position, from its PlayList: the host's
    /// links (DJ Daemon, Coreus) read as "Narration", except station jingles ("ericade.radio …").
    /// At most 60 characters; "" when not known.
    /// </summary>
    public string PodcastSegment
    {
        get
        {
            if (!PodcastMode || CurrentTrack is not { Chapters.Count: > 0 } track) return "";
            if (Audio.State is not (PlayState.Playing or PlayState.Paused)) return "";
            var position = Audio.Position;
            PlaylistEntry? current = null;
            foreach (var entry in track.Chapters)
            {
                if (entry.At > position) break;
                current = entry;
            }
            if (current is null) return "";
            // Station jingles name the host too ("…with your host DJ Daemon"): they stay as they are.
            var jingle = current.Text.StartsWith("ericade.radio", StringComparison.OrdinalIgnoreCase);
            var text = !jingle && (current.Text.Contains("DJ Daemon", StringComparison.OrdinalIgnoreCase) ||
                                   current.Text.Contains("Coreus", StringComparison.OrdinalIgnoreCase))
                ? "Narration"
                : current.Text;
            return text.Length > 60 ? text[..59].TrimEnd() + "…" : text;
        }
    }
    public bool IsPlaying => Audio.State is PlayState.Playing or PlayState.Connecting or PlayState.Paused;

    /// <summary>The live stream should be on: playing, connecting, or waiting to reconnect after a drop.</summary>
    public bool LiveWanted => _wantLive && !PodcastMode;

    private StationState StateOf(int id)
    {
        if (!_stations.TryGetValue(id, out var s)) _stations[id] = s = new StationState();
        return s;
    }

    private void Ui(Action action)
    {
        if (_disposed) return;
        _ui.BeginInvoke(action);
    }

    private void RaiseChanged() => Changed?.Invoke();

    // ------------------------------------------------------------------ startup

    public async Task StartAsync()
    {
        StationSocket.Start();
        _sessionTimer.Start();

        var details = LoadStationDetailsAsync();
        var session = RestoreSessionAsync();

        // The socket replays the cached now-playing after "welcome". If that has not arrived
        // within a few seconds, ask REST once - as the documentation recommends.
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (!_disposed && StateOf(StationId).NowPlaying is null) await RefreshNowPlayingAsync(StationId);

        await details;
        await session;
    }

    private async Task LoadStationDetailsAsync()
    {
        try
        {
            var list = await Api.StationDetailsAsync();
            foreach (var d in list)
            {
                var s = Stations.FirstOrDefault(x => x.StationID == d.StationID);
                if (s is null)
                {
                    Stations.Add(d);
                    continue;
                }
                if (d.StreamUrl.Length > 0) s.StreamUrl = d.StreamUrl;
                if (d.Image.Length > 0) s.Image = d.Image;
                if (d.Description.Length > 0) s.Description = d.Description;
            }
            RaiseChanged();
        }
        catch (Exception e) when (IsNetworkError(e))
        {
            AddActivity("", "player", "low", $"Could not read the station details: {e.Message}");
        }
    }

    public async Task RefreshNowPlayingAsync(int stationId)
    {
        try
        {
            var track = await Api.NowPlayingAsync(stationId);
            if (track is null || _disposed) return;
            track.StationID = stationId;
            if (track.StationName.Length == 0) track.StationName = Stations.FirstOrDefault(s => s.StationID == stationId)?.Name ?? "";
            if (track.TimeStamp > 0)
                track.AudibleFrom = ToLocal(DateTimeOffset.FromUnixTimeSeconds(track.TimeStamp)).AddSeconds(OffsetOf(track));
            // REST already names the song playout started: hold it back like a live event.
            _ = ApplyNowPlayingLaterAsync(stationId, track, hold: true, announce: false);
        }
        catch (Exception e) when (IsNetworkError(e))
        {
            AddActivity("", "player", "low", $"Now playing could not be read: {e.Message}");
        }
    }

    private static bool IsNetworkError(Exception e) =>
        e is ApiException or System.Net.Http.HttpRequestException or TaskCanceledException or System.IO.IOException;

    // ----------------------------------------------------------- station events

    /// <summary>Connection losses and recoveries go in the feed, so a quiet feed can be told from a dead one.</summary>
    private void OnStationSocketStateChanged()
    {
        var ready = StationSocket.State == SocketState.Ready;
        if (ready != _stationSocketWasReady)
        {
            _stationSocketWasReady = ready;
            AddActivity("", "connection", ready ? "information" : "medium",
                ready ? "Station data: connected" : $"Station data: {StationSocket.Status}");
        }
        RaiseChanged();
    }

    private void OnStationEvent(StationEvent e)
    {
        var station = e.StationName;
        // Replays carry the time the cached message was built, not the time it was sent.
        if (!e.Replay && e.Name.Length > 0 && e.Raw.Long("Timestamp") > 0) NoteServerTime(e.Time, e.Received);
        switch (e.Name)
        {
            case "welcome":
                foreach (var s in e.Raw.Arr("Stations"))
                {
                    var id = s.Int("StationID");
                    var name = s.Str("StationName");
                    if (id <= 0) continue;
                    var known = Stations.FirstOrDefault(x => x.StationID == id);
                    if (known is null) Stations.Add(new Station { StationID = id, Name = name });
                    else if (name.Length > 0) known.Name = name;
                }
                RaiseChanged();
                break;

            case "now-playing":
            {
                var track = Track.FromEventPayload(e.Payload, e.StationID, station);
                var started = ToLocal(e.Payload.Epoch("StartedAt") ?? e.Time);
                var offset = e.Payload.Int("WebStreamingOffset");
                if (offset <= 0) offset = OffsetOf(track);
                track.AudibleFrom = started.AddSeconds(Math.Clamp(offset, 0, 120));
                _ = ApplyNowPlayingLaterAsync(e.StationID, track, hold: !e.Replay, announce: !e.Replay);
                break;
            }

            case "next-up":
            {
                var state = StateOf(e.StationID);
                var next = Track.FromEventPayload(e.Payload, e.StationID, station);
                // Replays after a reconnect repeat what is already known: only a change is news.
                if (!SameTrack(state.NextUp, next)) AddActivity(station, "next up", "information", "Next up: " + next.DisplayTitle);
                state.NextUp = next;
                if (e.StationID == StationId) RaiseChanged();
                break;
            }

            case "now-playing-on-playlist":
                StateOf(e.StationID).PlaylistNow = e.Payload.Str("NowPlayingOnPlaylist");
                if (e.StationID == StationId) RaiseChanged();
                break;

            case "song-request":
            {
                var p = e.Payload;
                var wait = p.Str("ExpectedWaitTime");
                AddActivity(station, "request", "information",
                    $"Request: {p.Str("Artist")} - {p.Str("Title")}" +
                    (p.Str("Requester").Length > 0 ? $" by {p.Str("Requester")}" : "") +
                    $" (queue position {p.Int("QueuePosition")}" + (wait.Length > 0 ? $", about {wait}" : "") + ")");
                break;
            }

            case "song-rating":
            {
                var p = e.Payload;
                var rating = p.Dbl("CompositeRating");
                AddActivity(station, "rating", "information",
                    $"{p.Int("Stars")}★ for {p.Str("Artist")} - {p.Str("Title")}" +
                    (rating is null ? "" : $" (now {Fmt.Num(rating)} from {p.Int("Votes")} votes)"));
                var now = StateOf(e.StationID).NowPlaying;
                if (now is not null && now.TrackID == p.Int("TrackID") && now.TrackID != 0)
                {
                    now.CompositeRating = rating ?? now.CompositeRating;
                    now.Votes = p.Int("Votes", now.Votes);
                    if (e.StationID == StationId) RaiseChanged();
                }
                break;
            }

            case "override":
            {
                var p = e.Payload;
                var on = p.Flag("Override");
                AddActivity(station, "override", "medium",
                    (on ? "Live override: " : "Back to normal programming: ") + p.Str("Message") +
                    (on && p.Str("Title").Length > 0 ? $" - {p.Str("Artist")} {p.Str("Title")}".TrimEnd() : ""));
                if (on && (p.Str("Title").Length > 0 || p.Str("Artist").Length > 0))
                {
                    var live = Track.FromEventPayload(p, e.StationID, station);
                    live.AudibleFrom = ToLocal(e.Time);
                    ApplyNowPlaying(e.StationID, live, announce: !e.Replay);
                }
                else if (!on) _ = RefreshNowPlayingAsync(e.StationID);
                break;
            }

            case "request-line":
            {
                var stats = e.Payload.Arr("RequestStatistics").FirstOrDefault();
                var queued = stats.Str("TracksInQueue");
                var wait = stats.Str("ExpectedWaitingTime");
                var state = StateOf(e.StationID);
                var queue = queued.Length == 0 || queued == "0" ? "" :
                    $"{queued} in the request queue" + (wait.Length > 0 ? $", wait {wait}" : "");
                if (queue != state.RequestQueue)
                    AddActivity(station, "request line", "information", queue.Length > 0 ? queue : "The request queue is empty");
                state.RequestQueue = queue;
                if (e.StationID == StationId) RaiseChanged();
                break;
            }

            case "station-event":
            case "system-event":
            {
                var p = e.Payload;
                var severity = p.Str("Severity", "information").ToLowerInvariant();
                var subject = Fmt.Unescape(p.Str("Subject"));
                var message = Fmt.Unescape(p.Str("Message"));
                var source = Fmt.Unescape(p.Str("Source"));
                var text = string.Join(" - ", new[] { subject, message }.Where(x => x.Length > 0));
                if (source.Length > 0) text = $"[{source}] {text}";
                AddActivity(e.Name == "system-event" ? "Network" : station, e.Name, severity, text);
                if (severity is "high" or "critical")
                    Notify?.Invoke(subject.Length > 0 ? subject : "ERICADE Radio", message, true);
                break;
            }

            case "error":
                AddActivity("", "socket", "low", "Station data: " + e.Raw.Str("Message"));
                break;

            // "subscribed", "pong" and any event type added later need no action.
        }
    }

    private static bool SameTrack(Track? a, Track b) =>
        a is not null && a.TrackID == b.TrackID && a.DisplayTitle == b.DisplayTitle;

    /// <summary>The web stream's buffer (WebStreamingOffset) is what web listeners hear; StreamingOffset is another stream's.</summary>
    private static int OffsetOf(Track t) =>
        Math.Clamp(t.WebStreamingOffset > 0 ? t.WebStreamingOffset : t.StreamingOffset, 0, 120);

    /// <summary>Learns the server's clock from a freshly sent message (whole seconds, so smoothed).</summary>
    private void NoteServerTime(DateTimeOffset serverTime, DateTimeOffset received)
    {
        var sample = serverTime - received;
        if (sample.Duration() > TimeSpan.FromHours(12)) return;
        _serverAhead = _serverAheadKnown ? TimeSpan.FromTicks((long)(_serverAhead.Ticks * 0.8 + sample.Ticks * 0.2)) : sample;
        _serverAheadKnown = true;
    }

    private DateTimeOffset ToLocal(DateTimeOffset serverTime) => serverTime - _serverAhead;

    /// <summary>
    /// The event fires when playout starts the song; listeners hear it one stream buffer later.
    /// Hold the display back until then, so the song still heard stays shown with its clock
    /// running. Replays are state, not news, and nothing is held when nothing is shown yet.
    /// </summary>
    private async Task ApplyNowPlayingLaterAsync(int stationId, Track track, bool hold, bool announce)
    {
        var state = StateOf(stationId);
        var sequence = ++state.Sequence;
        if (hold && state.NowPlaying is not null && !SameTrack(state.NowPlaying, track) && track.AudibleFrom is { } at)
        {
            var wait = at - DateTimeOffset.Now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120) : wait);
        }
        if (_disposed || sequence != state.Sequence) return;
        ApplyNowPlaying(stationId, track, announce);
    }

    private void ApplyNowPlaying(int stationId, Track track, bool announce)
    {
        var state = StateOf(stationId);
        var previous = state.NowPlaying;
        if (track.NowPlayingOnPlaylist.Length == 0) track.NowPlayingOnPlaylist = state.PlaylistNow;
        state.NowPlaying = track;

        // What was "next" is now playing.
        if (state.NextUp is not null && state.NextUp.TrackID == track.TrackID && track.TrackID != 0) state.NextUp = null;

        var isNew = !SameTrack(previous, track);
        if (isNew)
        {
            var station = track.StationName.Length > 0 ? track.StationName : Stations.FirstOrDefault(s => s.StationID == stationId)?.Name ?? "";
            AddActivity(station, "on air", "information", "On air: " + track.DisplayTitle);
        }

        if (stationId != StationId || PodcastMode) return;
        CurrentTrack = track;
        // The display flips when the new track becomes audible: from here on it is what is measured.
        if (isNew) Audio.ResetLoudness();
        RaiseChanged();

        if (announce && isNew) TrackStarted?.Invoke(track);
    }

    public void AddActivity(string station, string kind, string severity, string text)
    {
        Activity.Insert(0, new ActivityItem { Station = station, Kind = kind, Severity = severity, Text = text });
        while (Activity.Count > MaxActivity) Activity.RemoveAt(Activity.Count - 1);
    }

    // ----------------------------------------------------------------- playback

    public void SelectStation(int stationId, bool play)
    {
        var wasPodcast = PodcastMode;
        PodcastMode = false;
        StationId = stationId;
        Settings.StationID = stationId;
        CurrentTrack = StateOf(stationId).NowPlaying;
        if (CurrentTrack is null) _ = RefreshNowPlayingAsync(stationId);

        if (play || IsPlaying && (wasPodcast || Audio.Url != CurrentStation?.StreamUrl)) PlayLive();
        else RaiseChanged();
    }

    public void PlayLive()
    {
        PodcastMode = false;
        CurrentTrack = StateOf(StationId).NowPlaying;
        var station = CurrentStation;
        if (station is null || station.StreamUrl.Length == 0)
        {
            _wantLive = false;
            Audio.Stop();
            Notify?.Invoke("EZListener", "The stream address of this station is not known yet.", true);
            RaiseChanged();
            return;
        }
        _wantLive = true;
        Audio.Play(station.StreamUrl, live: true);
        RaiseChanged();
    }

    public void PlayEpisode(PodcastEpisode episode)
    {
        if (!episode.PodcastUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !episode.PodcastUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
        _wantLive = false;
        PodcastMode = true;
        CurrentTrack = episode.ToTrack();
        Audio.Play(episode.PodcastUrl, live: false);
        RaiseChanged();
    }

    public void TogglePlay()
    {
        switch (Audio.State)
        {
            case PlayState.Playing when PodcastMode:
                Audio.Pause();
                break;
            case PlayState.Paused:
                Audio.Resume();
                break;
            case PlayState.Playing or PlayState.Connecting:
                Stop();
                break;
            case var _ when LiveWanted:
                Stop(); // cancels the pending reconnect after a dropped stream
                break;
            default:
                if (PodcastMode && Audio.Url.Length > 0) Audio.Play(Audio.Url, live: false);
                else PlayLive();
                break;
        }
    }

    public void Stop()
    {
        _wantLive = false;
        Audio.Stop();
        RaiseChanged();
    }

    private async void OnAudioEnded(bool reachedEnd)
    {
        RaiseChanged();
        if (!_wantLive || PodcastMode) return;

        // The live stream dropped: come back by ourselves, a little slower each time.
        var delay = Math.Min(3 + _liveRetries * 3, 30);
        _liveRetries++;
        await Task.Delay(TimeSpan.FromSeconds(delay));
        if (_disposed || !_wantLive || PodcastMode || Audio.State is PlayState.Playing or PlayState.Connecting) return;
        PlayLive();
    }

    /// <summary>Called by the UI once sound is flowing, so the retry delay starts short again.</summary>
    public void NoteAudioHealthy() => _liveRetries = 0;

    // --------------------------------------------------------------------- user

    public async Task LoginAsync(string identifier, string password, bool remember)
    {
        var session = await Api.LoginAsync(identifier, password, remember);
        SetSession(session);
    }

    public async Task LogoutAsync()
    {
        var token = User?.UserToken;
        ClearSession("Signed out");
        if (token is null) return;
        try { await Api.LogoutAsync(token); }
        catch (Exception e) when (IsNetworkError(e)) { /* the local sign-out stands */ }
    }

    private void SetSession(UserSession session)
    {
        User = session;
        Settings.SetUserToken(session.UserToken, session.Expires);
        Settings.Save();
        ConnectUserSockets();
        RaiseChanged();
    }

    private void ClearSession(string reason)
    {
        User = null;
        ChatInfo = null;
        ChatCanSend = false;
        Settings.SetUserToken("", 0);
        Settings.Save();
        Chat.Stop(reason);
        Admin.Stop(reason);
        RaiseChanged();
    }

    private void ConnectUserSockets()
    {
        if (User is null) return;
        Chat.Restart();
        // The alerts socket is for administrators only; everybody else would just get 403.
        if (User.IsAdministrator) Admin.Restart();
        else Admin.Stop("Administrators only");
    }

    public void ReconnectChat()
    {
        if (User is not null) Chat.Restart();
    }

    private async Task RestoreSessionAsync()
    {
        var token = Settings.GetUserToken();
        if (token.Length == 0) return;
        try
        {
            var session = await Api.ValidateAsync(token);
            if (_disposed) return;
            User = new UserSession
            {
                UserToken = token,
                Expires = session.Expires > 0 ? session.Expires : Settings.UserTokenExpires,
                DisplayName = session.DisplayName,
                Privilege = session.Privilege,
            };
            ConnectUserSockets();
            RaiseChanged();
            await KeepSessionFreshAsync();
        }
        catch (ApiException e) when (e.Status is 401 or 403)
        {
            ClearSession("Sign in again");
        }
        catch (Exception e) when (IsNetworkError(e))
        {
            // Offline right now: keep the stored login and let the sockets retry.
        }
    }

    /// <summary>A socket was told the login is gone: check, and forget the token if that is true.</summary>
    private async Task VerifySessionAsync()
    {
        if (User is null) return;
        try { await Api.ValidateAsync(User.UserToken); }
        catch (ApiException e) when (e.Status is 401 or 403)
        {
            ClearSession("Sign in again");
            Notify?.Invoke("EZListener", "Your ERICADE login has ended - sign in again to chat.", false);
        }
        catch (Exception e) when (IsNetworkError(e)) { }
    }

    /// <summary>Trades the user token for a fresh one once a day, or when it is about to end.</summary>
    private async Task KeepSessionFreshAsync()
    {
        if (User is null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var age = now - Settings.UserTokenIssued;
        var left = User.Expires - now;
        if (age < 24 * 3600 && (User.Expires <= 0 || left > 6 * 3600)) return;
        try
        {
            var fresh = await Api.RefreshAsync(User.UserToken);
            if (_disposed || User is null) return;
            User = new UserSession
            {
                UserToken = fresh.UserToken,
                Expires = fresh.Expires,
                DisplayName = fresh.DisplayName.Length > 0 ? fresh.DisplayName : User.DisplayName,
                Privilege = fresh.Privilege.Length > 0 ? fresh.Privilege : User.Privilege,
            };
            Settings.SetUserToken(User.UserToken, User.Expires);
            Settings.Save();
        }
        catch (ApiException e) when (e.Status is 401)
        {
            ClearSession("Sign in again");
        }
        catch (Exception e) when (IsNetworkError(e)) { }
    }

    // --------------------------------------------------------------------- chat

    private void OnChatReady(ChatReady ready)
    {
        ChatInfo = ready;
        ChatUsers = ready.Users;
        ChatCanSend = ready.CanSend;
        DiscordConnected = ready.DiscordConfigured ? ready.DiscordConnected : null;
        MergeChatHistory(ready.History);
        RaiseChanged();
    }

    private void OnChatMessage(ChatMessage message)
    {
        if (ChatMessages.Any(m => m.ID == message.ID && m.ID.Length > 0)) return;
        ChatMessages.Add(message);
        while (ChatMessages.Count > MaxChat) ChatMessages.RemoveAt(0);
        if (!message.Own) UnreadChat++;
        RaiseChanged();
    }

    private void MergeChatHistory(IReadOnlyList<ChatMessage> history)
    {
        foreach (var message in history)
        {
            var index = IndexOfChat(message.ID);
            if (index >= 0)
            {
                ChatMessages[index] = message;
                continue;
            }
            // Keep the list in time order; history arrives oldest first.
            var at = ChatMessages.Count;
            while (at > 0 && ChatMessages[at - 1].Time > message.Time) at--;
            ChatMessages.Insert(at, message);
        }
        while (ChatMessages.Count > MaxChat) ChatMessages.RemoveAt(0);
    }

    private void OnChatReactions(string id, IReadOnlyList<ChatReaction> reactions)
    {
        var index = IndexOfChat(id);
        if (index >= 0) ChatMessages[index] = ChatMessages[index].WithReactions(reactions);
    }

    private int IndexOfChat(string id)
    {
        if (id.Length == 0) return -1;
        for (var i = ChatMessages.Count - 1; i >= 0; i--)
            if (ChatMessages[i].ID == id) return i;
        return -1;
    }

    // ------------------------------------------------------------------- alerts

    private void OnAdminAlert(AdminAlert alert)
    {
        if (alert.AlertID != 0 && Alerts.Any(a => a.AlertID == alert.AlertID)) return;
        Alerts.Insert(0, alert);
        while (Alerts.Count > MaxAlerts) Alerts.RemoveAt(Alerts.Count - 1);
        UnreadAlerts++;
        RaiseChanged();
        if (Settings.NotifyAdminAlerts && alert.Level is "errors" or "warnings")
            Notify?.Invoke($"Admin alert: {alert.Title}", Shorten(alert.Message, 200), alert.Level == "errors");
    }

    private async Task LoadAlertHistoryAsync()
    {
        if (User is null || Alerts.Count > 0) return;
        try
        {
            var stored = await Api.AdminAlertsAsync(User.UserToken, 50);
            foreach (var alert in stored.OrderBy(a => a.Time))
                if (alert.AlertID == 0 || Alerts.All(a => a.AlertID != alert.AlertID))
                    Alerts.Insert(0, alert);
        }
        catch (Exception e) when (IsNetworkError(e)) { }
    }

    private static string Shorten(string text, int max)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessionTimer.Stop();
        Settings.Save();
        StationSocket.Dispose();
        Chat.Dispose();
        Admin.Dispose();
        Audio.Dispose();
        Api.Dispose();
    }
}
