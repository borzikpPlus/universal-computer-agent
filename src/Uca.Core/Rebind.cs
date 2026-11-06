namespace Uca.Core;

/// <summary>
/// OCR elements have no RuntimeId: their ids carry over between reads by text similarity and place, and a ref is
/// re-read before acting on it. Below <see cref="Same"/> similarity the text there is something else (STALE_REF):
/// acting on pixels that changed would click whatever replaced them.
/// </summary>
public static class Rebind
{
    public const double Same = 0.8;
    /// <summary>Texts are compared up to this length: OCR lines are short, and Levenshtein is quadratic.</summary>
    const int MaxCompare = 200;

    /// <summary>1 - edit distance / longer length, over trimmed, whitespace-collapsed, case-folded text.</summary>
    public static double Similarity(string a, string b)
    {
        var x = Norm(a);
        var y = Norm(b);
        if (x.Length == 0 && y.Length == 0) return 1;
        if (x.Length == 0 || y.Length == 0) return 0;
        var prev = new int[y.Length + 1];
        var cur = new int[y.Length + 1];
        for (int j = 0; j <= y.Length; j++) prev[j] = j;
        for (int i = 1; i <= x.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= y.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return 1 - (double)prev[y.Length] / Math.Max(x.Length, y.Length);
    }

    static string Norm(string s)
    {
        var t = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return t.Length > MaxCompare ? t[..MaxCompare] : t;
    }

    /// <summary>Near enough to be the same line after a small scroll or re-layout: overlapping, or within a line height.</summary>
    static bool Near(Rect a, Rect b)
    {
        if (!a.Intersect(b).IsEmpty) return true;
        var (ax, ay) = a.Center;
        var (bx, by) = b.Center;
        int tol = Math.Max(Math.Max(a.H, b.H), 24);
        return Math.Abs(ax - bx) <= tol * 4 && Math.Abs(ay - by) <= tol;
    }

    public readonly record struct Known(int Id, string Text, Rect Box);

    /// <summary>
    /// For each current line, the id of the previous line it continues (0 = new). One-to-one, best pairs first:
    /// similarity, then overlap, so two equal "OK" lines keep their own ids.
    /// </summary>
    public static int[] Match(IReadOnlyList<Known> previous, IReadOnlyList<OcrText> current)
    {
        var pairs = new List<(double Score, int Prev, int Cur)>();
        for (int c = 0; c < current.Count; c++)
        for (int p = 0; p < previous.Count; p++)
        {
            if (!Near(previous[p].Box, current[c].Box)) continue;
            double sim = Similarity(previous[p].Text, current[c].Text);
            if (sim >= Same) pairs.Add((sim + Fusion.IoU(previous[p].Box, current[c].Box), p, c));
        }
        var ids = new int[current.Count];
        var usedPrev = new bool[previous.Count];
        var usedCur = new bool[current.Count];
        foreach (var (_, p, c) in pairs.OrderByDescending(x => x.Score))
        {
            if (usedPrev[p] || usedCur[c]) continue;
            usedPrev[p] = usedCur[c] = true;
            ids[c] = previous[p].Id;
        }
        return ids;
    }

    /// <param name="Line">The fresh line judged to be the ref's (null when none is near).</param>
    public readonly record struct Check(bool Ok, double Similarity, OcrText? Line);

    /// <summary>
    /// Before acting on an OCR ref: a fresh read of its box must still show its text. The best near line wins;
    /// Ok only at <see cref="Same"/> or above, so a changed or vanished label refuses the action instead of guessing.
    /// </summary>
    public static Check Recheck(string expected, Rect box, IEnumerable<OcrText> fresh)
    {
        Check best = new(false, 0, null);
        foreach (var l in fresh)
        {
            if (!Near(box, l.Box)) continue;
            double sim = Similarity(expected, l.Text);
            if (best.Line is null || sim > best.Similarity) best = new(sim >= Same, sim, l);
        }
        return best;
    }
}
