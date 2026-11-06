namespace Uca.Core;

/// <summary>
/// TARGET_NOT_FOUND with the closest names instead of nothing (P1.T8): a typo, a shortened or reworded label ("Send" for
/// "Send message", "Отправть") would otherwise cost an observe and a retry. Similarity is the best of the whole name and
/// every run of as many words as the wanted text has.
/// </summary>
public static class NearMatch
{
    public const int Top = 5;
    public const double Min = 0.5;
    /// <summary>Short words are alike by chance ("Save"/"Leave", "Send"/"End"): they need a closer match.</summary>
    public const double MinShort = 0.8;

    public static double Score(string wanted, string name)
    {
        double best = Rebind.Similarity(wanted, name);
        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int k = Math.Max(1, wanted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
        for (int i = 0; i + k <= words.Length && best < 1; i++)
            best = Math.Max(best, Rebind.Similarity(wanted, string.Join(' ', words, i, k)));
        return best;
    }

    /// <summary>The named nodes closest to <paramref name="wanted"/>, best first (at most <see cref="Top"/>, score >= <see cref="Min"/>).</summary>
    public static List<ElementNode> Rank(string wanted, IEnumerable<ElementNode> nodes) =>
        [.. nodes.Where(n => n.Name.Length > 0)
            .Select(n => (Node: n, Score: Score(wanted, n.Name)))
            .Where(x => x.Score >= (wanted.Length <= 5 ? MinShort : Min))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => Rebind.Similarity(wanted, x.Node.Name)) // "Send" before "Send 3"
            .Take(Top)
            .Select(x => x.Node)];

    /// <summary>The text a selector looks for by name (a regex's first alternative, its syntax stripped), or null.</summary>
    public static string? Wanted(Selector s)
    {
        var text = s.Name ?? s.NameContains ?? s.NamePrefix;
        if (text is null && s.NameRegex is { } rx)
            text = System.Text.RegularExpressions.Regex.Replace(rx.ToString().Split('|')[0], @"\(\?i\)|[\^\$\(\)\[\]\\\.\*\+\?\{\}]", " ");
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
