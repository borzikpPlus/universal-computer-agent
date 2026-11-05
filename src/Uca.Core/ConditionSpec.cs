using System.Text.Json;

namespace Uca.Core;

public enum ConditionKind { Window, Foreground, Gone, Exists, Text, Changed }

/// <summary>
/// Where a condition looks: a ref (w9, w9.e4 = inside that element, t3 = a browser tab), a window selector, or, with
/// both null, the window the session works in.
/// </summary>
public readonly record struct ConditionScope(Ref? Ref, WindowSelector? Window)
{
    public bool IsTab => Ref is { Scope: 't' };
}

/// <summary>One plain wait condition (any/all/not are <see cref="Conditions"/>), parsed and checked up front.</summary>
/// <param name="Query">The element selector as sent (a tab's page applies it itself).</param>
/// <param name="New">Only elements that were not there when the wait began count.</param>
/// <param name="Role">For changed: only lines of this role count.</param>
public sealed record ConditionSpec(ConditionKind Kind, ConditionScope Scope, Selector? Element = null, JsonElement Query = default,
    bool New = false, string? Role = null)
{
    public static ConditionSpec Parse(JsonElement c)
    {
        if (Conditions.Obj(c, "window") is { } ws && !c.TryGetProperty("role", out _) && WindowSelector.FromJson(ws) is { } wsel && c.EnumerateObject().Count() == 1)
            return new(ConditionKind.Window, new(null, wsel));
        if (Conditions.Obj(c, "fg") is { } fgs && WindowSelector.FromJson(fgs) is { } fsel)
            return new(ConditionKind.Foreground, new(null, fsel));
        if (Get(c, "gone") is { } gone)
        {
            if (gone.ValueKind == JsonValueKind.String) return new(ConditionKind.Gone, new(ScopeRef(gone.GetString()!, items: true), null));
            if (Conditions.Obj(c, "gone") is { } go && WindowSelector.FromJson(go) is { } gsel) return new(ConditionKind.Gone, new(null, gsel));
            throw new UcaException(ErrorCodes.BadArgs, "gone needs a ref (w9, w9.e3, t3) or a window selector");
        }
        if (Conditions.Obj(c, "exists") is { } ex)
            return new(ConditionKind.Exists, ScopeOf(ex), Selector.FromJson(ex) ?? throw NoSelector(), ex, Flag(ex, "new"));
        if (Get(c, "text") is { ValueKind: JsonValueKind.String or JsonValueKind.Number } tv)
        {
            var text = tv.ValueKind == JsonValueKind.String ? tv.GetString()! : tv.GetRawText(); // {text:42} as the host's reader takes it
            var q = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["name~"] = text });
            return new(ConditionKind.Text, ScopeOf(c), new Selector { NameContains = text }, q, Flag(c, "new"));
        }
        if (Get(c, "changed") is { ValueKind: JsonValueKind.String } changed)
        {
            var r = ScopeRef(changed.GetString()!, items: true);
            if (r is { Scope: 't', HasItem: true }) throw new UcaException(ErrorCodes.BadArgs, "changed takes w9, w9.e4 or t3 (a whole tab)");
            return new(ConditionKind.Changed, new(r, null), Role: Get(c, "role") is { ValueKind: JsonValueKind.String } role ? role.GetString() : null);
        }
        throw new UcaException(ErrorCodes.BadArgs, $"unknown condition {Format.Clip(c.GetRawText(), 120)}");
    }

    static UcaException NoSelector() => new(ErrorCodes.BadArgs, "condition needs an element selector");

    static JsonElement? Get(JsonElement c, string name) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    static bool Flag(JsonElement c, string name) => Get(c, name) is { } v &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.String && v.GetString() is "true");

    /// <summary>The "window" of an exists/text condition: a ref (w9, w9.e4, t3), a selector, or the session's window.</summary>
    static ConditionScope ScopeOf(JsonElement c)
    {
        if (Conditions.Obj(c, "window") is { } wo) return new(null, WindowSelector.FromJson(wo));
        if (Get(c, "window") is { ValueKind: JsonValueKind.String } w)
        {
            var r = ScopeRef(w.GetString()!, items: true);
            if (r is { Scope: 't', HasItem: true }) throw new UcaException(ErrorCodes.BadArgs, "a tab scope is t3 (the whole page)");
            return new(r, null);
        }
        return default;
    }

    static Ref ScopeRef(string s, bool items)
    {
        if (!Ref.TryParse(s, out var r) || r.Scope is not ('w' or 't') || r.HasItem && (!items || r.Item != 'e'))
            throw new UcaException(ErrorCodes.BadArgs, $"bad ref '{s}' (expected w9, w9.e3, t3 or t3.e5)");
        return r;
    }
}

