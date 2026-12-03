using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace EZListener.Core;

public enum SocketState { Stopped, Connecting, Connected, Ready, Waiting, Failed }

/// <summary>
/// A JSON-over-WebSocket client that stays connected: randomized, doubling backoff (2-5 s up to
/// 60 s, as the station data documentation asks), an application-level ping so a dead link is
/// noticed, and a clean stop. All three ERICADE sockets share it.
/// Events are raised on a thread-pool thread.
/// </summary>
public abstract class ReconnectingSocket(string name, string url) : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(100);

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private ClientWebSocket? _ws;
    private DateTime _lastReceived;
    private volatile bool _noReconnect;
    private string _stopReason = "";

    public string Name { get; } = name;
    public string Url { get; } = url;

    /// <summary>Optional Origin header. Empty = none, which is what a non-browser client sends.</summary>
    public string Origin { get; set; } = "";

    public SocketState State { get; private set; } = SocketState.Stopped;
    public string Status { get; private set; } = "Not connected";
    public event Action? StateChanged;

    public bool IsRunning { get { lock (_gate) return _cts is not null; } }

    public void Start()
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_cts is not null) return;
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
        }
        _noReconnect = false;
        _stopReason = "";
        _ = Task.Run(() => RunAsync(ct), CancellationToken.None);
    }

    public void Stop(string reason = "Not connected")
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
        }
        if (cts is null) return;
        cts.Cancel();
        try { _ws?.Abort(); } catch (ObjectDisposedException) { }
        SetState(SocketState.Stopped, reason);
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    /// <summary>Ends this connection and does not reconnect (a "bye" the server means for good).</summary>
    protected void GiveUp(string reason)
    {
        _noReconnect = true;
        _stopReason = reason;
        try { _ws?.Abort(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Drops the connection; the loop reconnects after the usual backoff.</summary>
    protected void Drop()
    {
        try { _ws?.Abort(); } catch (ObjectDisposedException) { }
    }

    protected void SetState(SocketState state, string status)
    {
        if (State == state && Status == status) return;
        State = state;
        Status = status;
        StateChanged?.Invoke();
    }

    protected void MarkReady(string status) => SetState(SocketState.Ready, status);

    /// <summary>Runs before each connection attempt (fetch a ticket). Throw to fail the attempt.</summary>
    protected virtual Task BeforeConnectAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Runs right after the socket opens (send the auth message).</summary>
    protected virtual Task OnOpenAsync(CancellationToken ct) => Task.CompletedTask;

    protected abstract void OnMessage(JsonNode message);

    /// <summary>Whether the server accepts {"Action":"ping"} right now (not before auth on chat/admindata).</summary>
    protected virtual bool CanPing => true;

    private async Task RunAsync(CancellationToken ct)
    {
        double backoff = 0;
        while (!ct.IsCancellationRequested && !_noReconnect)
        {
            var connectedAt = DateTime.MinValue;
            var failure = "";
            try
            {
                SetState(SocketState.Connecting, "Connecting…");
                await BeforeConnectAsync(ct).ConfigureAwait(false);
                if (_noReconnect) break;

                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                ws.Options.SetRequestHeader("User-Agent", EricadeApi.UserAgent);
                if (!string.IsNullOrWhiteSpace(Origin)) ws.Options.SetRequestHeader("Origin", Origin.Trim());

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    await ws.ConnectAsync(new Uri(Url), timeout.Token).ConfigureAwait(false);
                }

                _ws = ws;
                _lastReceived = DateTime.UtcNow;
                connectedAt = DateTime.UtcNow;
                SetState(SocketState.Connected, "Connected");
                await OnOpenAsync(ct).ConfigureAwait(false);

                using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pinger = PingLoopAsync(ws, session.Token);
                try { await ReceiveLoopAsync(ws, ct).ConfigureAwait(false); }
                finally
                {
                    session.Cancel();
                    try { await pinger.ConfigureAwait(false); } catch (Exception) { /* ending anyway */ }
                }
                failure = "Connection closed";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { failure = "Connection timed out"; }
            catch (WebSocketException e) { failure = e.InnerException?.Message ?? e.Message; }
            catch (ApiException e) { failure = e.Message; OnTicketFailure(e); }
            catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or InvalidOperationException)
            {
                failure = e.Message;
            }
            finally { _ws = null; }

            if (ct.IsCancellationRequested || _noReconnect) break;

            // A session that held for a while starts over with a short wait.
            if (connectedAt != DateTime.MinValue && DateTime.UtcNow - connectedAt > TimeSpan.FromSeconds(30)) backoff = 0;
            backoff = backoff <= 0 ? 2 + Random.Shared.NextDouble() * 3 : Math.Min(backoff * 2, 60);
            SetState(SocketState.Waiting, $"{failure} - retrying in {backoff:0} s");
            try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        if (_noReconnect && !ct.IsCancellationRequested)
        {
            lock (_gate) { _cts = null; }
            SetState(SocketState.Failed, _stopReason.Length > 0 ? _stopReason : "Stopped");
        }
    }

    /// <summary>Lets ticket-based sockets decide that a refused ticket is final.</summary>
    protected virtual void OnTicketFailure(ApiException e) { }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var assembled = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;

            assembled.Write(buffer, 0, result.Count);
            if (assembled.Length > 4 * 1024 * 1024) throw new IOException("Message too large");
            if (!result.EndOfMessage) continue;

            _lastReceived = DateTime.UtcNow;
            if (result.MessageType == WebSocketMessageType.Text)
            {
                var json = J.Parse(Encoding.UTF8.GetString(assembled.GetBuffer(), 0, (int)assembled.Length));
                if (json is JsonObject)
                {
                    try { OnMessage(json); }
                    catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
                    {
                        // One malformed event must not take the connection down.
                    }
                }
            }
            assembled.SetLength(0);
        }
    }

    private async Task PingLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(PingInterval, ct).ConfigureAwait(false);
            if (DateTime.UtcNow - _lastReceived > SilenceLimit)
            {
                ws.Abort();
                return;
            }
            if (CanPing) await SendAsync(new JsonObject { ["Action"] = "ping" }, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> SendAsync(JsonObject message, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) return false;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally { _sendLock.Release(); }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}

// =====================================================================================
// 1. Station data - wss://api.ericade.net/ws/stationdata (public, read-only)
// =====================================================================================

public sealed class StationEvent
{
    public string Name { get; init; } = "";
    public int StationID { get; init; }
    public string StationName { get; init; } = "";
    /// <summary>The envelope's Timestamp, on the server's clock.</summary>
    public DateTimeOffset Time { get; init; }

    /// <summary>When this player received the message, on the local clock.</summary>
    public DateTimeOffset Received { get; init; } = DateTimeOffset.Now;
    public bool Replay { get; init; }
    public JsonNode? Payload { get; init; }
    public JsonNode Raw { get; init; } = new JsonObject();
}

public sealed class StationDataSocket() : ReconnectingSocket("Station data", "wss://api.ericade.net/ws/stationdata")
{
    public const int SupportedProtocol = 1;

    /// <summary>Every server message: welcome, subscribed, pong, error and the station events.</summary>
    public event Action<StationEvent>? Event;

    public int Protocol { get; private set; }

    protected override void OnMessage(JsonNode m)
    {
        var name = m.Str("Event");
        switch (name)
        {
            case "pong":
                return;
            case "welcome":
                Protocol = m.Int("Protocol");
                MarkReady(Protocol > SupportedProtocol
                    ? $"Live (protocol {Protocol} - newer than this player knows)"
                    : "Live");
                break;
        }

        Event?.Invoke(new StationEvent
        {
            Name = name,
            StationID = m.Int("StationID"),
            StationName = m.Str("StationName"),
            Time = m.Epoch("Timestamp") ?? DateTimeOffset.Now,
            Replay = m.Flag("Replay"),
            Payload = m.Get("Payload"),
            Raw = m,
        });
    }

    /// <summary>Limits the feed to some stations; an empty list means all of them.</summary>
    public Task<bool> SubscribeAsync(params int[] stationIds)
    {
        var ids = new JsonArray();
        foreach (var id in stationIds) ids.Add(id);
        return SendAsync(new JsonObject { ["Action"] = "subscribe", ["StationID"] = ids });
    }

    /// <summary>Asks for the cached now-playing / next-up / request-line messages again.</summary>
    public Task<bool> SnapshotAsync() => SendAsync(new JsonObject { ["Action"] = "snapshot" });
}

// =====================================================================================
// Ticket sockets: the first message must be {"Action":"auth","Ticket":"…"} within 10 s.
// =====================================================================================

public abstract class TicketSocket(string name, string url, Func<CancellationToken, Task<SocketTicket>> ticketSource)
    : ReconnectingSocket(name, url)
{
    private SocketTicket? _ticket;
    private volatile bool _authenticated;
    private int _authRetries;

    public SocketTicket? Ticket => _ticket;

    /// <summary>The server said goodbye; Code is one of the documented bye codes.</summary>
    public event Action<string>? Bye;

    /// <summary>The login is gone or was never there: the user has to sign in (again).</summary>
    public event Action? LoginRequired;

    protected override bool CanPing => _authenticated;

    protected override async Task BeforeConnectAsync(CancellationToken ct)
    {
        _authenticated = false;
        // A ticket is good for one login within 60 s, so it is fetched just before connecting.
        _ticket = await ticketSource(ct).ConfigureAwait(false);
    }

    protected override void OnTicketFailure(ApiException e)
    {
        switch (e.Status)
        {
            case 401:
                GiveUp("Sign in to use this");
                LoginRequired?.Invoke();
                break;
            case 403:
                GiveUp(e.Message.Length > 0 ? e.Message : "Not allowed for this account");
                break;
        }
    }

    protected override async Task OnOpenAsync(CancellationToken ct)
    {
        if (_ticket is null) return;
        await SendAsync(new JsonObject { ["Action"] = "auth", ["Ticket"] = _ticket.Ticket }, ct).ConfigureAwait(false);
    }

    protected void Authenticated(string status)
    {
        _authenticated = true;
        _authRetries = 0;
        MarkReady(status);
    }

    protected void HandleBye(string code)
    {
        _authenticated = false;
        Bye?.Invoke(code);
        switch (code)
        {
            case "not-authenticated":
                // Used, unknown or too-old ticket: try once more with a fresh one.
                if (_authRetries++ < 1) Drop();
                else
                {
                    GiveUp("Sign in to use this");
                    LoginRequired?.Invoke();
                }
                break;
            case "logged-out":
                GiveUp("Signed out");
                LoginRequired?.Invoke();
                break;
            case "not-allowed":
                GiveUp("Not allowed for this account");
                break;
            case "replaced":
                GiveUp("Replaced by a newer connection of this account");
                break;
            default: // unavailable, shutdown, anything new: come back later
                Drop();
                break;
        }
    }
}

// =====================================================================================
// 2. Chat - wss://api.ericade.net/ws/chat (bridged to Discord)
// =====================================================================================

public sealed class ChatReady
{
    public string Name { get; init; } = "";
    public string Privilege { get; init; } = "";
    public bool CanSend { get; init; }
    public int Users { get; init; }
    public int MaxLength { get; init; } = 500;
    public int MaxReactions { get; init; } = 20;
    public bool DiscordConfigured { get; init; }
    public bool DiscordConnected { get; init; }
    public IReadOnlyList<string> ReactionEmoji { get; init; } = [];
    public IReadOnlyList<ChatMessage> History { get; init; } = [];
}

public sealed class ChatSocket(Func<CancellationToken, Task<SocketTicket>> ticketSource)
    : TicketSocket("Chat", "wss://api.ericade.net/ws/chat", ticketSource)
{
    public event Action<ChatReady>? Ready;
    public event Action<ChatMessage>? Message;
    public event Action<IReadOnlyList<ChatMessage>>? History;
    public event Action<string, IReadOnlyList<ChatReaction>>? Reactions;
    public event Action<int>? Users;
    public event Action<string, string, bool>? You;          // name, privilege, canSend
    public event Action<bool>? Bridge;                        // Discord bridge up / down
    public event Action<string, string, int>? Error;          // code, message, retryAfter

    protected override void OnMessage(JsonNode m)
    {
        switch (m.Str("Event"))
        {
            case "welcome":
            case "pong":
                break;

            case "ready":
            {
                var you = m.Get("You");
                var discord = m.Get("Discord");
                var ready = new ChatReady
                {
                    Name = you.Str("Name"),
                    Privilege = you.Str("Privilege"),
                    CanSend = you.Flag("CanSend"),
                    Users = m.Int("Users"),
                    MaxLength = m.Int("MaxLength", 500),
                    MaxReactions = m.Int("MaxReactions", 20),
                    DiscordConfigured = discord.Flag("Configured"),
                    DiscordConnected = discord.Flag("Connected"),
                    ReactionEmoji = m.StrArr("ReactionEmoji").ToList(),
                    History = m.Arr("History").Select(ChatMessage.FromJson).ToList(),
                };
                Authenticated($"Signed in as {ready.Name}");
                Ready?.Invoke(ready);
                break;
            }

            case "message":
                Message?.Invoke(ChatMessage.FromJson(m));
                break;

            case "history":
                History?.Invoke(m.Arr("History").Select(ChatMessage.FromJson).ToList());
                break;

            case "reactions":
            {
                var id = m.Str("ID");
                Reactions?.Invoke(id, ChatMessage.ParseReactions(id, m));
                break;
            }

            case "users":
                Users?.Invoke(m.Int("Users"));
                break;

            case "you":
            {
                var you = m.Get("You");
                You?.Invoke(you.Str("Name"), you.Str("Privilege"), you.Flag("CanSend"));
                break;
            }

            case "bridge":
            {
                // Documented only as "Discord"; accept both a bare flag and the {Connected} object.
                var d = m.Get("Discord");
                Bridge?.Invoke(d is JsonObject ? d.Flag("Connected") : m.Flag("Discord"));
                break;
            }

            case "error":
                Error?.Invoke(m.Str("Code"), m.Str("Message"), m.Int("RetryAfter"));
                break;

            case "bye":
                HandleBye(m.Str("Code"));
                break;
        }
    }

    public Task<bool> SendTextAsync(string text, string? replyTo = null)
    {
        var msg = new JsonObject { ["Action"] = "send", ["Text"] = text };
        if (!string.IsNullOrEmpty(replyTo)) msg["ReplyTo"] = replyTo;
        return SendAsync(msg);
    }

    public Task<bool> ReactAsync(string messageId, string emoji, bool on) =>
        SendAsync(new JsonObject { ["Action"] = "react", ["ID"] = messageId, ["Emoji"] = emoji, ["On"] = on ? 1 : 0 });
}

// =====================================================================================
// 3. Administrators' alerts - wss://api.ericade.net/ws/admindata
// =====================================================================================

public sealed class AdminDataSocket(Func<CancellationToken, Task<SocketTicket>> ticketSource)
    : TicketSocket("Admin alerts", "wss://api.ericade.net/ws/admindata", ticketSource)
{
    public event Action<string, int>? Ready;       // display name, administrators listening
    public event Action<AdminAlert>? Alert;
    public event Action<string, string>? Error;    // code, message

    protected override void OnMessage(JsonNode m)
    {
        switch (m.Str("Event"))
        {
            case "welcome":
            case "pong":
                break;

            case "ready":
            {
                var name = m.Get("You").Str("Name");
                Authenticated($"Listening as {name}");
                Ready?.Invoke(name, m.Int("Users"));
                break;
            }

            case "admin-alert":
                Alert?.Invoke(AdminAlert.FromJson(m.Get("Payload") ?? m));
                break;

            case "you":
                MarkReady($"Listening as {m.Get("You").Str("Name")}");
                break;

            case "error":
                Error?.Invoke(m.Str("Code"), m.Str("Message"));
                break;

            case "bye":
                HandleBye(m.Str("Code"));
                break;
        }
    }
}
