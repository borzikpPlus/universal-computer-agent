namespace Uca.Core;

/// <summary>
/// Did a paste land? The field's value is read back and compared with the end of the pasted text. Apps rewrite text
/// as it lands: Qt (Telegram) and Electron turn line breaks into paragraph separators, spaces into NBSP, add or drop
/// emoji variation selectors and swap emoji for their own; so the comparison keeps letters and digits only.
/// </summary>
public static class PasteCheck
{
    /// <summary>Letters and digits compared at the end of the text (fewer in the text: no read-back, a fixed wait).</summary>
    public const int TailChars = 16, MinChars = 4;

    /// <summary>The letters and digits of <paramref name="s"/>, case-folded, Unicode-normalized (NFC).</summary>
    public static string Core(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var n = s.Normalize(System.Text.NormalizationForm.FormC);
        var sb = new System.Text.StringBuilder(n.Length);
        foreach (var c in n)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>What to look for in the read-back, or null when the text has too few letters and digits to tell.</summary>
    public static string? Tail(string text)
    {
        var core = Core(text);
        return core.Length < MinChars ? null : core.Length > TailChars ? core[^TailChars..] : core;
    }

    public static bool Landed(string tail, string? readBack) => Count(tail, readBack) > 0;

    /// <summary>How often the tail occurs in the read-back (a paste landed when this grew).</summary>
    public static int Count(string tail, string? readBack)
    {
        var core = Core(readBack);
        int n = 0;
        for (int at = core.IndexOf(tail, StringComparison.Ordinal); at >= 0; at = core.IndexOf(tail, at + 1, StringComparison.Ordinal)) n++;
        return n;
    }
}
