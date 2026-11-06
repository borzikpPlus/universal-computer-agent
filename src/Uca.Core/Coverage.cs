namespace Uca.Core;

/// <summary>
/// Where UI Automation is blind inside a window, so OCR may fill in, and where OCR must never look. Sparse regions
/// are text-free leaves big enough to hold text (canvas, RDP/VM surface, game, owner-drawn panel) or the whole window
/// when its tree has nothing below the root. Masks are password fields and windows that exclude themselves from
/// capture: they are subtracted from the regions, their pixels are blanked before OCR (<see cref="Blank"/>) and
/// <see cref="Fusion"/> drops any line touching them, so a recognizer bug still cannot read them.
/// </summary>
public static class Coverage
{
    /// <summary>Smallest box worth OCR: one short line of small text.</summary>
    public const int MinW = 24, MinH = 12;
    /// <summary>Leaves at least this big are blind even when named: a canvas's accessible name does not describe its content.</summary>
    public const int LargeArea = 200 * 100;
    /// <summary>An image covering at least 1/SurfaceShare of the window is a surface (canvas, game), not a picture.</summary>
    public const int SurfaceShare = 5;
    /// <summary>A small unnamed box is worth OCR only at this size, and only twice as wide as tall (a line of text, not an icon).</summary>
    public const int MinTextW = 48, MinTextArea = 2000;
    /// <summary>More regions are merged pairwise (cheapest union first), so OCR runs over a few boxes, not hundreds.</summary>
    public const int MaxRegions = 16;
    /// <summary>Candidates kept before merging (largest first): bounds the quadratic merge on huge anonymous trees.</summary>
    public const int MaxCandidates = 64;
    /// <summary>Password boxes grow by this much: OCR line boxes straddle field edges.</summary>
    public const int MaskMargin = 4;

    /// <param name="Skip">Why nothing is OCRed (null when Regions are usable).</param>
    public sealed record Plan(IReadOnlyList<Rect> Regions, IReadOnlyList<Rect> Masks, string? Skip = null)
    {
        public long Area => Regions.Sum(r => (long)r.W * r.H);
    }

    static readonly Plan None = new([], []);

    /// <param name="window">The window's bounds; regions are clipped to it.</param>
    /// <param name="blocked">Bounds of windows over this one that exclude themselves from capture (display affinity).</param>
    /// <param name="selfBlocked">The window itself has display affinity: no pixels, so no OCR at all.</param>
    public static Plan Find(ElementNode root, Rect window, IReadOnlyList<Rect>? blocked = null, bool selfBlocked = false, bool minimized = false)
    {
        if (selfBlocked) return None with { Skip = "capture blocked" };
        if (minimized || window.IsEmpty) return None with { Skip = "no surface" };

        var masks = new List<Rect>();
        foreach (var n in Self(root))
        {
            if (!n.Has(ElementFlags.Password)) continue;
            // A password field the tree cannot place could be anywhere: OCR of this window would risk reading it.
            if (n.Bounds.IsEmpty) return None with { Skip = "password field without bounds" };
            masks.Add(Inflate(n.Bounds, MaskMargin));
        }
        foreach (var b in blocked ?? []) if (!b.IsEmpty) masks.Add(b);

        var cands = new List<Rect>();
        if (!HasMeaningfulChildren(root)) cands.Add(window);
        else foreach (var n in root.Descendants()) if (IsBlindLeaf(n, window)) cands.Add(n.Bounds);

        var regions = cands.Select(r => r.Intersect(window)).Where(Big).ToList();
        regions = Normalize(regions);
        foreach (var m in masks) regions = regions.SelectMany(r => Subtract(r, m)).Where(Big).ToList();
        return new Plan(regions, masks);
    }

    static IEnumerable<ElementNode> Self(ElementNode root) => root.Descendants().Prepend(root);

    static bool Big(Rect r) => r.W >= MinW && r.H >= MinH;

    /// <summary>
    /// OCR children do not count: a canvas stays blind after its lines were fused in. Children without bounds do:
    /// a tree still being built (Electron's zero rects) knows the content, only not yet where it is.
    /// </summary>
    internal static bool HasMeaningfulChildren(ElementNode n) =>
        n.Children.Any(c => c.Src != ElementSource.Ocr && !Roles.Skipped.Contains(c.Role));

