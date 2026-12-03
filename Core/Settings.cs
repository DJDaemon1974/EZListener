using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EZListener.Core;

/// <summary>Per-user settings in %AppData%\EZListener\settings.json.</summary>
public sealed class Settings
{
    public int StationID { get; set; } = 1;
    public double Volume { get; set; } = 80;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool PopupOnTrackChange { get; set; } = true;
    public bool NotifyAdminAlerts { get; set; } = true;
    public bool TrayHintShown { get; set; }

    /// <summary>Station feed: every event, or only requests, ratings and alerts.</summary>
    public bool FeedAllEvents { get; set; } = true;

    /// <summary>Origin header for the chat and alerts sockets. Empty sends none (a non-browser client).</summary>
    public string WebSocketOrigin { get; set; } = "";

    /// <summary>The user token, encrypted with Windows DPAPI for the current Windows account.</summary>
    public string ProtectedUserToken { get; set; } = "";
    public long UserTokenExpires { get; set; }
    public long UserTokenIssued { get; set; }

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EZListener", "settings.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Options) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public string GetUserToken()
    {
        if (ProtectedUserToken.Length == 0) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedUserToken), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }

    public void SetUserToken(string token, long expires)
    {
        if (token.Length == 0)
        {
            ProtectedUserToken = "";
            UserTokenExpires = 0;
            UserTokenIssued = 0;
            return;
        }
        ProtectedUserToken = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
        UserTokenExpires = expires;
        UserTokenIssued = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }
}
