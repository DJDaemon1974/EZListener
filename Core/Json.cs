using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EZListener.Core;

/// <summary>
/// Defensive JSON accessors. The ERICADE API returns many numbers as strings on its older
/// endpoints ("TrackID": "10147"), so every reader here accepts either form.
/// </summary>
internal static class J
{
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    public static JsonNode? Get(this JsonNode? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;

    public static string? AsString(JsonNode? value)
    {
        if (value is not JsonValue jv) return null;
        return jv.TryGetValue<string>(out var s) ? s : jv.ToJsonString();
    }

    public static string Str(this JsonNode? node, string key, string fallback = "") =>
        AsString(node.Get(key)) ?? fallback;

    public static double? AsDouble(JsonNode? value)
    {
        if (value is not JsonValue jv) return null;
        if (jv.TryGetValue<double>(out var d)) return d;
        if (jv.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        if (jv.TryGetValue<string>(out var s) &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public static double? Dbl(this JsonNode? node, string key) => AsDouble(node.Get(key));

    public static long Long(this JsonNode? node, string key, long fallback = 0)
    {
        var d = node.Dbl(key);
        return d is null || double.IsNaN(d.Value) || double.IsInfinity(d.Value) ? fallback : (long)Math.Round(d.Value);
    }

    public static int Int(this JsonNode? node, string key, int fallback = 0) => (int)node.Long(key, fallback);

    public static bool Flag(this JsonNode? node, string key) => node.Int(key) != 0;

    public static IEnumerable<JsonNode> Arr(this JsonNode? node, string key)
    {
        if (node.Get(key) is not JsonArray a) yield break;
        foreach (var item in a)
            if (item is not null) yield return item;
    }

    public static IEnumerable<string> StrArr(this JsonNode? node, string key)
    {
        foreach (var item in node.Arr(key))
        {
            var s = AsString(item);
            if (!string.IsNullOrWhiteSpace(s)) yield return s;
        }
    }

    public static DateTimeOffset? Epoch(this JsonNode? node, string key)
    {
        var v = node.Long(key);
        if (v <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(v); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
