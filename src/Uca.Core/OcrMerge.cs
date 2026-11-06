namespace Uca.Core;

/// <summary>One recognizer's line in image pixels: its text, its box and its words (each with its own box).</summary>
public sealed record OcrRead(string Text, Rect Box, IReadOnlyList<(string Text, Rect Box)> Words);

/// <summary>
/// The ru and en reads of one image made into one list of lines (P1.T10, moved out of CaptureService). Both engines
/// read everything; per line the Russian read wins only if it holds letters that exist in Cyrillic alone, otherwise it
/// is Latin text the ru engine turned into look-alikes ("Ореп" for "Open") and the overlapping English read is used.
/// Before that, a line is split where its words are far apart: two columns, or a label and a value at the other end
/// of a row, that the engine read as one line (a click on that "line" would land between them).
/// </summary>
public static class OcrMerge
{
    /// <summary>A gap between words wider than this many line heights splits the line.</summary>
    public const double ColumnGap = 2.5;

    const string DistinctiveCyrillic = "бгдёжзийлфцчшщъыьэюяБГДЁЖЗИЙЛПФЦЧШЩЪЫЬЭЮЯ";

    public static bool LooksRussian(string s)
    {
        int letters = 0, distinct = 0;
        foreach (var c in s)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (DistinctiveCyrillic.Contains(c)) distinct++;
        }
        return letters > 0 && distinct * 100 / letters >= 12;
    }

    public static List<OcrRead> SplitColumns(IReadOnlyList<OcrRead> lines)
    {
        var result = new List<OcrRead>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Words.Count < 2) { result.Add(line); continue; }
            var words = line.Words.OrderBy(w => w.Box.X).ToList();
            double limit = ColumnGap * Math.Max(1, line.Box.H);
            int start = 0;
            for (int i = 1; i <= words.Count; i++)
            {
                if (i < words.Count && words[i].Box.X - (words[i - 1].Box.X + words[i - 1].Box.W) <= limit) continue;
                if (start == 0 && i == words.Count) { result.Add(line); break; } // no gap: the line as the engine read it
                result.Add(Part(words.GetRange(start, i - start)));
                start = i;
            }
        }
        return result;
    }

    static OcrRead Part(List<(string Text, Rect Box)> words)
    {
        int l = words.Min(w => w.Box.X), t = words.Min(w => w.Box.Y);
        int r = words.Max(w => w.Box.X + w.Box.W), b = words.Max(w => w.Box.Y + w.Box.H);
        return new(string.Join(' ', words.Select(w => w.Text)), new Rect(l, t, r - l, b - t), words);
    }

    /// <summary>The merged lines (text and box in image pixels), in the order of the read they come from.</summary>
    public static List<(string Text, Rect Box)> Merge(IReadOnlyList<OcrRead> ruLines, IReadOnlyList<OcrRead> enLines)
    {
        var ru = SplitColumns(ruLines);
        var en = SplitColumns(enLines);
        var result = new List<(string, Rect)>();
        foreach (var line in ru.Count > 0 ? ru : en)
        {
            var chosen = line.Text;
            if (ru.Count > 0 && !LooksRussian(line.Text))
            {
                int best = -1;
                double bestOverlap = 0.3;
                for (int i = 0; i < en.Count; i++)
                {
                    var inter = line.Box.Intersect(en[i].Box);
                    double o = inter.IsEmpty ? 0 : (double)inter.W * inter.H / Math.Max(1, Math.Min(line.Box.W * line.Box.H, en[i].Box.W * en[i].Box.H));
                    if (o > bestOverlap) { bestOverlap = o; best = i; }
                }
                if (best >= 0) chosen = en[best].Text;
            }
            result.Add((chosen, line.Box));
        }
        return result;
    }
}
