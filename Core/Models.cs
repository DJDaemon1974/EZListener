using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EZListener.Core;

/// <summary>One entry of a podcast episode's PlayList: where in the file it starts, and what it is.</summary>
public sealed record PlaylistEntry(TimeSpan At, string Text)
{
    private static readonly Regex Stamp = new(@"(?:(\d{2}):)?(\d{2}):(\d{2})", RegexOptions.Compiled);

    /// <summary>
    /// The PlayList is one string of entries run together without separators:
    /// "00:00 Intro00:06 DJ Daemon welcomes you…01:03:40 Station ID." Text may end in a digit
    /// just before the next stamp ("jingle 310:21"), and clock times can appear in the text, so a
    /// stamp only counts if it does not go backwards and lies within the episode.
    /// </summary>
    public static IReadOnlyList<PlaylistEntry> Parse(string playList, double lengthSeconds)
    {
        var stamps = new List<(int Index, int End, TimeSpan At)>();
        var limit = lengthSeconds > 0 ? TimeSpan.FromSeconds(lengthSeconds + 5) : TimeSpan.MaxValue;
        var last = TimeSpan.MinValue;
        foreach (Match m in Stamp.Matches(playList))
        {
            var mm = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var ss = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            if (ss >= 60) continue;

            // HH:MM:SS first; if that does not fit, the "HH:" was the end of the text before it.
            (int Index, TimeSpan At)? pick = null;
            if (m.Groups[1].Success && mm < 60)
            {
                var full = new TimeSpan(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), mm, ss);
                if (full >= last && full <= limit) pick = (m.Index, full);
            }
            if (pick is null)
            {
                var short_ = new TimeSpan(0, mm, ss);
                if (short_ >= last && short_ <= limit) pick = (m.Groups[2].Index, short_);
            }
            if (pick is not { } p) continue;
            stamps.Add((p.Index, m.Index + m.Length, p.At));
            last = p.At;
        }

        var entries = new List<PlaylistEntry>();
        for (var i = 0; i < stamps.Count; i++)
        {
            var end = i + 1 < stamps.Count ? stamps[i + 1].Index : playList.Length;
            var text = playList[stamps[i].End..end].Trim();
            if (text.Length > 0) entries.Add(new PlaylistEntry(stamps[i].At, text));
        }
        return entries;
    }
}

/// <summary>The measurements block ("FileData") every track object carries. null = not measured.</summary>
public sealed class FileData
{
    public double? Lufs { get; init; }
    public double? Lra { get; init; }
    public double? TruePeak { get; init; }
    public double? Dr { get; init; }
    public double? LeftRms { get; init; }
    public double? RightRms { get; init; }
    public double? ChannelDiff { get; init; }
    public double? StereoSeparation { get; init; }
    public double? Duration { get; init; }
    public double? Bitrate { get; init; }
    public double? SampleRate { get; init; }
    public int Channels { get; init; }
    public string Codec { get; init; } = "";
    public string WaveformUrl { get; init; } = "";

    public static FileData? FromJson(JsonNode? n)
    {
        if (n is not JsonObject) return null;
        return new FileData
        {
            Lufs = n.Dbl("LUFS"),
            Lra = n.Dbl("LRA"),
            TruePeak = n.Dbl("TruePeak"),
            Dr = n.Dbl("DR"),
            LeftRms = n.Dbl("LeftRMS"),
            RightRms = n.Dbl("RightRMS"),
            ChannelDiff = n.Dbl("ChannelDiff"),
            StereoSeparation = n.Dbl("StereoSeparation"),
            Duration = n.Dbl("Duration"),
            Bitrate = n.Dbl("Bitrate"),
            SampleRate = n.Dbl("SampleRate"),
            Channels = n.Int("Channels"),
            Codec = n.Str("Codec"),
            WaveformUrl = n.Str("WaveformURL"),
        };
    }

