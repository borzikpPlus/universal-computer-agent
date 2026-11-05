using System.Text;

namespace Uca.Core;

/// <summary>Cheap re-reads: changes since the last look, a window's plain text, and the size clamp on every result.</summary>
public static partial class Format
{
    /// <summary>
    /// Claude Code spills a tool result over ~50k chars to a file the model then has to read back: every result
    /// stays under this. Trees stop earlier (<see cref="TreeChars"/>) to leave room for the header, notes and Δ lines.
    /// </summary>
    public const int TextLimit = 45_000, TreeChars = 40_000;

    /// <summary>
    /// observe changes:true: what changed in a window or tab since this session last saw it ("+" new, "~" changed,
    /// "-" gone). Re-reading a chat then costs a few tokens instead of its whole tree.
    /// </summary>
    public static string Changes(string id, IReadOnlyDictionary<int, string> before, IReadOnlyDictionary<int, string> after,
        int max = 150, string kind = "ui")
    {
        var d = Diff(before, after, max);
        return d.Length == 0 ? id + " unchanged\n" : $"{id} changed:\n{Untrusted(kind, d)}";
    }

    // Roles whose name is content a reader sees (message, label, cell), not a control's caption.
    static readonly HashSet<string> TextRoles =
        ["text", "link", "item", "row", "cell", "treeitem", "headeritem", "header", "status", "tooltip"];

    /// <summary>
    /// The text a window shows, as plain lines without refs or roles (observe w9 text:true): re-reading a chat or a
    /// document costs its words, not its element tree. Hidden subtrees and controls' captions are left out; a password
    /// field never appears, neither its value nor anything under it. A document/editor's text comes from
    /// <paramref name="docText"/> (its visible TextPattern ranges) for up to <paramref name="maxDocs"/> of them, else
    /// from its value (editors) or its children (documents).
    /// </summary>
    public static string VisibleText(ElementNode root, TreeOptions o, Func<ElementNode, string?>? docText = null, int maxDocs = 8)
    {
        var lines = new List<string>();
        int docs = 0;
        void Walk(ElementNode n, string context)
        {
            if (Roles.Skipped.Contains(n.Role) || Hidden(n, o) || n.Has(ElementFlags.Password)) return;
            if (n.Role is "doc" or "edit")
            {
                string? t = null;
                if (docText is not null && docs < maxDocs) { docs++; t = docText(n); }
                if (string.IsNullOrWhiteSpace(t) && n.Role == "edit") t = n.Value;
                if (!string.IsNullOrWhiteSpace(t))
                {
                    Emit(t);
                    return; // its children repeat the same text
                }
            }
            else if (TextRoles.Contains(n.Role))
            {
                // A list entry's name often concatenates its cells (Qt, WinUI): say it once.
                if (n.Name.Length > 0 && !context.Contains(n.Name, StringComparison.Ordinal)) { Emit(n.Name); context = n.Name; }
                if (n.Value is { Length: > 0 } v && v != n.Name && !context.Contains(v, StringComparison.Ordinal)) Emit(v);
            }
            foreach (var c in n.Children) Walk(c, context);
        }
        void Emit(string s)
        {
            foreach (var raw in s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var l = raw.Replace('\t', ' ');
                if (l.AsSpan().IndexOfAny(Invisible) >= 0) l = string.Concat(l.Where(c => !Invisible.Contains(c)));
                l = l.Trim();
                if (l.Length > 0 && (lines.Count == 0 || lines[^1] != l)) lines.Add(l);
            }
        }
        foreach (var c in root.Children) Walk(c, "");
        return lines.Count == 0 ? "" : string.Join('\n', lines) + "\n";
    }

    /// <summary>
    /// One page of a long text (observe text:true): at most <paramref name="max"/> chars from <paramref name="offset"/>,
    /// never past <see cref="TreeChars"/>, fenced, with the offset of the next page when more follows. A page never
    /// starts or ends inside a surrogate pair. The caller reads offset+max+1 chars, so "more" is exact.
    /// </summary>
    public static string TextPage(string text, int offset, int max)
    {
        int start = Math.Clamp(offset, 0, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start--;
        int end = Math.Min(text.Length, start + Math.Clamp(max, 1, TreeChars));
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end += end > start + 1 ? -1 : 1; // never an empty page
        var body = text[start..end];
        return Untrusted("text", body.Length == 0 ? "(no text)" : body) + (end < text.Length ? $"… more text (offset={end})\n" : "");
    }

    /// <summary>
    /// Last guard on every tool result: cut at <paramref name="limit"/> chars on a line break where one is near, never
    /// inside a surrogate pair, close an ⟦untrusted⟧ block the cut left open, and say how much was dropped.
    /// </summary>
    public static string Clamp(string s, int limit = TextLimit)
    {
        if (s.Length <= limit) return s;
        int end = limit - 120; // room for the closing marker and the footer
        int nl = s.LastIndexOf('\n', end - 1, Math.Min(end, 2000));
        if (nl > 0) end = nl + 1;
        else if (char.IsHighSurrogate(s[end - 1])) end--;
        var sb = new StringBuilder(s, 0, end, limit);
        if (sb[^1] != '\n') sb.Append('\n');
        // App text inside a block is fenced, so a literal "⟦untrusted" can only be one of UCA's own markers.
        var head = s.AsSpan(0, end);
        if (head.LastIndexOf("⟦untrusted") > head.LastIndexOf("⟦/untrusted⟧")) sb.Append("⟦/untrusted⟧\n");
        sb.Append("… +").Append(s.Length - end).Append(" chars clipped (narrow it: query, max, offset)\n");
        return sb.ToString();
    }
}
