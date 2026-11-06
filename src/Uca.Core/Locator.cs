using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// What a saved workflow keeps of a step's window and element instead of its session ref (w5.e12 names nothing after a
/// restart, or another element): the window by process and class, plus its title when the step must happen in that
/// very chat or document (a confirmed action); the element by AutomationId, else role + name, else role + the name's
/// stable head (a name ending in a counter or a time). Only a locator that picks exactly this element among the ones
/// read in the window is used (the replay then needs a unique match too; there is no nth). A value the plan typed or
/// read (3+ chars) that is the whole name, or part of the title, stays its ${var}: the workflow works for other values.
/// </summary>
public sealed partial record Locator(string Process, string? Class, string? TitleContains, string? Role, string? Id, string? Name, string? NamePrefix)
{
    public bool HasElement => Role is not null;

    public JsonObject Window()
    {
        var o = new JsonObject { ["process"] = Process };
        if (Class is not null) o["class"] = Class;
        if (TitleContains is not null) o["title~"] = TitleContains;
        return o;
    }

    public JsonObject? Query()
    {
        if (Role is null) return null;
        var o = new JsonObject { ["role"] = Role };
        if (Id is not null) o["id"] = Id;
        else if (Name is not null) o["name"] = Name;
        else if (NamePrefix is not null) o["name^"] = NamePrefix;
        return o;
    }

    const int MinVar = 3;

    /// <summary>
    /// The locator of <paramref name="e"/> (null: the window alone) in <paramref name="w"/>; null when the element has no
    /// unique one among <paramref name="known"/> (the window's elements read lately) or is OCR pixels.
    /// </summary>
    public static Locator? For(WindowInfo w, ElementNode? e, IReadOnlyList<ElementNode> known, bool needTitle,
        IReadOnlyDictionary<string, string> vars)
    {
        if (string.IsNullOrEmpty(w.App)) return null;
        var title = needTitle && w.Title.Length > 0 ? Parametrize(w.Title, vars) : null;
        var win = new Locator(w.App, w.ClassName.Length > 0 ? w.ClassName : null, title, null, null, null, null);
        if (e is null) return win;
        if (e.Src == ElementSource.Ocr || e.Role.Length == 0) return null;
        var pool = known.Any(n => n.Id == e.Id) ? known : [.. known, e];

        if (!string.IsNullOrEmpty(e.AutomationId) && !e.AutomationId.All(char.IsAsciiDigit) // numeric ids are runtime counters
            && Picks(new Selector { Role = e.Role, Id = e.AutomationId }, pool, e))
            return win with { Role = e.Role, Id = e.AutomationId };
        var name = e.Name.Trim();
        if (name.Length == 0) return null;
        // A counter or a time in the name changes by the next run ("Входящие (12)" → "(13)"): its head first.
        if (StableHead(name) is { } head && Picks(new Selector { Role = e.Role, NamePrefix = head }, pool, e))
            return win with { Role = e.Role, NamePrefix = head };
        if (Picks(new Selector { Role = e.Role, Name = name }, pool, e))
            return win with { Role = e.Role, Name = needTitle ? name : WholeVar(name, vars) ?? name };
        return null;
    }

    static bool Picks(Selector sel, IReadOnlyList<ElementNode> pool, ElementNode e)
    {
        var matches = pool.Where(sel.Matches).ToList();
        try { return matches.Count > 0 && sel.PickOne(matches, "").Id == e.Id; }
        catch (UcaException) { return false; } // ambiguous
    }

    /// <summary>The ${var} whose value is the whole name (a chat picked by the name the plan typed).</summary>
    static string? WholeVar(string name, IReadOnlyDictionary<string, string> vars) =>
        vars.Where(v => v.Value.Trim().Length >= MinVar && string.Equals(v.Value.Trim(), name, StringComparison.OrdinalIgnoreCase))
            .Select(v => "${" + v.Key + "}").FirstOrDefault();

    /// <summary>The title with every var value in it (longest first) as its ${var}.</summary>
    static string Parametrize(string title, IReadOnlyDictionary<string, string> vars)
    {
        foreach (var (k, v) in vars.Where(v => v.Value.Trim().Length >= MinVar).OrderByDescending(v => v.Value.Length))
            title = title.Replace(v.Trim(), "${" + k + "}", StringComparison.OrdinalIgnoreCase);
        return title;
    }

    /// <summary>"Входящие (12)" → "Входящие", "Встреча 10:30" → "Встреча": the part before a trailing number; null without one.</summary>
    public static string? StableHead(string name)
    {
        var m = TrailingNumber().Match(name);
        return m.Success && m.Groups[1].Value.Trim().Length >= MinVar ? m.Groups[1].Value.TrimEnd() : null;
    }

    [GeneratedRegex(@"^(.+?)[\s,:;·•\-–—(\[]*\d[\d\s:.,/)\]]*$")]
    private static partial Regex TrailingNumber();
}
