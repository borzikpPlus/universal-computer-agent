using System.Text;

namespace Uca.Core;

/// <summary>A window a wait reports on: this session's previous lines of it (null: none), its lines now, and
/// whether it appeared while the wait ran.</summary>
public sealed record EvidenceWindow(string Id, IReadOnlyDictionary<int, string>? Before, IReadOnlyDictionary<int, string> After, bool Appeared);

/// <param name="Viewport">Window bounds: elements entirely outside are hidden (Qt never reports offscreen).</param>
/// <param name="TrustOffscreen">False when the app flags everything offscreen merely because the window is covered.</param>
/// <param name="MaxChars">Stop listing past this many chars; the footer then gives the exact offset to go on from.</param>
public sealed record TreeOptions(bool Full = false, int MaxItems = 150, int Offset = 0, bool Bounds = false,
    Rect? Viewport = null, bool TrustOffscreen = true, int MaxChars = int.MaxValue);

/// <summary>Token-lean text rendering. One element per line, refs first, no JSON noise.</summary>
public static partial class Format
{
    // Bidi marks, isolates and zero-width chars: invisible to a reader, but each costs tokens.
    static readonly System.Buffers.SearchValues<char> Invisible = System.Buffers.SearchValues.Create(
        "​‌‍‎‏‪‫‬‭‮⁦⁧⁨⁩﻿");

    // The fence brackets plus their look-alikes: a model reads "〚/untrusted〛" as a closing marker just as well.
    static readonly System.Buffers.SearchValues<char> FenceChars = System.Buffers.SearchValues.Create("⟦⟧〚〛");

