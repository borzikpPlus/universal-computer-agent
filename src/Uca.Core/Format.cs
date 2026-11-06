using System.Text;

namespace Uca.Core;

/// <summary>A window a wait reports on: this session's previous lines of it (null: none), its lines now, and
/// whether it appeared while the wait ran.</summary>
public sealed record EvidenceWindow(string Id, IReadOnlyDictionary<int, string>? Before, IReadOnlyDictionary<int, string> After, bool Appeared);

/// <param name="Viewport">Window bounds: elements entirely outside are hidden (Qt never reports offscreen).</param>
/// <param name="TrustOffscreen">False when the app flags everything offscreen merely because the window is covered.</param>
/// <param name="MaxChars">Stop listing past this many chars; the footer then gives the exact offset to go on from.</param>
/// <param name="Collapse">
/// Template collapse and the skeleton over budget (see <see cref="Format.Tree"/>). Off for the per-window line cache
/// that action diffs compare: there every element keeps its own line.
/// </param>
public sealed record TreeOptions(bool Full = false, int MaxItems = 150, int Offset = 0, bool Bounds = false,
    Rect? Viewport = null, bool TrustOffscreen = true, int MaxChars = int.MaxValue, bool Collapse = true,
    int TokenBudget = TreeOptions.DefaultTokenBudget)
{
    /// <summary>
    /// Default observe body budget: above it the skeleton folds lists the focus is not in (P3.T8: a Discord-sized chat
    /// window lands under 900 tokens). 0 = lines only.
    /// </summary>
    public const int DefaultTokenBudget = 800;
}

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
        // Pixels read as text: may be misread, and acting on it is a re-checked click at its spot, not a pattern.
        if (n.Src == ElementSource.Ocr) sb.Append(" ocr");
        if (bounds) sb.Append(' ').Append(n.Bounds);
        return sb.ToString();
    }

    /// <summary>Controls a user would operate; inside list entries only these are worth listing.</summary>
    static readonly HashSet<string> StrongInteractive =
        ["button", "check", "radio", "edit", "combo", "link", "menuitem", "split", "slider", "spinner", "tabitem"];

    /// <summary>A control a user would operate (a menu item, a button, a field), or one that toggles.</summary>
    public static bool IsInteractive(ElementNode n) => StrongInteractive.Contains(n.Role) || n.Has(ElementFlags.CanToggle);

    /// <summary>
    /// The surroundings of element <paramref name="id"/> (P1.T7: an action's effects on a window without a baseline):
    /// its container, climbing up to 4 levels until one holds at least 5 controls; the whole tree when the element
    /// is not in it (or id is 0).
    /// </summary>
    public static ElementNode Around(ElementNode root, int id)
    {
        if (id == 0 || root.Descendants().FirstOrDefault(n => n.Id == id) is not { } scope) return root;
        for (int up = 0; up < 4 && scope.Parent is { } p; up++)
        {
            scope = p;
            if (p.Descendants().Count(IsInteractive) >= 5) break;
        }
        return scope;
    }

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

    /// <summary>One output line: an element, or a template legend (Node null).</summary>
    sealed class Line(int depth, ElementNode? node, string? text = null)
    {
        public readonly int Depth = depth;
        public readonly ElementNode? Node = node;
        public readonly string? Text = text;
        /// <summary>Refs of the shared controls this record holds, in legend order (0: the record lacks that one).</summary>
        public List<int>? Refs;
        /// <summary>The legend line that says what <see cref="Refs"/> are.</summary>
        public Line? Legend;
        /// <summary>Skeleton: this many lines below it were folded away.</summary>
        public int Folded;
        /// <summary>Skeleton: only the first records were folded; the rest still follow the header.</summary>
        public bool Head;
        /// <summary>Cached <see cref="Format.Template"/> of Node.</summary>
        public string? Tpl;
    }

    /// <summary>
    /// Renders a subtree. Interactive mode drops offscreen subtrees, unnamed containers (children promoted)
    /// and noise; named containers are kept only as headers for included descendants.
    /// With <see cref="TreeOptions.Collapse"/>: controls repeated identically in the records of a list (a "React"
    /// button per message, "Close" per tab) print once as a legend, and each record's line carries their refs; and when
    /// the view still exceeds MaxItems lines or <see cref="TreeOptions.TokenBudget"/>, large containers without the focus
    /// fold to their header line (a skeleton), so every region of the window stays visible instead of the tail being cut.
    /// Total counts the view's lines before any skeleton folding.
    /// </summary>
    public static (string Text, int Emitted, int Total) Tree(ElementNode root, TreeOptions o)
    {
        var lines = new List<Line>();
        Collect(root, 0, lines, o, isRoot: true);
        int total = lines.Count;
        if (o.Collapse && !o.Full && o.Offset <= 0 && Skeleton(lines, o) is { } skeleton)
        {
            var folded = Page(skeleton, o);
            if (folded.Left == 0) return (folded.Text, folded.Emitted, total);
            // Cut by MaxChars: the footer's offset must index the unfolded view (paging never folds), so page that.
            foreach (var l in lines) l.Folded = 0;
        }
        var page = Page(lines, o);
        return (page.Text, page.Emitted, total);
    }

    static (string Text, int Emitted, int Left) Page(List<Line> lines, TreeOptions o)
    {
        var sb = new StringBuilder();
        int emitted = 0, start = Math.Max(0, o.Offset);
        HashSet<Line>? legends = null;
        for (int i = start; i < lines.Count && emitted < o.MaxItems && sb.Length < o.MaxChars; i++, emitted++)
        {
            var l = lines[i];
            if (l.Node is null) (legends ??= []).Add(l);
            // A page that starts inside a folded run repeats the legend its refs need (not counted as an item).
            else if (l.Legend is { } legend && (legends ??= []).Add(legend)) Render(sb, legend, o.Bounds);
            Render(sb, l, o.Bounds);
        }
        int rest = lines.Count - start - emitted;
        if (rest > 0) sb.Append("… +").Append(rest).Append(" more (offset=").Append(start + emitted).Append(")\n");
        return (sb.ToString(), emitted, rest);
    }

    static void Render(StringBuilder sb, Line l, bool bounds)
    {
        sb.Append(' ', l.Depth);
        if (l.Node is null) { sb.Append(l.Text).Append('\n'); return; }
        sb.Append(ElementLine(l.Node, bounds));
        if (l.Refs is { } refs)
        {
            sb.Append(" [");
            for (int r = 0; r < refs.Count; r++)
            {
                if (r > 0) sb.Append(' ');
                if (refs[r] == 0) sb.Append('-');
                else sb.Append('e').Append(refs[r]);
            }
            sb.Append(']');
        }
        if (l.Folded > 0) sb.Append(FoldNote(l.Folded, l.Node.Id, l.Head));
        sb.Append('\n');
    }

    static string FoldNote(int folded, int id, bool head) =>
        head ? $" +{folded} earlier folded (observe e{id})" : $" +{folded} folded (observe e{id})";

    static bool Collect(ElementNode n, int depth, List<Line> lines, TreeOptions o, bool isRoot = false, bool inItem = false)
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
        if (self) lines.Add(new(depth, n));

        bool childInItem = inItem || (self && n.Role is "item" or "row" or "treeitem" or "headeritem" or "cell");
        // A password field's subtree may hold its text (a provider's text child): never listed, nor diffed.
        bool any = (!n.Has(ElementFlags.Password) && CollectChildren(n, childDepth, lines, o, childInItem)) | self;

        if (header && lines.Count > at)
        {
            lines.Insert(at, new(depth, n));
            return true;
        }
        if (header && lines.Count == at)
        {
            // Named container without visible content: nothing to show.
            return false;
        }
        return any;
    }

    /// <summary>Records sharing a control before it folds into a legend: with fewer the legend costs more than it saves.</summary>
    const int MinRecords = 3;

    /// <summary>Skeleton: containers with fewer lines below them are not worth folding.</summary>
    const int MinFold = 6;

    /// <summary>
    /// Template collapse over one parent's children ("records": lines [starts[r], starts[r+1])). A control line folds
    /// only when its whole text (role, name, value, states) is identical in at least <see cref="MinRecords"/> records
    /// and in at least half of those shown, so the legend states that text exactly once and differing text is never dropped; every folded ref stays printed
    /// on its record's first remaining line.
    /// </summary>
    static void Fold(List<Line> lines, List<int> starts)
    {
        int records = starts.Count - 1, from = starts[0], to = starts[records];
        if (records < MinRecords || to - from < MinRecords) return;
        // A nested list promoted to this depth already has its legend here: a second one would leave a reader unable
        // to tell which legend a record's refs follow (the nearest legend above at the record's depth governs it).
        for (int i = from; i < to; i++)
            if (lines[i].Node is null && lines[i].Depth == lines[from].Depth) return;
        var sigs = new string?[to - from];
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        var dup = new HashSet<string>(StringComparer.Ordinal);
        for (int r = 0; r < records; r++)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = starts[r]; i < starts[r + 1]; i++)
            {
                if (!Foldable(lines, i, starts[r + 1])) continue;
                var sig = sigs[i - from] = $"{lines[i].Depth - lines[starts[r]].Depth}|{lines[i].Tpl ??= Template(lines[i].Node!)}";
                if (!seen.Add(sig)) dup.Add(sig); // twice in one record: which ref is which would be ambiguous
                else count[sig] = count.GetValueOrDefault(sig) + 1;
            }
        }
        // Shared means most records hold it: a name that merely recurs (one author's button in a few messages) stays put.
        int present = 0;
        for (int r = 0; r < records; r++) if (starts[r + 1] > starts[r]) present++;
        var shared = new Dictionary<string, int>(StringComparer.Ordinal); // signature -> legend slot
        foreach (var sig in sigs)
            if (sig is not null && !dup.Contains(sig) && count[sig] >= MinRecords && count[sig] * 2 >= present)
                shared.TryAdd(sig, shared.Count);
        if (shared.Count == 0) return;

        var output = new List<Line>(to - from);
        Line? legend = null;
        for (int r = 0; r < records; r++)
        {
            int s = starts[r], e = starts[r + 1];
            Line? anchor = null;
            for (int i = s; i < e && anchor is null; i++)
                if (sigs[i - from] is not { } sig || !shared.ContainsKey(sig)) anchor = lines[i];
            // Only a plain element line can carry the refs; otherwise the record keeps its controls as they are.
            if (anchor is null || anchor.Node is null || anchor.Refs is not null || !HasShared(s, e, sigs, from, shared))
            {
                for (int i = s; i < e; i++) output.Add(lines[i]);
                continue;
            }
            if (legend is null)
            {
                legend = new(lines[s].Depth, null, "per item [refs]: " + string.Join(", ", shared.OrderBy(x => x.Value).Select(x => x.Key[(x.Key.IndexOf('|') + 1)..])));
                output.Add(legend);
            }
            anchor.Legend = legend;
            anchor.Refs = [.. Enumerable.Repeat(0, shared.Count)];
            for (int i = s; i < e; i++)
            {
                if (sigs[i - from] is { } sig && shared.TryGetValue(sig, out var k)) anchor.Refs[k] = lines[i].Node!.Id;
                else output.Add(lines[i]);
            }
        }
        lines.RemoveRange(from, to - from);
        lines.InsertRange(from, output);
    }

    /// <summary>The record holds at least one shared control.</summary>
    static bool HasShared(int s, int e, string?[] sigs, int from, Dictionary<string, int> shared)
    {
        for (int i = s; i < e; i++)
            if (sigs[i - from] is { } sig && shared.ContainsKey(sig)) return true;
        return false;
    }

    /// <summary>An unfocused control line with nothing nested under it and no refs of its own.</summary>
    static bool Foldable(List<Line> lines, int i, int end)
    {
        var l = lines[i];
        // The focused control keeps its own line: the skeleton must never fold it away inside a record's refs.
        if (l.Node is not { } n || l.Refs is not null || n.Has(ElementFlags.Focused)) return false;
        if (!StrongInteractive.Contains(n.Role) && !n.Has(ElementFlags.CanToggle)) return false;
        return i + 1 >= end || lines[i + 1].Depth <= l.Depth;
    }

    /// <summary>An element line without its "eN " ref: what identical controls share.</summary>
    static string Template(ElementNode n)
    {
        var line = ElementLine(n);
        return line[(line.IndexOf(' ') + 1)..];
    }

    /// <summary>
    /// Over budget (more than MaxItems lines or TokenBudget tokens): fold whole containers that do not hold the focus to
    /// their header line until the view fits: the smallest single fold that is enough, else list-like ones first (most
    /// lines directly under them) with the container covering most of the window, the main content, last. The main content
    /// never folds whole, nor does a container around it: its first records fold until the view fits, so a chat keeps its
    /// newest messages. Each folded line
    /// says how many lines it hides and how to read them, so nothing disappears silently. Null when nothing needs
    /// folding, or when folding cannot bring the lines under MaxItems: plain paging applies then, and its offsets keep
    /// meaning the same lines. Over the token budget alone, the most it could fold is used.
    /// </summary>
    static List<Line>? Skeleton(List<Line> lines, TreeOptions o)
    {
        int n = lines.Count;
        if (n <= o.MaxItems && o.TokenBudget <= 0) return null;
        var cost = new int[n];
        var sb = new StringBuilder();
        long tokens = 0;
        for (int i = 0; i < n && o.TokenBudget > 0; i++)
        {
            sb.Clear();
            Render(sb, lines[i], o.Bounds);
            tokens += cost[i] = Tokens.Estimate(sb.ToString());
        }
        bool Over(int count) => count > o.MaxItems || (o.TokenBudget > 0 && tokens > o.TokenBudget);
        if (!Over(n)) return null;

        var end = new int[n]; // first line after i's subtree
        for (int i = n - 1; i >= 0; i--)
        {
            int j = i + 1;
            while (j < n && lines[j].Depth > lines[i].Depth) j = end[j];
            end[i] = j;
        }
        var candidates = new List<(int Index, int Direct)>();
        for (int i = 0; i < n; i++)
        {
            if (lines[i].Node is null || end[i] - i - 1 < MinFold) continue;
            bool focused = false;
            int direct = 0;
            for (int j = i; j < end[i] && !focused; j++)
            {
                focused = lines[j].Node?.Has(ElementFlags.Focused) == true;
                if (lines[j].Depth == lines[i].Depth + 1) direct++;
            }
            if (!focused) candidates.Add((i, direct));
        }
        candidates.Sort((a, b) => a.Direct != b.Direct ? b.Direct.CompareTo(a.Direct) : a.Index.CompareTo(b.Index));
        // The container covering most of the window is its main content (a chat's messages, a page's document; flat ones
        // have the most direct lines, but a side list can hold more lines): it folds last.
        long Area(int i)
        {
            var r = lines[i].Node!.Bounds;
            if (o.Viewport is { } v) r = r.Intersect(v);
            return r.IsEmpty ? 0 : (long)r.W * r.H;
        }
        int mainAt = -1;
        if (candidates.Count > 0 && candidates.MaxBy(c => Area(c.Index)) is var main && Area(main.Index) > 0)
        {
            // Inside a wrapper (a pane around the conversation and its sidebar, a page around its comments) the main
            // content is the list that holds more lines directly and still covers a good part of it.
            for (bool deeper = true; deeper;)
            {
                deeper = false;
                var outer = main;
                foreach (var c in candidates)
                    if (c.Index > outer.Index && c.Index < end[outer.Index] && c.Direct > outer.Direct
                        && Area(c.Index) * 4 >= Area(outer.Index) && (!deeper || Area(c.Index) > Area(main.Index)))
                        (main, deeper) = (c, true);
            }
            mainAt = main.Index;
            // Folding a container around the main content would hide it whole: those never fold.
            candidates.RemoveAll(c => c.Index <= mainAt && end[c.Index] > mainAt);
            candidates.Add(main);
        }

        var gone = new bool[n];
        var folded = new Dictionary<int, int>();
        var heads = new HashSet<int>(); // folded from the head only
        int count = n;

        long Note(int i) => Tokens.Estimate(FoldNote(folded[i], lines[i].Node!.Id, heads.Contains(i)));

        // What hiding lines [from, to) would save now: lines, and tokens with the notes of folds among them.
        (int Lines, long Tokens) Span(int from, int to)
        {
            int k = 0;
            long t = 0;
            for (int j = from; j < to; j++)
            {
                if (gone[j]) continue;
                k++;
                t += cost[j];
                if (folded.ContainsKey(j)) t += Note(j);
            }
            return (k, t);
        }

        // What folding i would save now, net of its own note.
        (int Lines, long Tokens) Saves(int i)
        {
            var (k, t) = Span(i + 1, end[i]);
            return (k, t - Tokens.Estimate(FoldNote(end[i] - i - 1, lines[i].Node!.Id, false)));
        }

        bool Fits((int Lines, long Tokens) s) =>
            !(count - s.Lines > o.MaxItems || (o.TokenBudget > 0 && tokens - s.Tokens > o.TokenBudget));

        void Hide(int from, int to)
        {
            for (int j = from; j < to; j++)
            {
                if (gone[j]) continue;
                gone[j] = true;
                count--;
                tokens -= cost[j];
                if (folded.ContainsKey(j)) { tokens -= Note(j); folded.Remove(j); heads.Remove(j); }
            }
        }

        // The main content folds from its head, record by record: a chat keeps its newest messages (at the bottom)
        // instead of vanishing behind one note. A record that is a list itself is trimmed the same way when hiding it
        // whole would be more than enough.
        void TrimHead(int at)
        {
            for (int j = at + 1; j < end[at] && Over(count); j = end[j])
            {
                if (lines[j].Node is null) continue; // a legend stays while records below it need it
                if (end[j] - j - 1 >= MinFold && !folded.ContainsKey(j) && Fits(Span(j, end[j])))
                {
                    TrimHead(j);
                    if (!Over(count)) break;
                }
                HideRecord(at, j, end[j]);
            }
            // A legend whose records all folded explains nothing any more.
            for (int j = at + 1; j < end[at]; j = end[j])
                if (lines[j].Node is null && !gone[j] && !Explains(j, end[at])) HideRecord(at, j, j + 1);
        }

        void HideRecord(int at, int from, int to)
        {
            if (folded.ContainsKey(at)) tokens -= Note(at);
            Hide(from, to);
            folded[at] = folded.GetValueOrDefault(at) + to - from;
            heads.Add(at);
            tokens += Note(at);
        }

        bool Explains(int legend, int to)
        {
            for (int k = legend + 1; k < to; k++)
                if (!gone[k] && lines[k].Legend == lines[legend]) return true;
            return false;
        }

        while (Over(count))
        {
            // The smallest fold that is enough on its own; failing that, the next in order, and look again.
            int pick = -1;
            long least = long.MaxValue;
            foreach (var (i, _) in candidates)
            {
                if (gone[i] || folded.ContainsKey(i) || i == mainAt) continue; // the main content only as a last resort
                var s = Saves(i);
                if (s.Tokens < least && Fits(s)) (pick, least) = (i, s.Tokens);
            }
            if (pick < 0)
                foreach (var (i, _) in candidates)
                    if (!gone[i] && !folded.ContainsKey(i)) { pick = i; break; }
            if (pick < 0) break;
            if (pick == mainAt) { TrimHead(pick); break; }
            Hide(pick + 1, end[pick]);
            folded[pick] = end[pick] - pick - 1;
            tokens += Note(pick);
        }
        if (count > o.MaxItems || folded.Count == 0) return null;
        var result = new List<Line>(count);
        for (int i = 0; i < n; i++)
        {
            if (gone[i]) continue;
            if (folded.TryGetValue(i, out var f)) (lines[i].Folded, lines[i].Head) = (f, heads.Contains(i));
            result.Add(lines[i]);
        }
        return result;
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

    static bool CollectChildren(ElementNode n, int depth, List<Line> lines, TreeOptions o, bool inItem)
    {
        bool any = false;
        // Bounds asked for: every control keeps its own rectangle, so nothing folds into a legend.
        var starts = o.Collapse && !o.Full && !o.Bounds && n.Children.Count >= MinRecords ? new List<int>(n.Children.Count + 1) : null;
        foreach (var c in n.Children)
        {
            starts?.Add(lines.Count);
            any |= Collect(c, depth, lines, o, inItem: inItem);
        }
        if (starts is not null)
        {
            starts.Add(lines.Count);
            Fold(lines, starts);
        }
        return any;
    }
}