    /// <summary>
    /// A leaf whose pixels hold content the tree does not: a large surface (its name does not describe its content),
    /// or a small unnamed box shaped like a line of text (an owner-drawn label or button). Not blind: text hosts and
    /// value controls (UI Automation reads them through their patterns; an empty one is empty and its placeholder is
    /// no content), pictures in the content, and small square boxes (icon buttons, avatars).
    /// </summary>
    /// <param name="window">The window's bounds: an image covering <see cref="SurfaceShare"/> of it is a surface.
    /// Unknown (empty): images are never blind.</param>
    internal static bool IsBlindLeaf(ElementNode n, Rect window = default)
    {
        if (HasMeaningfulChildren(n) || n.Has(ElementFlags.Offscreen) || n.Has(ElementFlags.Password)) return false;
        if (!Big(n.Bounds) || Roles.Skipped.Contains(n.Role)) return false;
        if (!string.IsNullOrEmpty(n.Value)) return false;
        if (n.Role is "text" or "edit" || n.Has(ElementFlags.CanValue) || n.Has(ElementFlags.CanToggle)) return false;
        // Browsers expose a <canvas> as an image (Figma, Excalidraw, games), as do page-as-image viewers: a surface that
        // covers much of the window is blind, a picture in a message is not.
        if (n.Role == "image")
            return !window.IsEmpty && AreaOf(n.Bounds.Intersect(window)) * SurfaceShare >= AreaOf(window);
        // A focusable or read-only document is a text host (console, empty editor): TextPattern serves its content.
        // Not a Chromium render host's document without children: its accessibility tree is not built (yet).
        if (n.Role == "doc" && (n.Has(ElementFlags.Focusable) || n.Has(ElementFlags.ReadOnly)) && !ChromiumHost(n)) return false;
        long area = (long)n.Bounds.W * n.Bounds.H;
        if (area >= LargeArea) return true;
        return n.Name.Length == 0 && n.Bounds.W >= MinTextW && n.Bounds.W >= 2 * n.Bounds.H && area >= MinTextArea;
    }

    static bool ChromiumHost(ElementNode n) => IsRenderHost(n.ClassName) || IsRenderHost(n.Parent?.ClassName);

    static bool IsRenderHost(string? cls) => cls?.StartsWith("Chrome_RenderWidgetHost", StringComparison.Ordinal) == true;

    static Rect Inflate(Rect r, int d) => new(r.X - d, r.Y - d, r.W + 2 * d, r.H + 2 * d);

    static Rect Union(Rect a, Rect b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    }

    static long AreaOf(Rect r) => (long)r.W * r.H;

    /// <summary>Drops boxes inside others, keeps the largest candidates, then merges the cheapest pairs down to MaxRegions.</summary>
    static List<Rect> Normalize(List<Rect> rs)
    {
        rs = rs.Distinct().OrderByDescending(AreaOf).Take(MaxCandidates).ToList();
        rs = rs.Where((r, i) => !rs.Where((o, j) => j < i && o.Contains(r)).Any()).ToList();
        while (rs.Count > MaxRegions)
        {
            int bi = 0, bj = 1;
            long best = long.MaxValue;
            for (int i = 0; i < rs.Count; i++)
            for (int j = i + 1; j < rs.Count; j++)
            {
                long extra = AreaOf(Union(rs[i], rs[j])) - AreaOf(rs[i]) - AreaOf(rs[j]);
                if (extra < best) (best, bi, bj) = (extra, i, j);
            }
            var u = Union(rs[bi], rs[bj]);
            rs.RemoveAt(bj);
            rs[bi] = u;
            rs.RemoveAll(o => o != u && u.Contains(o));
        }
        return rs;
    }

    /// <summary>r minus m as up to four bands (above, below, left, right).</summary>
    internal static IEnumerable<Rect> Subtract(Rect r, Rect m)
    {
        var i = r.Intersect(m);
        if (i.IsEmpty) { yield return r; yield break; }
        if (i.Y > r.Y) yield return new(r.X, r.Y, r.W, i.Y - r.Y);
        if (i.Bottom < r.Bottom) yield return new(r.X, i.Bottom, r.W, r.Bottom - i.Bottom);
        if (i.X > r.X) yield return new(r.X, i.Y, i.X - r.X, i.H);
        if (i.Right < r.Right) yield return new(i.Right, i.Y, r.Right - i.Right, i.H);
    }

    /// <summary>
    /// Zeroes the masked pixels of a captured buffer before it reaches the recognizer. origin = screen position of
    /// pixel (0,0); masks are screen rects. bpp = bytes per pixel (4 for BGRA).
    /// </summary>
    public static void Blank(Span<byte> px, int width, int height, int stride, int bpp, (int X, int Y) origin, IEnumerable<Rect> masks)
    {
        var frame = new Rect(0, 0, width, height);
        foreach (var m in masks)
        {
            var r = new Rect(m.X - origin.X, m.Y - origin.Y, m.W, m.H).Intersect(frame);
            if (r.IsEmpty) continue;
            for (int y = r.Y; y < r.Bottom; y++) px.Slice(y * stride + r.X * bpp, r.W * bpp).Clear();
        }
    }
}