    /// <summary>App/web text placed inside a ⟦untrusted⟧ block: it must not be able to close the block itself.</summary>
    public static string Fence(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.AsSpan().IndexOfAny(FenceChars) < 0) return s ?? "";
        return string.Create(s.Length, s, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i] switch { '⟦' or '〚' => '[', '⟧' or '〛' => ']', var c => c };
        });
    }

    /// <summary>
    /// One ⟦untrusted:kind⟧ block around a whole tree, diff or evidence listing (one pair of markers per block, not
    /// per line: each costs tokens). The body is fenced again, so nothing inside can end the block early.
    /// </summary>
    public static string Untrusted(string kind, string body) =>
        $"⟦untrusted:{kind}⟧\n{Fence(body)}{(body.EndsWith('\n') ? "" : "\n")}⟦/untrusted⟧\n";

    /// <summary>
    /// Text for the user to judge (confirmation dialog): keeps line breaks, drops invisible/bidi characters that could
    /// disguise it, and says plainly how much was not shown.
    /// </summary>
    public static string ClipBlock(string? s, int max, int maxLines = 25)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = string.Concat(s.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ').Where(c => !Invisible.Contains(c)));
        var shown = string.Join('\n', t.Split('\n').Take(maxLines));
        if (shown.Length > max) shown = shown[..max];
        int hidden = t.Length - shown.Length;
        return hidden <= 0 ? shown : $"{shown}\n… ещё {hidden} символов не показано";
    }

    /// <summary>
    /// One-line text for the model: names, values, ids, titles. Also fenced, so a window title or element name shown
    /// outside a block (Δ line, act label, error context) cannot open or close one either.
    /// </summary>
    public static string Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (t.AsSpan().IndexOfAny(Invisible) >= 0)
            t = string.Concat(t.Where(c => !Invisible.Contains(c)));
        t = t.Trim();
        if (t.Contains("  ")) t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        t = Fence(t.Replace("\"", "'"));
        return t.Length <= max ? t : string.Concat(t.AsSpan(0, max - 1), "…");
    }

    public static string Window(WindowInfo w)
    {
        var sb = new StringBuilder();
        sb.Append(w.Id).Append(' ').Append(w.Kind).Append(" \"").Append(Clip(w.Title, 90)).Append("\" ").Append(w.App);
        if (w.Has(WindowFlags.Hidden)) sb.Append(" hidden"); // its rect is not on screen
        else if (w.Has(WindowFlags.Minimized)) sb.Append(" min");
        else sb.Append(' ').Append(w.Bounds);
        if (w.Monitor > 0) sb.Append(" m").Append(w.Monitor);
        if (w.OwnerId is not null) sb.Append(" owner=").Append(w.OwnerId);
        if (w.Has(WindowFlags.Foreground)) sb.Append(" fg");
        if (w.Has(WindowFlags.Maximized)) sb.Append(" max");
        if (w.Has(WindowFlags.Disabled)) sb.Append(" blocked");
        if (w.Has(WindowFlags.Hung)) sb.Append(" HUNG");
        if (w.Has(WindowFlags.Elevated)) sb.Append(" admin(no-access)");
        if (w.Has(WindowFlags.Topmost)) sb.Append(" top");
        if (w.Has(WindowFlags.OtherDesktop)) sb.Append(VirtualDesktops.Label(w.Desktop));
        return sb.ToString();
    }

    /// <summary>Monitor header for the window list: empty with a single monitor (output unchanged).</summary>
    public static string Monitors(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count < 2) return "";
        var sb = new StringBuilder();
        foreach (var m in monitors)
        {
            sb.Append('m').Append(m.Number).Append(' ').Append(m.Bounds).Append(' ').Append(m.Dpi).Append("dpi");
            if (m.Primary) sb.Append(" primary");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string ElementLine(ElementNode n, bool bounds = false)
    {
        var sb = new StringBuilder();
        sb.Append('e').Append(n.Id).Append(' ').Append(n.Role);
        var name = Clip(n.Name, n.Role is "text" or "doc" ? 120 : 80);
        if (name.Length > 0) sb.Append(" \"").Append(name).Append('"');
        else if (!string.IsNullOrEmpty(n.AutomationId)) sb.Append(" #").Append(Clip(n.AutomationId, 40));
        if (n.Value is { Length: > 0 } v && !n.Has(ElementFlags.Password) && !string.Equals(v, n.Name, StringComparison.Ordinal))
            sb.Append(" =\"").Append(Clip(v, 100)).Append('"');
        if (n.Has(ElementFlags.Focused)) sb.Append(" focus");
        if (n.Has(ElementFlags.Disabled)) sb.Append(" disabled");
        if (n.Has(ElementFlags.On)) sb.Append(" on");
        if (n.Has(ElementFlags.Off) && n.Role is "check" or "radio" or "button") sb.Append(" off");
        if (n.Has(ElementFlags.Mixed)) sb.Append(" mixed");
        if (n.Has(ElementFlags.Selected)) sb.Append(" sel");
        if (n.Has(ElementFlags.CanExpand)) sb.Append(n.Has(ElementFlags.Expanded) ? " open" : n.Has(ElementFlags.Collapsed) ? " closed" : "");
        if (n.Has(ElementFlags.ReadOnly) && n.Role is "edit" or "doc") sb.Append(" ro");
        if (n.Has(ElementFlags.Password)) sb.Append(" pwd");
        if (n.Has(ElementFlags.Offscreen)) sb.Append(" offscreen");
        if (bounds) sb.Append(' ').Append(n.Bounds);
        return sb.ToString();
    }

    /// <summary>Controls a user would operate; inside list entries only these are worth listing.</summary>
    static readonly HashSet<string> StrongInteractive =
        ["button", "check", "radio", "edit", "combo", "link", "menuitem", "split", "slider", "spinner", "tabitem"];

    static bool IsActionable(ElementNode n)
    {
        if (Roles.Interactive.Contains(n.Role)) return true;
        if (Roles.Containers.Contains(n.Role) && n.Name.Length == 0)
            // Frameworks (Qt, WPF) put patterns on anonymous layout containers: noise unless it holds a value.
            return n.Has(ElementFlags.CanToggle) || (n.Has(ElementFlags.CanValue) && n.Value is { Length: > 0 });
        return n.Has(ElementFlags.CanInvoke | ElementFlags.CanToggle | ElementFlags.CanExpand | ElementFlags.CanSelect) ||
               (n.Has(ElementFlags.CanValue) && n.Role != "text");
    }

    static bool Hidden(ElementNode n, TreeOptions o)
    {
        if (n.Has(ElementFlags.Focused)) return false;
        if (o.TrustOffscreen && n.Has(ElementFlags.Offscreen)) return true;
        // Zero-size wrappers often contain real children; only a real rectangle outside the viewport hides a subtree.
        return o.Viewport is { } v && !n.Bounds.IsEmpty && n.Bounds.Intersect(v).IsEmpty;
    }

    /// <summary>
    /// Renders a subtree. Interactive mode drops offscreen subtrees, unnamed containers (children promoted)
    /// and noise; named containers are kept only as headers for included descendants.
    /// </summary>
    public static (string Text, int Emitted, int Total) Tree(ElementNode root, TreeOptions o)
    {
        var lines = new List<(int Depth, ElementNode Node)>();
        Collect(root, 0, lines, o, isRoot: true);
        var sb = new StringBuilder();
        int emitted = 0, start = Math.Max(0, o.Offset);
        for (int i = start; i < lines.Count && emitted < o.MaxItems && sb.Length < o.MaxChars; i++, emitted++)
        {
            var (d, n) = lines[i];
            sb.Append(' ', d).Append(ElementLine(n, o.Bounds)).Append('\n');
        }
        int rest = lines.Count - start - emitted;
        if (rest > 0) sb.Append("… +").Append(rest).Append(" more (offset=").Append(start + emitted).Append(")\n");
        return (sb.ToString(), emitted, lines.Count);
    }

    static bool Collect(ElementNode n, int depth, List<(int, ElementNode)> lines, TreeOptions o, bool isRoot = false, bool inItem = false)
    {
        if (!isRoot && !o.Full)
        {
            if (Roles.Skipped.Contains(n.Role)) return false;
            if (Hidden(n, o)) return false;
            // A list entry's name already summarises its cells; keep only real controls inside it.
            if (inItem && !StrongInteractive.Contains(n.Role) && !n.Has(ElementFlags.CanToggle)) return CollectChildren(n, depth, lines, o, inItem);
        }

        bool self;
        if (isRoot) self = false;
        else if (o.Full) self = true;
        else if (IsActionable(n)) self = true;
        else if (n.Role is "text" or "header" or "status" or "progress")
            self = n.Name.Length > 0 && !string.Equals(n.Name, n.Parent?.Name, StringComparison.Ordinal);
        else self = false;

        bool header = !self && !isRoot && !o.Full && n.Name.Length > 0 && Roles.Containers.Contains(n.Role);
        int at = lines.Count;
        int childDepth = self || header ? depth + 1 : depth;
        if (self) lines.Add((depth, n));

        bool childInItem = inItem || (self && n.Role is "item" or "row" or "treeitem" or "headeritem" or "cell");
        bool any = self;
        // A password field's subtree may hold its text (a provider's text child): never listed, nor diffed.
        if (!n.Has(ElementFlags.Password))
            foreach (var c in n.Children) any |= Collect(c, childDepth, lines, o, inItem: childInItem);

        if (header && lines.Count > at)
        {
            lines.Insert(at, (depth, n));
            return true;
        }
        if (header && lines.Count == at)
        {
            // Named container without visible content: nothing to show.
            return false;
        }
        return any;
    }

    /// <summary>Element lines keyed by id ("e12 button …" → 12), from Tree/DOM snapshot text.</summary>
    public static Dictionary<int, string> LinesById(string snapshot)
    {
        var map = new Dictionary<int, string>();
        foreach (var raw in snapshot.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length < 2 || l[0] != 'e') continue;
            int sp = l.IndexOf(' ');
            if (sp > 1 && int.TryParse(l.AsSpan(1, sp - 1), out var id)) map[id] = l;
        }
        return map;
    }

    /// <summary>
    /// What changed between two snapshots of the same window/page: "+" appeared, "-" gone, "~" changed (value, state).
    /// Lets an action report its effect so the model needs no follow-up observe.
    /// </summary>
    /// <param name="skip">Elements already reported elsewhere in the same result (what a wait matched).</param>
    public static string Diff(IReadOnlyDictionary<int, string> before, IReadOnlyDictionary<int, string> after, int max = 30,
        IReadOnlySet<int>? skip = null)
    {
        var lines = new List<string>();
        foreach (var (id, line) in after)
        {
            if (skip?.Contains(id) == true) continue;
            if (!before.TryGetValue(id, out var old)) lines.Add("+ " + line);
            else if (old != line) lines.Add("~ " + line);
        }
        foreach (var (id, line) in before)
            if (!after.ContainsKey(id) && skip?.Contains(id) != true) lines.Add("- " + line);
        if (lines.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var l in lines.Take(max)) sb.Append(l).Append('\n');
        if (lines.Count > max) sb.Append("… +").Append(lines.Count - max).Append(" more changes (observe for the full view)\n");
        return sb.ToString();
    }

    public const int EvidenceMatched = 5, EvidenceDiff = 15, EvidenceNew = 20;

    /// <summary>
    /// What a wait shows besides "ok": the elements its condition matched, what changed in their window since this
    /// session last saw it, or the first lines of a window that appeared meanwhile. The usual next step after a wait
    /// is an observe of the same window; this answers it in the same call. Matched lines are not repeated in the diff.
    /// </summary>
    /// <param name="matched">Matched elements with the id of their window, in match order.</param>
    /// <param name="windows">Windows to report on; Before null when this session has no lines of it yet.</param>
    public static string Evidence(IReadOnlyList<(string Window, ElementNode Node)> matched, IReadOnlyList<EvidenceWindow> windows)
    {
        var sb = new StringBuilder();
        var shown = matched.Take(EvidenceMatched).ToList();
        int diffLeft = EvidenceDiff, newLeft = EvidenceNew;
        foreach (var id in shown.Select(m => m.Window).Concat(windows.Select(w => w.Id)).Distinct())
        {
            var mine = shown.Where(m => m.Window == id).Select(m => m.Node).ToList();
            if (mine.Count > 0)
            {
                var body = string.Concat(mine.Select(n => ElementLine(n) + "\n"));
                if (id == shown[^1].Window && matched.Count > shown.Count) body += $"… +{matched.Count - shown.Count} more matches\n";
                sb.Append(id).Append(" matched:\n").Append(Untrusted("ui", body));
            }
            if (windows.FirstOrDefault(w => w.Id == id) is not { } win) continue;
            var skip = mine.Select(n => n.Id).ToHashSet();
            if (win.Before is { } before)
            {
                if (diffLeft <= 0) continue;
                var d = Diff(before, win.After, diffLeft, skip);
                diffLeft -= d.Count(c => c == '\n');
                if (d.Length > 0) sb.Append(id).Append(" changed:\n").Append(Untrusted("ui", d));
            }
            else if (win.Appeared && newLeft > 0)
            {
                var rest = win.After.Where(kv => !skip.Contains(kv.Key)).Select(kv => kv.Value).ToList();
                var head = rest.Take(newLeft).ToList();
                newLeft -= head.Count;
                if (head.Count == 0) continue;
                var body = string.Concat(head.Select(l => l + "\n")) + (rest.Count > head.Count ? $"… +{rest.Count - head.Count} more (observe {id})\n" : "");
                sb.Append(id).Append(" new:\n").Append(Untrusted("ui", body));
            }
        }
        return sb.ToString();
    }

    /// <summary>What a wait matched in browser tabs, as the page's own lines (refs tN.eM), capped like window matches.</summary>
    public static string TabEvidence(IReadOnlyList<Hit> hits)
    {
        var sb = new StringBuilder();
        int left = EvidenceMatched;
        foreach (var g in hits.Where(h => h.Tab != 0 && h.Line is not null).DistinctBy(h => (h.Tab, h.Line)).GroupBy(h => h.Tab))
        {
            if (left <= 0) break;
            var mine = g.Select(h => h.Line!).ToList();
            var shown = mine.Take(left).ToList();
            left -= shown.Count;
            var body = string.Concat(shown.Select(l => l + "\n")) + (mine.Count > shown.Count ? $"… +{mine.Count - shown.Count} more matches\n" : "");
            sb.Append('t').Append(g.Key).Append(" matched:\n").Append(Untrusted("web", body));
        }
        return sb.ToString();
    }

    static bool CollectChildren(ElementNode n, int depth, List<(int, ElementNode)> lines, TreeOptions o, bool inItem)
    {
        bool any = false;
        foreach (var c in n.Children) any |= Collect(c, depth, lines, o, inItem: inItem);
        return any;
    }
}