/// <summary>An element a condition found: Id is the provider's identity (UIA RuntimeId / DOM element), Key its text+position.</summary>
public readonly record struct Match(Hit Hit, int Id, string Key)
{
    public static string KeyOf(ElementNode n) => $"{n.Role}|{n.Name}|{n.Bounds}";
}

/// <summary>A scope's current element lines, and the hit each line stands for.</summary>
public sealed record ScopeView(IReadOnlyDictionary<int, string> Lines, Func<int, Hit> HitOf);

/// <summary>What the platform answers for conditions: windows, refs, element searches, element lines.</summary>
public interface IConditionSource
{
    WindowInfo? Window(WindowSelector sel);
    WindowInfo? Foreground();
    /// <summary>The window, element or tab still exists.</summary>
    bool Alive(Ref r);
    /// <summary>Elements matching spec.Element / spec.Query in spec.Scope, in document order; none when the scope is gone.</summary>
    IReadOnlyList<Match> Find(ConditionSpec spec, int limit);
    /// <summary>The scope's element lines now; null when it is gone.</summary>
    ScopeView? View(Ref scope);
}

/// <summary>
/// Evaluates one wait's condition, check after check. new:true and changed compare against what the first check saw,
/// so a single check (an if step without wait) never finds either. The first check takes every such baseline before
/// any/all short-circuit, so a leaf behind a branch that is still false does not start late.
/// </summary>
public sealed class ConditionWatch(IConditionSource src)
{
    /// <summary>Matches a new:true baseline holds; a match beyond them is not seen (more than this many look-alikes).</summary>
    public const int NewLimit = 200;

    readonly Dictionary<string, (HashSet<int> Ids, HashSet<string> Keys)> _old = [];
    readonly Dictionary<string, IReadOnlyDictionary<int, string>> _lines = [];
    bool _first = true;

    public bool Eval(JsonElement c, List<Hit>? hits)
    {
        if (!_first) return Conditions.Eval(c, hits, Leaf);
        foreach (var (leaf, negated) in Conditions.Leaves(c))
        {
            var spec = ConditionSpec.Parse(leaf);
            if (!spec.New && spec.Kind != ConditionKind.Changed) continue;
            // Under not, the first check (nothing new yet) would make the whole condition true at once.
            if (negated) throw new UcaException(ErrorCodes.BadArgs, "new:true and changed cannot be inside not");
            Leaf(leaf, null);
        }
        try { return Conditions.Eval(c, hits, Leaf); }
        finally { _first = false; }
    }

    bool Leaf(JsonElement c, List<Hit>? hits)
    {
        var spec = ConditionSpec.Parse(c);
        // The baseline was taken a moment ago in this same check: nothing can be new against it.
        if (_first && (spec.New || spec.Kind == ConditionKind.Changed) && (_old.ContainsKey(c.GetRawText()) || _lines.ContainsKey(c.GetRawText())))
            return false;
        switch (spec.Kind)
        {
            case ConditionKind.Window: return Add(src.Window(spec.Scope.Window!), hits);
            case ConditionKind.Foreground: return Add(src.Foreground() is { } f && spec.Scope.Window!.Matches(f) ? f : null, hits);
            case ConditionKind.Gone: return spec.Scope.Ref is { } r ? !src.Alive(r) : src.Window(spec.Scope.Window!) is null;
            case ConditionKind.Exists or ConditionKind.Text when !spec.New:
                return Add(src.Find(spec, hits is null ? 1 : Format.EvidenceMatched), hits);
            case ConditionKind.Exists or ConditionKind.Text:
            {
                var all = src.Find(spec, NewLimit);
                var key = c.GetRawText();
                if (!_old.TryGetValue(key, out var old))
                {
                    // Both identities: a provider whose RuntimeIds change on every read still keeps text and position.
                    _old[key] = (all.Select(m => m.Id).ToHashSet(), all.Select(m => m.Key).ToHashSet());
                    return false;
                }
                return Add([.. all.Where(m => !old.Ids.Contains(m.Id) && !old.Keys.Contains(m.Key)).Take(Format.EvidenceMatched)], hits);
            }
            default:
            {
                if (src.View(spec.Scope.Ref!.Value) is not { } view) return false;
                var key = c.GetRawText();
                if (!_lines.TryGetValue(key, out var before))
                {
                    _lines[key] = view.Lines;
                    return false;
                }
                var ids = ChangeFilter.Significant(before, view.Lines, spec.Role);
                hits?.AddRange(ids.Take(Format.EvidenceMatched).Select(view.HitOf));
                return ids.Count > 0;
            }
        }
    }

    static bool Add(WindowInfo? w, List<Hit>? hits)
    {
        if (w is null) return false;
        hits?.Add(new Hit(w.Handle, null));
        return true;
    }

    static bool Add(IReadOnlyList<Match> found, List<Hit>? hits)
    {
        hits?.AddRange(found.Select(m => m.Hit));
        return found.Count > 0;
    }
}
