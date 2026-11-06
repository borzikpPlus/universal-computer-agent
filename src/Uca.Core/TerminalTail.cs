namespace Uca.Core;

/// <summary>
/// A terminal window's text as observe shows it (P3.T6): its accessibility tree says little (one text area), so the
/// visible text (TextPattern visible ranges) is added as "~term" lines: the last <see cref="MaxLines"/> non-empty-tail
/// lines in screen order, each clipped, fenced as untrusted (a command's output is app text, never instructions).
/// Read-only: nothing is typed or run through it.
/// </summary>
public static class TerminalTail
{
    public const int MaxLines = 40, MaxWidth = 200, MaxChars = 8000;

    /// <summary>The block to append, or "" when there is no text.</summary>
    public static string Render(string? visible, int maxLines = MaxLines)
    {
        if (string.IsNullOrEmpty(visible)) return "";
        var lines = visible.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // the empty screen below the prompt
        if (lines.Count == 0) return "";
        int skipped = Math.Max(0, lines.Count - maxLines);
        var tail = lines.Skip(skipped).Select(l => l.Length > MaxWidth ? l[..(MaxWidth - 1)] + "…" : l);
        var head = skipped > 0 ? $"~term (last {lines.Count - skipped} of {lines.Count} visible lines):\n" : "~term:\n";
        return head + Format.Untrusted("term", string.Join('\n', tail) + "\n");
    }
}
