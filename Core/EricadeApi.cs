using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace EZListener.Core;

public sealed class ApiException(string message, int status = 0, string subcode = "", int retryAfter = 0)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Subcode { get; } = subcode;
    public int RetryAfter { get; } = retryAfter;
}

/// <summary>
/// REST client for https://api.ericade.net/radio/v2/. Every call is a POST with a JSON body
/// that carries the API ticket ("Token", or "Password" on the news listing).
/// </summary>
public sealed class EricadeApi : IDisposable
{
    public const string ApiBase = "https://api.ericade.net/radio/v2/";
    public const string TokenUrl = "https://radio.ericade.net/get-token/";
    public const string UserAgent = "EZListener/1.0";

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTime _tokenGoodUntil;

    public EricadeApi()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public HttpClient Http => _http;

    // ---------------------------------------------------------------- token

    public async Task<string> GetTokenAsync(bool force = false, CancellationToken ct = default)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _token is not null && DateTime.UtcNow < _tokenGoodUntil) return _token;

            using var resp = await _http.GetAsync(TokenUrl, ct).ConfigureAwait(false);
            var raw = (await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim().Trim('"');
            if (!resp.IsSuccessStatusCode || raw.Length < 20 || raw.Contains('<') || raw.Contains(' '))
                throw new ApiException($"Could not get an API token (HTTP {(int)resp.StatusCode}).", (int)resp.StatusCode);

            _token = raw;
            _tokenGoodUntil = TokenExpiry(raw);
            return raw;
        }
        finally { _tokenLock.Release(); }
    }

    /// <summary>The token is a JWT; honour its "exp" when it has one, otherwise re-fetch every five minutes.</summary>
    private static DateTime TokenExpiry(string jwt)
    {
        var fallback = DateTime.UtcNow.AddMinutes(5);
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return fallback;
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var payload = J.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            var exp = payload.Long("exp");
            if (exp <= 0) return fallback;
            var until = DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime.AddSeconds(-30);
            return until > DateTime.UtcNow ? until : fallback;
        }
        catch (Exception) { return fallback; }
    }

    // ----------------------------------------------------------------- core

    /// <summary>
    /// POSTs a body and returns the parsed answer, or null for HTTP 204 (unchanged).
    /// Failures arrive as an envelope {message:"Failure", subcode, submessage} - sometimes with
    /// HTTP 200 on the data endpoints - and are thrown as <see cref="ApiException"/>.
    /// </summary>
    public async Task<JsonNode?> PostAsync(string path, JsonObject body, string tokenField = "Token",
        bool retryWithFreshToken = true, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            body[tokenField] = await GetTokenAsync(force: attempt > 0, ct).ConfigureAwait(false);
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(ApiBase + path, content, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (resp.StatusCode == HttpStatusCode.NoContent) return null;

            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var json = J.Parse(text);
            var failed = json.Str("message") == "Failure";

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = (int)(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
                throw new ApiException(Describe(json, "Too many requests - try again later."), status,
                    json.Str("subcode"), retry);
            }

            if (!failed && resp.IsSuccessStatusCode)
            {
                if (json is null) throw new ApiException("The API returned something that is not JSON.", status);
                return json;
            }

            // A stale API ticket is the one failure worth a second try - but never on the user
            // endpoints, where a repeated login would count twice against the lockout.
            if (retryWithFreshToken && attempt == 0 && status is 200 or 400 or 401) continue;

            throw new ApiException(Describe(json, $"The API answered HTTP {status}."), status, json.Str("subcode"));
        }
    }

    private static string Describe(JsonNode? json, string fallback)
    {
        var sub = json.Str("submessage");
        if (sub.Length > 0) return sub;
        var code = json.Str("subcode");
        return code.Length > 0 ? code : fallback;
    }

    // ------------------------------------------------------------ data calls

    public async Task<Track?> NowPlayingAsync(int stationId, CancellationToken ct = default)
    {
        var json = await PostAsync("nowplaying/", new JsonObject
        {
            ["StationID"] = stationId,
            ["NowPlaying"] = 1,
            ["Sequence"] = 0,
            ["ReturnNextUp"] = 0,
            ["ReturnPlayList"] = 1,
        }, ct: ct).ConfigureAwait(false);
        var first = json.Arr("Tracks").FirstOrDefault();
        return first is JsonObject ? Track.FromJson(first) : null;
    }

    public async Task<List<Station>> StationDetailsAsync(CancellationToken ct = default)
    {
        var json = await PostAsync("privileges/stationdetails", new JsonObject(), ct: ct).ConfigureAwait(false);
        var list = new List<Station>();
        if (json.Get("StationData") is JsonObject stations)
        {
            foreach (var (key, value) in stations)
            {
                var id = value.Int("StationID");
                if (id <= 0) continue;
                list.Add(new Station
                {
                    StationID = id,
                    Name = value.Str("Name", key),
                    Description = value.Str("Description"),
                    StreamUrl = value.Str("StreamURL"),
                    Image = value.Str("Image"),
                });
            }
        }
        return list;
    }

    /// <summary>Podcast episodes, newest first. Note this route reads the ticket from "Password".</summary>
    public async Task<List<PodcastEpisode>> PodcastsAsync(int limit, int skip, string search, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["StationID"] = 2,
            ["Podcasts"] = 2,
            ["News"] = 0,
            ["Limit"] = limit,
            ["Skip"] = skip,
            ["IncludeTags"] = 1,
            ["ReturnTranscripts"] = 0,
        };
        if (!string.IsNullOrWhiteSpace(search))
            body["Search"] = search.Trim().Length > 30 ? search.Trim()[..30] : search.Trim();

        var json = await PostAsync("news", body, tokenField: "Password", ct: ct).ConfigureAwait(false);
        var list = new List<PodcastEpisode>();
        // "Nothing found" comes back as an array of strings rather than objects.
        foreach (var item in json.Arr("Tracks"))
            if (item is JsonObject)
            {
                var ep = PodcastEpisode.FromJson(item);
                if (ep.PodcastUrl.Length > 0) list.Add(ep);
            }
        return list;
    }

    // ------------------------------------------------------------ user calls

    public async Task<UserSession> LoginAsync(string identifier, string password, bool remember, CancellationToken ct = default)
    {
        var json = await PostAsync("authenticate/login", new JsonObject
        {
            ["Identifier"] = identifier,
            ["Password"] = password,
            ["Remember"] = remember ? 1 : 0,
            ["UserAgent"] = UserAgent,
        }, retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
        return ToSession(json, json.Str("UserToken"));
    }

    public async Task<UserSession> ValidateAsync(string userToken, CancellationToken ct = default)
    {
        var json = await PostAsync("authenticate/validate", new JsonObject { ["UserToken"] = userToken },
            retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
        return ToSession(json, userToken);
    }

    public async Task<UserSession> RefreshAsync(string userToken, CancellationToken ct = default)
    {
        var json = await PostAsync("authenticate/refresh", new JsonObject
        {
            ["UserToken"] = userToken,
            ["UserAgent"] = UserAgent,
        }, retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
        return ToSession(json, json.Str("UserToken", userToken));
    }

    public async Task LogoutAsync(string userToken, CancellationToken ct = default)
    {
        await PostAsync("authenticate/logout", new JsonObject { ["UserToken"] = userToken, ["AllSessions"] = 0 },
            retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
    }

    private static UserSession ToSession(JsonNode? json, string userToken)
    {
        if (userToken.Length == 0) throw new ApiException("The login answer carried no user token.");
        var user = json.Get("User");
        return new UserSession
        {
            UserToken = userToken,
            Expires = json.Long("Expires"),
            DisplayName = user.Str("DisplayName", user.Str("Username")),
            Privilege = user.Str("Privilege"),
        };
    }

    public Task<SocketTicket> ChatTicketAsync(string userToken, CancellationToken ct = default) =>
        TicketAsync("chat/ticket", userToken, ct);

    public Task<SocketTicket> AdminTicketAsync(string userToken, CancellationToken ct = default) =>
        TicketAsync("admindata/ticket", userToken, ct);

    private async Task<SocketTicket> TicketAsync(string path, string userToken, CancellationToken ct)
    {
        var json = await PostAsync(path, new JsonObject { ["UserToken"] = userToken },
            retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
        var ticket = json.Str("Ticket");
        if (ticket.Length == 0) throw new ApiException("The API issued no ticket.");
        return new SocketTicket
        {
            Ticket = ticket,
            Name = json.Str("Name"),
            Privilege = json.Str("Privilege"),
            CanSend = json.Flag("CanSend"),
            MaxLength = json.Int("MaxLength", 500),
        };
    }

    /// <summary>The stored administrators' alerts, newest first.</summary>
    public async Task<List<AdminAlert>> AdminAlertsAsync(string userToken, int limit, CancellationToken ct = default)
    {
        var json = await PostAsync("admindata/list", new JsonObject
        {
            ["UserToken"] = userToken,
            ["Skip"] = 0,
            ["Limit"] = limit,
        }, retryWithFreshToken: false, ct: ct).ConfigureAwait(false);
        return json.Arr("Alerts").Select(AdminAlert.FromJson).ToList();
    }

    public async Task<byte[]?> DownloadAsync(string url, CancellationToken ct = default)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        try { return await _http.GetByteArrayAsync(url, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }
}