    /// <summary>"mp3 · 192 kbps · 44.1 kHz · stereo"</summary>
    public string FormatLine()
    {
        var parts = new List<string>();
        if (Codec.Length > 0) parts.Add(Codec);
        if (Bitrate is > 0) parts.Add($"{Bitrate.Value / 1000:0} kbps");
        if (SampleRate is > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{SampleRate.Value / 1000:0.#} kHz"));
        if (Channels > 0) parts.Add(Channels == 1 ? "mono" : "stereo");
        return string.Join(" · ", parts);
    }
}

public sealed class ArtistInfo
{
    public int ArtistID { get; init; }
    public string Artist { get; init; } = "";
    public string ShortDescription { get; init; } = "";
    public string Image { get; init; } = "";
}

/// <summary>A track as the REST endpoints and the station data WebSocket describe it.</summary>
public sealed class Track
{
    public int TrackID { get; init; }
    public int StationID { get; set; }
    public string StationName { get; set; } = "";
    public string Artist { get; init; } = "";
    public string Title { get; init; } = "";
    public string Album { get; init; } = "";
    public string Type { get; init; } = "";
    public string TrackerType { get; init; } = "";
    public string Image { get; init; } = "";
    public string Slug { get; init; } = "";
    public string About { get; init; } = "";
    public string Podcast { get; init; } = "";
    public string EpisodeNumber { get; init; } = "";
    public string PodcastUrl { get; init; } = "";
    public string CreationDateHR { get; init; } = "";
    public string NowPlayingOnPlaylist { get; set; } = "";
    public double PlayLength { get; init; }
    public long TimeStamp { get; init; }
    public int StreamingOffset { get; init; }
    public int WebStreamingOffset { get; init; }
    public double? CompositeRating { get; set; }
    public int Votes { get; set; }
    public int TrackTotalPlays { get; init; }
    public double? Bpm { get; init; }
    public bool IsListenerRequested { get; init; }
    public bool IsLive { get; init; }
    public bool IsRemote { get; init; }
    public bool IsOverride { get; init; }
    public bool IsNew { get; init; }
    public bool IsPodcastEpisode { get; init; }

    /// <summary>Chosen from the episode list, as opposed to being on air on a station.</summary>
    public bool OnDemand { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<ArtistInfo> Artists { get; init; } = [];

    /// <summary>An on-demand episode's PlayList, in time order (empty for station tracks).</summary>
    public IReadOnlyList<PlaylistEntry> Chapters { get; init; } = [];
    public FileData? FileData { get; init; }

    /// <summary>When the listener starts hearing it: play start plus the stream's buffering offset.</summary>
    public DateTimeOffset? AudibleFrom { get; set; }

    public string DisplayTitle =>
        Artist.Length > 0 && Title.Length > 0 ? $"{Artist} - {Title}" : Artist.Length > 0 ? Artist : Title;

    public static Track FromJson(JsonNode? n)
    {
        var artists = new List<ArtistInfo>();
        foreach (var a in n.Arr("TrackArtists"))
            artists.Add(new ArtistInfo
            {
                ArtistID = a.Int("ArtistID"),
                Artist = a.Str("Artist"),
                ShortDescription = a.Str("ShortDescription"),
                Image = a.Str("Image"),
            });

        var podcast = n.Str("Podcast");
        return new Track
        {
            TrackID = n.Int("TrackID"),
            StationID = n.Int("StationID"),
            StationName = n.Str("StationName"),
            Artist = n.Str("Artist"),
            Title = n.Str("Title"),
            Album = n.Str("Album"),
            Type = n.Str("Type"),
            TrackerType = n.Str("TrackerType"),
            Image = FirstNonEmpty(n.Str("PodcastImage"), n.Str("Image")),
            Slug = n.Str("Slug"),
            About = n.Str("About"),
            Podcast = podcast,
            EpisodeNumber = n.Str("EpisodeNumber"),
            PodcastUrl = n.Str("PodcastURL"),
            CreationDateHR = n.Str("CreationDateHR"),
            NowPlayingOnPlaylist = n.Str("NowPlayingOnPlaylist"),
            PlayLength = n.Dbl("PlayLength") ?? 0,
            TimeStamp = n.Long("TimeStamp"),
            StreamingOffset = n.Int("StreamingOffset"),
            WebStreamingOffset = n.Int("WebStreamingOffset"),
            CompositeRating = n.Dbl("CompositeRating"),
            Votes = n.Int("Votes"),
            TrackTotalPlays = n.Int("TrackTotalPlays"),
            Bpm = n.Dbl("Bpm"),
            IsListenerRequested = n.Flag("isListenerRequested"),
            IsLive = n.Flag("isLive"),
            IsRemote = n.Flag("isRemote"),
            IsOverride = n.Flag("isOverride"),
            IsNew = n.Flag("isNew"),
            IsPodcastEpisode = podcast.Length > 0,
            Tags = n.StrArr("TagList").ToList(),
            Artists = artists,
            FileData = FileData.FromJson(n.Get("FileData")),
        };
    }

    /// <summary>
    /// A station event payload: the full track when the lookup succeeded, otherwise the flat
    /// Artist/Title/Image fields (which is also what a live override sends).
    /// </summary>
    public static Track FromEventPayload(JsonNode? payload, int stationId, string stationName)
    {
        Track t;
        if (payload.Get("Track") is JsonObject full)
        {
            t = FromJson(full);
        }
        else
        {
            t = new Track
            {
                TrackID = payload.Int("TrackID"),
                Artist = payload.Str("Artist"),
                Title = payload.Str("Title"),
                Image = payload.Str("Image"),
                About = payload.Str("About"),
                Type = payload.Str("Type"),
                IsLive = payload.Flag("isLive"),
                IsRemote = payload.Flag("isRemote"),
                IsOverride = payload.Flag("isLive") || payload.Get("About") is not null,
                IsListenerRequested = payload.Flag("isListenerRequested"),
                WebStreamingOffset = payload.Int("WebStreamingOffset"),
            };
        }
        t.StationID = stationId;
        if (t.StationName.Length == 0) t.StationName = stationName;
        return t;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
}

public sealed class Station
{
    public int StationID { get; init; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string StreamUrl { get; set; } = "";
    public string Image { get; set; } = "";
}

/// <summary>One podcast episode from POST /radio/v2/news (Podcasts = 2).</summary>
public sealed class PodcastEpisode
{
    public int TrackID { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string About { get; init; } = "";
    public string Episode { get; init; } = "";
    public string BroadcastDate { get; init; } = "";
    public string Image { get; init; } = "";
    public string PodcastUrl { get; init; } = "";
    public string Slug { get; init; } = "";
    public string LengthHR { get; init; } = "";
    public double Length { get; init; }
    public string PlayList { get; init; } = "";
    public string ShowNotes { get; init; } = "";
    public double? CompositeRating { get; init; }
    public int Votes { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public FileData? FileData { get; init; }

    public string Details
    {
        get
        {
            var parts = new[] { About, ShowNotes, PlayList }.Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join(Environment.NewLine + Environment.NewLine, parts);
        }
    }

    public static PodcastEpisode FromJson(JsonNode n)
    {
        var fd = FileData.FromJson(n.Get("FileData"));
        var length = n.Dbl("Length") ?? fd?.Duration ?? 0;
        var lengthHr = n.Str("LengthHR");
        if (lengthHr.Length == 0 && length > 0) lengthHr = Fmt.Time(TimeSpan.FromSeconds(length));
        return new PodcastEpisode
        {
            TrackID = n.Int("TrackID"),
            Title = n.Str("Title"),
            Artist = n.Str("Artist"),
            About = n.Str("About"),
            Episode = n.Str("Episode"),
            BroadcastDate = n.Str("BroadcastDate"),
            Image = string.IsNullOrWhiteSpace(n.Str("PodcastImage")) ? n.Str("Image") : n.Str("PodcastImage"),
            PodcastUrl = n.Str("PodcastURL"),
            Slug = n.Str("Slug"),
            Length = length,
            LengthHR = lengthHr,
            PlayList = n.Str("PlayList"),
            ShowNotes = n.Str("ShowNotes"),
            CompositeRating = n.Dbl("CompositeRating"),
            Votes = n.Int("TrackVotes"),
            Tags = n.StrArr("TagList").ToList(),
            FileData = fd,
        };
    }

    public Track ToTrack() => new()
    {
        TrackID = TrackID,
        Artist = Artist,
        Title = Title,
        Album = Episode.Length > 0 ? $"Episode {Episode}" : "",
        Type = "Podcast",
        Image = Image,
        Slug = Slug,
        About = About,
        Podcast = Artist.Length > 0 ? Artist : "Podcast",
        EpisodeNumber = Episode,
        PodcastUrl = PodcastUrl,
        CreationDateHR = BroadcastDate,
        PlayLength = Length,
        Chapters = PlaylistEntry.Parse(PlayList, Length),
        CompositeRating = CompositeRating,
        Votes = Votes,
        Tags = Tags,
        FileData = FileData,
        IsPodcastEpisode = true,
        OnDemand = true,
        StationName = "Podcast",
    };
}

public sealed class ChatImage
{
    public string URL { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
}

public sealed class ChatReaction
{
    public string MessageID { get; init; } = "";
    public string Emoji { get; init; } = "";
    public int Count { get; init; }
    public bool Mine { get; init; }
    public bool Pickable { get; init; }
    public string Label => $"{Emoji} {Count}";
}

public sealed class ChatMessage
{
    public string ID { get; init; } = "";
    public string Source { get; init; } = "";
    public string Name { get; init; } = "";
    public string Text { get; init; } = "";
    public bool Bot { get; init; }
    public bool Own { get; init; }
    public DateTimeOffset Time { get; init; }
    public string ReplyID { get; init; } = "";
    public string ReplyName { get; init; } = "";
    public string ReplyText { get; init; } = "";
    public IReadOnlyList<ChatImage> Images { get; init; } = [];
    public IReadOnlyList<ChatReaction> Reactions { get; init; } = [];

    public string TimeText => Time.ToLocalTime().ToString("HH:mm");
    public bool HasText => Text.Length > 0;
    public bool HasReply => ReplyName.Length > 0 || ReplyText.Length > 0;
    public bool HasImages => Images.Count > 0;
    public bool HasReactions => Reactions.Count > 0;
    public string ReplyLine => $"↪ {ReplyName}: {ReplyText}";

    public static ChatMessage FromJson(JsonNode n)
    {
        var id = n.Str("ID");
        var reply = n.Get("Reply");
        return new ChatMessage
        {
            ID = id,
            Source = n.Str("Source"),
            Name = n.Str("Name"),
            Text = n.Str("Text"),
            Bot = n.Flag("Bot"),
            Own = n.Flag("Own"),
            Time = n.Epoch("Timestamp") ?? DateTimeOffset.Now,
            ReplyID = reply.Str("ID"),
            ReplyName = reply.Str("Name"),
            ReplyText = reply.Str("Text"),
            Images = n.Arr("Images")
                .Select(i => new ChatImage { URL = i.Str("URL"), Width = i.Int("Width"), Height = i.Int("Height") })
                .Where(i => i.URL.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                .ToList(),
            Reactions = ParseReactions(id, n),
        };
    }

    public static IReadOnlyList<ChatReaction> ParseReactions(string messageId, JsonNode? n) =>
        n.Arr("Reactions").Select(r => new ChatReaction
        {
            MessageID = messageId,
            Emoji = r.Str("Emoji"),
            Count = r.Int("Count"),
            Mine = r.Flag("Mine"),
            Pickable = r.Flag("Pickable"),
        }).Where(r => r.Emoji.Length > 0).ToList();

    public ChatMessage WithReactions(IReadOnlyList<ChatReaction> reactions) => new()
    {
        ID = ID, Source = Source, Name = Name, Text = Text, Bot = Bot, Own = Own, Time = Time,
        ReplyID = ReplyID, ReplyName = ReplyName, ReplyText = ReplyText, Images = Images, Reactions = reactions,
    };
}

public sealed class AdminAlert
{
    public int AlertID { get; init; }
    public DateTimeOffset Time { get; init; }
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public bool Truncated { get; init; }
    public int Colour { get; init; }
    public string Level { get; init; } = "";
    public string Source { get; init; } = "";
    public string Origin { get; init; } = "";

    public string TimeText => Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string LevelText => Level.ToUpperInvariant();

    public static AdminAlert FromJson(JsonNode? n) => new()
    {
        AlertID = n.Int("AlertID"),
        Time = n.Epoch("Timestamp") ?? DateTimeOffset.Now,
        Title = n.Str("Title"),
        Message = n.Str("Message"),
        Truncated = n.Flag("Truncated"),
        Colour = n.Int("Colour"),
        Level = n.Str("Level", "info"),
        Source = n.Str("Source"),
        Origin = n.Str("Origin"),
    };
}

/// <summary>One line in the station feed: requests, ratings, overrides, station and system events.</summary>
public sealed class ActivityItem
{
    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
    public string Station { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Severity { get; init; } = "information";
    public string Text { get; init; } = "";
    public string TimeText => Time.ToLocalTime().ToString("HH:mm:ss");

    /// <summary>What a listener does or is warned about, as opposed to routine programme and connection state.</summary>
    public bool IsHighlight => Kind is "request" or "rating" or "override" or "station-event" or "system-event";
}

public sealed class UserSession
{
    public string UserToken { get; init; } = "";
    public long Expires { get; init; }
    public string DisplayName { get; init; } = "";
    public string Privilege { get; init; } = "";
    public bool IsAdministrator => Privilege.Equals("administrator", StringComparison.OrdinalIgnoreCase);
}

public sealed class SocketTicket
{
    public string Ticket { get; init; } = "";
    public string Name { get; init; } = "";
    public string Privilege { get; init; } = "";
    public bool CanSend { get; init; }
    public int MaxLength { get; init; }
}

internal static class Fmt
{
    public static string Time(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>A measurement with one decimal, or "--" when it was not measured.</summary>
    public static string Num(double? v, string format = "0.0") =>
        v is null || double.IsNaN(v.Value) ? "--" : v.Value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>station-event / system-event text arrives HTML-escaped; decode exactly once.</summary>
    public static string Unescape(string s) => WebUtility.HtmlDecode(s);
}
