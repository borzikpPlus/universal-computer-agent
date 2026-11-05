namespace Uca.Core;

/// <summary>
/// Token estimate with a chars-per-token ratio per script. A flat chars/3.5 undercounts Cyrillic text and the
/// multi-byte symbols (arrows, fences ⟦⟧), which tokenizers split into several pieces.
/// </summary>
public static class Tokens
{
    // Chars per token. Provisional, chosen to overcount rather than undercount: to be calibrated once against
    // measured counts of the synthetic per-script samples in the tests (TokenTests.Samples).
    public const double Latin = 4.5;    // ASCII letters, digits, whitespace; Latin-1/Extended letters
    public const double Cyrillic = 2.5; // U+0400..U+04FF
    public const double Symbol = 1.5;   // ASCII punctuation: JSON braces, quotes, colons
    public const double Other = 0.6;    // any other non-ASCII char (→ ≥ Δ — ⟦ ⟧, emoji halves): several byte tokens each

    public static int Estimate(ReadOnlySpan<char> s)
    {
        int lat = 0, cyr = 0, sym = 0, oth = 0;
        foreach (var c in s)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '\t' or '\n' or '\r') lat++;
            else if (char.IsAscii(c)) sym++;
            else if (c is >= 'Ѐ' and <= 'ӿ') cyr++;
            else if (c < 'ɐ' && char.IsLetter(c)) lat++;
            else oth++;
        }
        return (int)Math.Ceiling(lat / Latin + cyr / Cyrillic + sym / Symbol + oth / Other);
    }
}
