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

    /// <summary>
    /// The merged lines (text and box in image pixels), in the order of the read they come from. Only the base read
    /// (ru when there is one) is split into columns; a Latin part takes the English words that lie within it, so an
    /// engine that split a row differently (its own line height) never duplicates or loses a word.
    /// </summary>
    public static List<(string Text, Rect Box)> Merge(IReadOnlyList<OcrRead> ruLines, IReadOnlyList<OcrRead> enLines)
    {
        var basis = SplitColumns(ruLines.Count > 0 ? ruLines : enLines);
        if (ruLines.Count == 0) return [.. basis.Select(l => (l.Text, l.Box))];
        var enWords = enLines.SelectMany(l => l.Words.Count > 0 ? l.Words : [(l.Text, l.Box)]).ToList();
        var result = new List<(string, Rect)>(basis.Count);
        foreach (var part in basis)
        {
            var chosen = part.Text;
            if (!LooksRussian(part.Text))
            {
                var words = enWords.Where(w => Within(w.Box, part.Box)).OrderBy(w => w.Box.X).Select(w => w.Text).ToList();
                if (words.Count > 0) chosen = string.Join(' ', words);
            }
            result.Add((chosen, part.Box));
        }
        return result;
    }

    /// <summary>Most of the word's box (over half) lies in the part's.</summary>
    static bool Within(Rect word, Rect part)
    {
        var inter = word.Intersect(part);
        return !inter.IsEmpty && (double)inter.W * inter.H > 0.5 * Math.Max(1, word.W * word.H);
    }
}
