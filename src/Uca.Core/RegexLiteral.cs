using System.Text;

namespace Uca.Core;

/// <summary>
/// The longest literal a .NET regex requires in every match, so a UIA search can ask the provider for names
/// containing it (MatchSubstring) instead of shipping every element over. Conservative: when unsure it returns null
/// and the search stays unfiltered; the full regex is always re-checked on the client.
/// </summary>
public static class RegexLiteral
{
    /// <summary>Shorter literals filter too little to be worth a provider condition.</summary>
    public const int MinLength = 2;

    public static string? Required(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return null;
        var p = pattern;
        string best = "";
        var run = new StringBuilder();
        void Commit() { if (run.Length > best.Length) best = run.ToString(); run.Clear(); }
        void DropLast() { if (run.Length > 0) run.Length--; } // the atom before ? * {0,} is optional

        int i = 0;
        while (i < p.Length)
        {
            char c = p[i];
            switch (c)
            {
                case '|': return null; // top-level alternation: no literal is common to every branch (not worth proving)
                case ')': return null; // unbalanced
                case '(':
                    // Inline options ((?x) makes spaces insignificant, (?-i) case-sensitive) and comments change how
                    // the rest reads: give up rather than misparse.
                    if (i + 2 < p.Length && p[i + 1] == '?' && (p[i + 2] == '#' || "imnsx-".Contains(p[i + 2]))) return null;
                    Commit();
                    i = SkipGroup(p, i); // what a group holds may be optional or alternated: not harvested
                    if (i < 0) return null;
                    continue;
                case '[':
                    Commit();
                    i = SkipClass(p, i);
                    if (i < 0) return null;
                    continue;
                case '.' or '^' or '$':
                    Commit(); i++; continue;
                case '*' or '?':
                    DropLast(); Commit(); i++; continue; // also a lazy suffix (+?): the run is empty then
                case '+':
                    Commit(); i++; continue; // the atom stays required, but what follows need not be adjacent
                case '{':
                    if (Quantifier(p, i, out int min, out int end))
                    {
                        if (min == 0) DropLast();
                        Commit(); i = end; continue;
                    }
                    run.Append(c); i++; continue; // a '{' that is no quantifier is a literal in .NET
                case '\\':
                    if (i + 1 >= p.Length) return null;
                    char e = p[i + 1];
                    if (!char.IsAsciiLetterOrDigit(e)) { run.Append(e); i += 2; continue; } // \. \( \\ \  ...
                    Commit(); // \d \w \b \x41 \1 ... : a class, an anchor or a code we do not decode
                    i = SkipEscape(p, i);
                    continue;
                default:
                    run.Append(c); i++; continue;
            }
        }
        Commit();
        return best.Length >= MinLength ? best : null;
    }

    /// <summary>Index after the group opened at <paramref name="i"/>, or -1 if it never closes.</summary>
    static int SkipGroup(string p, int i)
    {
        int depth = 0;
        for (int j = i; j < p.Length;)
        {
            char c = p[j];
            if (c == '\\') { j += 2; continue; }
            if (c == '[') { j = SkipClass(p, j); if (j < 0) return -1; continue; }
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return j + 1;
            j++;
        }
        return -1;
    }

    /// <summary>Index after the class opened at <paramref name="i"/> (with .NET subtraction [a-z-[aeiou]]), or -1.</summary>
    static int SkipClass(string p, int i)
    {
        int j = i + 1;
        if (j < p.Length && p[j] == '^') j++;
        if (j < p.Length && p[j] == ']') j++; // a leading ']' is literal
        while (j < p.Length)
        {
            char c = p[j];
            if (c == ']') return j + 1;
            if (c == '\\') { j += 2; continue; }
            if (c == '[' && p[j - 1] == '-') { j = SkipClass(p, j); if (j < 0) return -1; continue; }
            j++;
        }
        return -1;
    }

    /// <summary>{n}, {n,} or {n,m} at <paramref name="i"/>; anything else is a literal brace.</summary>
    static bool Quantifier(string p, int i, out int min, out int end)
    {
        min = 0; end = i;
        int j = i + 1, start = j;
        while (j < p.Length && char.IsAsciiDigit(p[j])) j++;
        if (j == start || !int.TryParse(p.AsSpan(start, j - start), out min)) return false;
        if (j < p.Length && p[j] == ',') { j++; while (j < p.Length && char.IsAsciiDigit(p[j])) j++; }
        if (j >= p.Length || p[j] != '}') return false;
        end = j + 1;
        return true;
    }

    static int SkipEscape(string p, int i)
    {
        char e = p[i + 1];
        int j = i + 2;
        int Hex(int max) { int k = j; while (k < p.Length && k - j < max && char.IsAsciiHexDigit(p[k])) k++; return k; }
        int To(char close) { int k = p.IndexOf(close, j + 1); return k < 0 ? p.Length : k + 1; }
        return e switch
        {
            'x' => Hex(2),
            'u' => Hex(4),
            'c' => Math.Min(j + 1, p.Length),
            'p' or 'P' when j < p.Length && p[j] == '{' => To('}'),
            'k' when j < p.Length && p[j] == '<' => To('>'),
            'k' when j < p.Length && p[j] == '\'' => To('\''),
            >= '0' and <= '9' => SkipDigits(p, j),
            _ => j,
        };
    }

    static int SkipDigits(string p, int j) { while (j < p.Length && char.IsAsciiDigit(p[j])) j++; return j; }
}
