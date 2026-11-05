using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>Element selector: {"role":"button","name~":"save","id":"...","class":"...","nth":0}.</summary>
public sealed class Selector
{
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? NameContains { get; init; }
    public string? NamePrefix { get; init; }
    public Regex? NameRegex { get; init; }
    public string? Id { get; init; }
    public string? Class { get; init; }
    public int? Nth { get; init; }

    public bool IsEmpty => Role is null && Name is null && NameContains is null && NamePrefix is null
                           && NameRegex is null && Id is null && Class is null;

    /// <summary>
    /// A substring every match's name contains, for a provider-side MatchSubstring condition when no exact name is
    /// given: name~, else the name^ prefix, else the longest literal the name/ regex requires. Matches re-checks all.
    /// </summary>
    public string? NameSubstring => Name is not null ? null
        : !string.IsNullOrEmpty(NameContains) ? NameContains
        : !string.IsNullOrEmpty(NamePrefix) ? NamePrefix
        : RegexLiteral.Required(NameRegex?.ToString());

    /// <summary>No client-only name filter (name^, name/): the provider's first hit is a match, so FindFirst will do.</summary>
    public bool ProviderDecidesName => NamePrefix is null && NameRegex is null;

    public static Selector? FromJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        string? S(string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var regex = S("name/");
        Regex? rx = null;
        if (regex is not null)
        {
            try { rx = new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)); }
            catch (ArgumentException ex) { throw new UcaException(ErrorCodes.BadArgs, $"bad regex in name/: {ex.Message}"); }
        }
        var role = S("role");
        var sel = new Selector
        {
            Role = role is null ? null : Roles.Normalize(role),
            Name = S("name"),
            NameContains = S("name~"),
            NamePrefix = S("name^"),
            NameRegex = rx,
            Id = S("id"),
            Class = S("class"),
            Nth = !e.TryGetProperty("nth", out var n) || n.ValueKind != JsonValueKind.Number ? null
                : n.TryGetInt32(out var nth) && nth >= 0 ? nth
                : throw new UcaException(ErrorCodes.BadArgs, "nth must be a whole number ≥ 0"),
        };
        return sel.IsEmpty ? null : sel;
    }

    public bool Matches(ElementNode n)
    {
        if (Role is not null && !string.Equals(n.Role, Role, StringComparison.Ordinal)) return false;
        if (Name is not null && !string.Equals(n.Name.Trim(), Name.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (NameContains is not null && !n.Name.Contains(NameContains, StringComparison.OrdinalIgnoreCase)) return false;
        if (NamePrefix is not null && !n.Name.TrimStart().StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (NameRegex is not null)
        {
            try { if (!NameRegex.IsMatch(n.Name)) return false; }
            catch (RegexMatchTimeoutException) { throw new UcaException(ErrorCodes.BadArgs, "name/ regex is too slow (catastrophic backtracking); simplify it"); }
        }
        if (Id is not null && !string.Equals(n.AutomationId, Id, StringComparison.Ordinal)) return false;
        if (Class is not null && !string.Equals(n.ClassName, Class, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>Picks exactly one match (honouring nth) or throws a structured error.</summary>
    public ElementNode PickOne(IReadOnlyList<ElementNode> matches, string scope)
    {
        if (Nth is int i)
        {
            if (i >= 0 && i < matches.Count) return matches[i];
            throw new UcaException(ErrorCodes.TargetNotFound, $"{this} in {scope}: nth={i} but {matches.Count} match(es)");
        }
        if (matches.Count == 1) return matches[0];
        if (matches.Count == 0) throw new UcaException(ErrorCodes.TargetNotFound, $"{this} not found in {scope}", retryable: true);
        if (Innermost(matches) is { } inner) return inner;
        throw new UcaException(ErrorCodes.AmbiguousTarget,
            $"{matches.Count} elements match {this} in {scope}; add nth or narrow the selector")
        {
            Context = string.Join("; ", matches.Take(8).Select(m => $"e{m.Id} {m.Role} \"{Format.Clip(m.Name, 40)}\"")),
        };
    }

    /// <summary>
    /// Wrappers often repeat their content's role and name (Qt's InputField around its editor): matches nested inside
    /// each other are one control, and the innermost one does the work. Null when they are separate controls.
    /// </summary>
    static ElementNode? Innermost(IReadOnlyList<ElementNode> matches)
    {
        if (matches.Any(m => m.Bounds.IsEmpty || m.Role != matches[0].Role)) return null;
        // Stable sort: equal sizes keep tree order, where the descendant comes last.
        var bySize = matches.OrderByDescending(m => (long)m.Bounds.W * m.Bounds.H).ToList();
        for (int i = 1; i < bySize.Count; i++)
            if (!bySize[i - 1].Bounds.Contains(bySize[i].Bounds)) return null;
        return bySize[^1];
    }

    public override string ToString()
    {
        var sb = new StringBuilder("{");
        void Add(string k, string? v) { if (v is not null) sb.Append(sb.Length > 1 ? "," : "").Append(k).Append(':').Append(v); }
        Add("role", Role); Add("name", Name); Add("name~", NameContains); Add("name^", NamePrefix);
        Add("name/", NameRegex?.ToString()); Add("id", Id); Add("class", Class); Add("nth", Nth?.ToString());
        return sb.Append('}').ToString();
    }
}

/// <summary>Window selector: {"process":"code","title~":"README","class":"..."}.</summary>
public sealed class WindowSelector
{
    public string? Process { get; init; }
    public string? Title { get; init; }
    public string? TitleContains { get; init; }
    public string? Class { get; init; }
    /// <summary>Also match windows hidden to the tray; without it they match nothing (as before they were tracked).</summary>
    public bool Hidden { get; init; }

    public static WindowSelector? FromJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        string? S(string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var ws = new WindowSelector
        {
            Process = S("process")?.Replace(".exe", "", StringComparison.OrdinalIgnoreCase),
            Title = S("title"),
            TitleContains = S("title~"),
            Class = S("class"),
            Hidden = e.TryGetProperty("hidden", out var hv) && hv.ValueKind == JsonValueKind.True,
        };
        return ws.Process is null && ws.Title is null && ws.TitleContains is null && ws.Class is null ? null : ws;
    }

    public bool Matches(WindowInfo w) =>
        (Process is null || string.Equals(w.App, Process, StringComparison.OrdinalIgnoreCase)) &&
        (Title is null || string.Equals(w.Title, Title, StringComparison.OrdinalIgnoreCase)) &&
        (TitleContains is null || w.Title.Contains(TitleContains, StringComparison.OrdinalIgnoreCase)) &&
        (Class is null || string.Equals(w.ClassName, Class, StringComparison.OrdinalIgnoreCase)) &&
        (Hidden || !w.Has(WindowFlags.Hidden));

    public override string ToString() =>
        "{" + string.Join(",", new[] { ("process", Process), ("title", Title), ("title~", TitleContains), ("class", Class), ("hidden", Hidden ? "true" : null) }
            .Where(p => p.Item2 is not null).Select(p => $"{p.Item1}:{p.Item2}")) + "}";
}
