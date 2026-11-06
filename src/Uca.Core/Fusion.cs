namespace Uca.Core;

/// <summary>One recognized line: screen box, recognizer confidence 0..1.</summary>
public readonly record struct OcrText(string Text, Rect Box, float Conf = 1f);

/// <summary>
/// Folds OCR lines into an element tree as Src=Ocr "text" nodes, so observe shows one model whatever the source.
/// Only lines inside the plan's sparse regions survive; any line touching a mask is dropped (the last guard for
/// password and capture-blocked areas); lines that repeat an accessible element (IoU above 0.1) or another line
/// are dropped; at most <see cref="Cap"/> lines and <see cref="TokenBudget"/> estimated tokens are added.
/// </summary>
public static class Fusion
{
    public const double DupIoU = 0.1;
    public const int Cap = 60;
    public const int TokenBudget = 800;
    public const int MaxChars = 200;
    /// <summary>Per added line: "eN text" plus the fence and newline around the name.</summary>
    const int LineOverhead = 6;

    public sealed record Result(IReadOnlyList<ElementNode> Added, int Masked, int Outside, int Duplicates, int OverBudget);

    public static double IoU(Rect a, Rect b)
    {
        var i = a.Intersect(b);
        if (i.IsEmpty) return 0;
        double inter = (double)i.W * i.H;
        return inter / ((double)a.W * a.H + (double)b.W * b.H - inter);
    }

    /// <summary>Attaches the surviving lines under the deepest element containing each line's centre (root if none).</summary>
    public static Result Fuse(ElementNode root, Coverage.Plan plan, IEnumerable<OcrText> lines)
    {
        int masked = 0, outside = 0, dups = 0, over = 0;
        var known = root.Descendants().Prepend(root)
            .Where(n => n.Src != ElementSource.Ocr && !n.Bounds.IsEmpty && (n.Name.Length > 0 || !string.IsNullOrEmpty(n.Value)))
            .ToList();
        var kept = new List<OcrText>();
        foreach (var l in lines.OrderByDescending(l => l.Conf))
        {
            var text = l.Text.Trim();
            if (text.Length == 0 || l.Box.IsEmpty) continue;
            if (plan.Masks.Any(m => !m.Intersect(l.Box).IsEmpty)) { masked++; continue; }
            if (!plan.Regions.Any(r => Mostly(l.Box, r))) { outside++; continue; }
            if (known.Any(n => SameSpot(text, l.Box, n, root.Bounds)) || kept.Any(k => IoU(k.Box, l.Box) > DupIoU)) { dups++; continue; }
            kept.Add(l with { Text = Format.Clip(text, MaxChars) });
        }

        var chosen = new List<OcrText>();
        int tokens = 0;
        foreach (var l in kept)
        {
            int cost = Tokens.Estimate(l.Text) + LineOverhead;
            if (chosen.Count >= Cap || tokens + cost > TokenBudget) { over++; continue; }
            tokens += cost;
            chosen.Add(l);
        }

        var added = new List<ElementNode>();
        foreach (var l in chosen.OrderBy(l => l.Box.Y).ThenBy(l => l.Box.X))
        {
            var parent = Deepest(root, l.Box.Center);
            var n = new ElementNode { Role = "text", Name = l.Text, Bounds = l.Box, Src = ElementSource.Ocr, Conf = l.Conf, Parent = parent };
            parent.Children.Add(n);
            added.Add(n);
        }
        return new Result(added, masked, outside, dups, over);
    }

    /// <summary>At least half the line lies in the region.</summary>
    static bool Mostly(Rect line, Rect region)
    {
        var i = line.Intersect(region);
        return !i.IsEmpty && 2L * i.W * i.H >= (long)line.W * line.H;
    }

    /// <summary>
    /// The line repeats this element's text: boxes overlapping by IoU above 0.1, or a label-like leaf around the line
    /// whose own text contains it. An element that merely contains a much smaller line (the window, a named canvas,
    /// a pane) is its context, not the same text, even though their IoU can creep above the threshold.
    /// </summary>
    static bool SameSpot(string text, Rect line, ElementNode el, Rect window)
    {
        bool context = el.Bounds.Contains(line) && (long)el.Bounds.W * el.Bounds.H > 4L * line.W * line.H;
        if (!context) return IoU(line, el.Bounds) > DupIoU;
        if (Coverage.HasMeaningfulChildren(el) || Coverage.IsBlindLeaf(el, window)) return false;
        return el.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
            || (el.Value?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    static ElementNode Deepest(ElementNode root, (int X, int Y) p)
    {
        var at = root;
        while (true)
        {
            var next = at.Children.LastOrDefault(c => c.Src != ElementSource.Ocr && c.Bounds.Contains(p.X, p.Y));
            if (next is null) return at;
            at = next;
        }
    }
}
