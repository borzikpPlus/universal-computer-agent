using System.Text.Json;
using Uca.Core;

namespace Uca.Host;

/// <summary>Tolerant accessors for tool arguments (models sometimes send numbers as strings).</summary>
static class A
{
    public static JsonElement? Get(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static string? Str(JsonElement a, string name) => Get(a, name) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString(),
        { ValueKind: JsonValueKind.Number } v => v.GetRawText(),
        _ => null,
    };

    public static int? Int(JsonElement a, string name) => Get(a, name) switch
    {
        { ValueKind: JsonValueKind.Number } v => (int)v.GetDouble(),
        { ValueKind: JsonValueKind.String } v when int.TryParse(v.GetString(), out var i) => i,
        _ => null,
    };

    public static bool Bool(JsonElement a, string name, bool dflt = false) => Get(a, name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } v => v.GetString() is "true" or "1",
        _ => dflt,
    };

    /// <summary>Object argument; also accepts one the model sent as a string ("{'process': 'firefox'}", seen in the wild).</summary>
    public static JsonElement? Obj(JsonElement a, string name) => Get(a, name) switch
    {
        { ValueKind: JsonValueKind.Object } v => v,
        { ValueKind: JsonValueKind.String } s when s.GetString() is { } str && str.TrimStart().StartsWith('{') => Loose(str, JsonValueKind.Object),
        _ => null,
    };

    /// <summary>Array argument; also accepts a JSON array sent as a string.</summary>
    public static JsonElement? Arr(JsonElement a, string name) => Get(a, name) switch
    {
        { ValueKind: JsonValueKind.Array } v => v,
        { ValueKind: JsonValueKind.String } s when s.GetString() is { } str && str.TrimStart().StartsWith('[') => Loose(str, JsonValueKind.Array),
        _ => null,
    };

    static JsonElement? Loose(string s, JsonValueKind kind)
    {
        foreach (var candidate in new[] { s, s.Replace('\'', '"') })
        {
            try
            {
                var e = JsonDocument.Parse(candidate).RootElement.Clone();
                if (e.ValueKind == kind) return e;
            }
            catch (JsonException) { }
        }
        return null;
    }

    public static int[]? Ints(JsonElement a, string name)
    {
        if (Arr(a, name) is not { } v) return null;
        try { return v.EnumerateArray().Select(x => (int)x.GetDouble()).ToArray(); }
        catch (InvalidOperationException) { throw new UcaException(ErrorCodes.BadArgs, $"{name} must be an array of numbers"); }
    }
}
