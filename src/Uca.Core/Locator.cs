using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// What a saved workflow keeps of a step's window and element instead of its session ref (w5.e12 names nothing after a
/// restart, or another element): the window by process and class, plus its title when the step must happen in that
/// very chat or document (a confirmed action) or when another window of the app would match too; the element by
/// AutomationId (with its name too where ids are positions in a list), else role + name, where a name ending in a
/// counter or a time ("Входящие (12)") may differ in that number only. Only a locator that picks exactly this element
/// among the ones read in the window, and this window among the open ones, is used (the replay then needs a unique
/// match too; there is no nth). A value the agent passed in (a workflow argument or a plan var, 3+ chars) that is the
/// whole name, or a whole word run of the title, stays its ${var}: the workflow works for other values. A confirmed
/// action keeps its literal element name and never loosens it.
/// </summary>
public sealed partial record Locator(string Process, string? Class, string? TitleContains, string? Role, string? Id, string? Name, string? NameRegex)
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
        if (Name is not null) o["name"] = Name;
        else if (NameRegex is not null) o["name/"] = NameRegex;
        return o;
    }

    const int MinVar = 3;

    /// <summary>Item roles whose AutomationIds are often their position ("row-3"): the id alone may name another item later.</summary>
    static bool PositionalId(string role, string id) => role is "listitem" or "treeitem" or "row" or "cell" or "tabitem" or "menuitem"
        && id.Any(char.IsAsciiDigit);

    /// <summary>
    /// The locator of <paramref name="e"/> (null: the window alone) in <paramref name="w"/>; null when the element has no
    /// unique one among <paramref name="known"/> (the window's elements read lately), when the window cannot be told
    /// apart from the others in <paramref name="windows"/>, or when it is OCR pixels.
    /// </summary>
    /// <param name="vars">Values the agent passed in (workflow arguments, plan vars), not values the run read.</param>
    public static Locator? For(WindowInfo w, ElementNode? e, IReadOnlyList<ElementNode> known, bool needTitle,
        IReadOnlyDictionary<string, string> vars, IReadOnlyList<WindowInfo>? windows = null)
    {
        if (string.IsNullOrEmpty(w.App)) return null;
        var cls = w.ClassName.Length > 0 ? w.ClassName : null;
        var sameApp = windows?.Where(o => string.Equals(o.App, w.App, StringComparison.OrdinalIgnoreCase)
                                          && (cls is null || string.Equals(o.ClassName, cls, StringComparison.OrdinalIgnoreCase))).ToList() ?? [];
        // Another window of the app would match process + class: only its title tells them apart.
        if (sameApp.Any(o => o.Handle != w.Handle)) needTitle = true;
        string? title = null;
        if (needTitle)
        {
            if (w.Title.Length == 0) return null;
            if (sameApp.Count(o => o.Title.Contains(w.Title, StringComparison.OrdinalIgnoreCase)) > 1) return null;
            title = Parametrize(w.Title, vars);
        }
        var win = new Locator(w.App, cls, title, null, null, null, null);
        if (e is null) return win;
        if (e.Src == ElementSource.Ocr || e.Role.Length == 0) return null;
        var pool = known.Any(n => n.Id == e.Id) ? known : [.. known, e];
        var name = e.Name.Trim();

        if (!string.IsNullOrEmpty(e.AutomationId) && !e.AutomationId.All(char.IsAsciiDigit)) // numeric ids are runtime counters
        {
            bool positional = PositionalId(e.Role, e.AutomationId);
            if (!(positional && name.Length == 0)
                && Picks(new Selector { Role = e.Role, Id = e.AutomationId, Name = positional ? name : null }, pool, e))
                return win with { Role = e.Role, Id = e.AutomationId, Name = positional ? name : null };
        }
        if (name.Length == 0) return null;
        // The agent's own value is the name (a chat picked by what the plan typed): kept as its ${var}, never loosened.
        if (!needTitle && WholeVar(name, vars) is { } v && Picks(new Selector { Role = e.Role, Name = name }, pool, e))
            return win with { Role = e.Role, Name = v };
        // A counter or a time in the name changes by the next run ("Входящие (12)" → "(13)"): only that tail may differ
        // ("Иван Петров" without a number, or "Pay 5000" for a confirmed "Pay 500", never match).
        if (!needTitle && CounterPattern(name) is { } rx
            && Picks(new Selector { Role = e.Role, NameRegex = new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)) }, pool, e))
            return win with { Role = e.Role, NameRegex = rx };
        if (Picks(new Selector { Role = e.Role, Name = name }, pool, e))
            return win with { Role = e.Role, Name = name };
        return null;
    }

    static bool Picks(Selector sel, IReadOnlyList<ElementNode> pool, ElementNode e)
    {
        var matches = pool.Where(sel.Matches).ToList();
        try { return matches.Count > 0 && sel.PickOne(matches, "").Id == e.Id; }
        catch (UcaException) { return false; } // ambiguous
    }

    /// <summary>The ${var} whose value is the whole name.</summary>
    static string? WholeVar(string name, IReadOnlyDictionary<string, string> vars) =>
        vars.Where(v => v.Value.Trim().Length >= MinVar && string.Equals(v.Value.Trim(), name, StringComparison.OrdinalIgnoreCase))
            .Select(v => "${" + v.Key + "}").FirstOrDefault();

    /// <summary>The title with every var value in it (longest first, whole words only: "Ann" is not in "Annual") as its ${var}.</summary>
    static string Parametrize(string title, IReadOnlyDictionary<string, string> vars)
    {
        foreach (var (k, v) in vars.Where(v => v.Value.Trim().Length >= MinVar).OrderByDescending(v => v.Value.Length))
            title = Regex.Replace(title, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(v.Trim())}(?![\p{{L}}\p{{N}}])", ("${" + k + "}").Replace("$", "$$"),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return title;
    }

    /// <summary>
    /// "Входящие (12)" → "Входящие": the part before a trailing number, when it holds a letter and 3+ chars (a phone
    /// number or a sum has no head of its own); null without one.
    /// </summary>
    public static string? StableHead(string name)
    {
        var m = TrailingNumber().Match(name);
        if (!m.Success) return null;
        var head = m.Groups[1].Value.TrimEnd();
        return head.Trim().Length >= MinVar && head.Any(char.IsLetter) ? head : null;
    }

    /// <summary>An anchored name/ that matches this name with any other number in its trailing counter, nothing else.</summary>
    public static string? CounterPattern(string name) =>
        StableHead(name) is { } head ? "^" + Regex.Escape(head) + @"[\s,:;·•\-–—(\[]*\d[\d\s:.,/)\]]*$" : null;

    [GeneratedRegex(@"^(.+?)[\s,:;·•\-–—(\[]*\d[\d\s:.,/)\]]*$")]
    private static partial Regex TrailingNumber();
}
