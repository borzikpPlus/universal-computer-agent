using System.Text.Json;

namespace Uca.Core;

/// <summary>
/// What a wait condition matched: an element (Node) or a whole window (Node null), by window handle; or, with Tab set
/// (Window 0), a page element of that tab as the page's own line.
/// </summary>
public readonly record struct Hit(long Window, ElementNode? Node, int Tab = 0, string? Line = null);

/// <summary>
/// The any/all/not combinators of wait conditions. Only what makes the whole condition true is evidence: the branch
/// of an any that held, every branch of an all, never what a negated condition matched.
/// </summary>
public static class Conditions
{
    /// <param name="leaf">Evaluates one plain condition; adds what it matched to its list when that list is not null.</param>
    /// <param name="hits">Receives what the condition matched, only when it holds; null when the caller needs no evidence.</param>
    public static bool Eval(JsonElement c, List<Hit>? hits, Func<JsonElement, List<Hit>?, bool> leaf)
    {
        if (Get(c, "any") is { ValueKind: JsonValueKind.Array } any)
        {
            foreach (var x in any.EnumerateArray())
            {
                var mine = hits is null ? null : new List<Hit>();
                if (!Eval(x, mine, leaf)) continue;
                if (mine is not null) hits!.AddRange(mine);
                return true;
            }
            return false;
        }
        if (Get(c, "all") is { ValueKind: JsonValueKind.Array } all)
        {
            var mine = hits is null ? null : new List<Hit>();
            foreach (var x in all.EnumerateArray())
                if (!Eval(x, mine, leaf)) return false;
            if (mine is not null) hits!.AddRange(mine);
            return true;
        }
        if (Obj(c, "not") is { } not) return !Eval(not, null, leaf);
        var own = hits is null ? null : new List<Hit>();
        if (!leaf(c, own)) return false;
        if (own is not null) hits!.AddRange(own);
        return true;
    }

    /// <summary>Every plain condition inside c, walked as <see cref="Eval"/> reads it, and whether a not encloses it.</summary>
    public static IEnumerable<(JsonElement Leaf, bool Negated)> Leaves(JsonElement c, bool negated = false)
    {
        var list = Get(c, "any") is { ValueKind: JsonValueKind.Array } any ? any
            : Get(c, "all") is { ValueKind: JsonValueKind.Array } all ? all : (JsonElement?)null;
        if (list is { } l)
        {
            foreach (var x in l.EnumerateArray())
                foreach (var leaf in Leaves(x, negated)) yield return leaf;
            yield break;
        }
        if (Obj(c, "not") is { } not)
        {
            foreach (var leaf in Leaves(not, true)) yield return leaf;
            yield break;
        }
        yield return (c, negated);
    }

    static JsonElement? Get(JsonElement c, string name) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    /// <summary>An object, or one the model sent as a string (as the host's argument reader accepts).</summary>
    internal static JsonElement? Obj(JsonElement c, string name)
    {
        if (Get(c, name) is not { } v) return null;
        if (v.ValueKind == JsonValueKind.Object) return v;
        if (v.ValueKind != JsonValueKind.String || v.GetString() is not { } s || !s.TrimStart().StartsWith('{')) return null;
        foreach (var candidate in new[] { s, s.Replace('\'', '"') })
        {
            try
            {
                var e = JsonDocument.Parse(candidate).RootElement.Clone();
                if (e.ValueKind == JsonValueKind.Object) return e;
            }
            catch (JsonException) { }
        }
        return null;
    }
}
