namespace Uca.Core;

/// <summary>
/// One window's OCR inside observe: what was read, where, and under which ids. Pure; the Windows side supplies the
/// window's own pixels (honest capture route, never a peek) and a recognizer for a crop of them. Masked pixels are
/// zeroed before anything else sees the frame (hashes, recognizer). Only the tile rows whose pixels changed are read
/// again, within <see cref="BudgetMs"/>; what the budget leaves unread is read on the next observe. The text lives
/// only in this object (memory): it is never journaled.
/// </summary>
public sealed class OcrView
{
    public const int BudgetMs = 300;
    /// <summary>Ids kept for re-checks after they dropped out of view (a later read may still be acted on).</summary>
    const int MaxKnown = 2000;
    /// <summary>Keys are unique across all windows and views: a fresh view must never hand an old eN to new text.</summary>
    static long s_nextKey;

    public readonly Lock Lock = new();
    int _w, _h;
    uint[]? _grid;
    List<Rect> _regions = [];
    List<OcrText> _lines = [];      // frame pixels (window origin = 0,0)
    List<Rect> _masks = [];         // frame pixels, from the last read: re-checks blank them too
    List<Rebind.Known> _shown = []; // frame pixels
    readonly Dictionary<int, string> _keys = [];
    readonly Dictionary<int, (string Text, Rect Box)> _known = [];

    /// <param name="Read">Crops recognized now; Unread = crops the time budget left for the next observe.</param>
    public sealed record Outcome(IReadOnlyList<ElementNode> Added, int Read, int Unread, Fusion.Result Fused);

    static Rect Move(Rect r, int dx, int dy) => new(r.X + dx, r.Y + dy, r.W, r.H);

    /// <summary>
    /// Reads the plan's regions from a window frame and fuses the lines into root, registering each added node under
    /// a key that survives re-reads (Rebind.Match), so its eN stays the same while its text does.
    /// </summary>
    /// <param name="px">The frame, BGRA, top-down; masked areas are zeroed in place before hashing or recognition.</param>
    /// <param name="window">Screen rect of pixel (0,0)..(width,height).</param>
    /// <param name="recognize">Lines inside a crop of px (frame pixels in, frame pixels out).</param>
    /// <param name="overBudget">True once later crops should wait for the next observe (the first crop is always read).</param>
    /// <param name="register">Stamps node.Id for the key (the window's element registry).</param>
    public Outcome Refresh(ElementNode root, Coverage.Plan plan, Rect window, byte[] px, int width, int height, int stride,
        Func<Rect, IReadOnlyList<OcrText>> recognize, Func<bool> overBudget, Action<string, ElementNode> register)
    {
        Coverage.Blank(px, width, height, stride, 4, (window.X, window.Y), plan.Masks);
        var grid = TileHash.Grid(px, width, height, stride, 4);
        var regions = plan.Regions.Select(r => Move(r, -window.X, -window.Y)).ToList();
        _masks = plan.Masks.Select(r => Move(r, -window.X, -window.Y)).ToList();

        bool full = _grid is null || _w != width || _h != height || !_regions.SequenceEqual(regions);
        if (full) _lines = [];
        var crops = full ? regions : Crops(TileHash.ChangedBands(_grid, grid, width, height), regions, _lines);

        var fresh = new List<OcrText>();
        var unread = new List<Rect>();
        int read = 0;
        foreach (var c in crops.OrderBy(c => c.Y).ThenBy(c => c.X))
        {
            if (read > 0 && (unread.Count > 0 || overBudget())) { unread.Add(c); continue; }
            fresh.AddRange(recognize(c).Where(l => !l.Box.IsEmpty));
            read++;
        }
        // A changed crop's old lines are void whether or not it was read again now.
        _lines = _lines.Where(l => !crops.Any(c => !c.Intersect(l.Box).IsEmpty)).Concat(fresh).ToList();
        // Tiles under unread crops are stored inverted: they differ next time, so their rows are read then.
        if (unread.Count > 0) Invalidate(grid, width, height, unread);
        (_grid, _w, _h, _regions) = (grid, width, height, regions);

        var fused = Fusion.Fuse(root, plan, _lines.Select(l => l with { Box = Move(l.Box, window.X, window.Y) }));
        var current = fused.Added.Select(n => new OcrText(n.Name, Move(n.Bounds, -window.X, -window.Y), n.Conf)).ToList();
        var ids = Rebind.Match(_shown, current);
        var shown = new List<Rebind.Known>();
        for (int i = 0; i < current.Count; i++)
        {
            var key = ids[i] != 0 && _keys.TryGetValue(ids[i], out var k) ? k : "ocr:" + Interlocked.Increment(ref s_nextKey);
            register(key, fused.Added[i]);
            int id = fused.Added[i].Id;
            _keys[id] = key;
            _known[id] = (current[i].Text, current[i].Box);
            shown.Add(new(id, current[i].Text, current[i].Box));
        }
        _shown = shown;
        if (_known.Count > MaxKnown)
            foreach (var old in _known.Keys.Where(id => !_shown.Any(k => k.Id == id)).ToList()) { _known.Remove(old); _keys.Remove(old); }
        return new Outcome(fused.Added, read, unread.Count, fused);
    }

    /// <summary>
    /// Changed tile rows across each region's full width (lines run horizontally: a crop that cut one would misread
    /// it), grown to cover the old lines they touch, so a line is either read whole again or kept whole.
    /// </summary>
    internal static List<Rect> Crops(IReadOnlyList<Rect> bands, IReadOnlyList<Rect> regions, IReadOnlyList<OcrText> lines)
    {
        var crops = new List<Rect>();
        foreach (var r in regions)
        {
            var mine = new List<Rect>();
            foreach (var b in bands)
            {
                var c = new Rect(r.X, b.Y, r.W, b.H).Intersect(r);
                if (c.IsEmpty) continue;
                foreach (var l in lines) if (!l.Box.Intersect(c).IsEmpty) c = Union(c, l.Box).Intersect(r);
                mine.Add(c);
            }
            // Overlapping crops of one region become one: no line is recognized twice.
            for (bool merged = true; merged; )
            {
                merged = false;
                for (int i = 0; i < mine.Count && !merged; i++)
                for (int j = i + 1; j < mine.Count && !merged; j++)
                    if (!mine[i].Intersect(mine[j]).IsEmpty) { mine[i] = Union(mine[i], mine[j]); mine.RemoveAt(j); merged = true; }
            }
            crops.AddRange(mine);
        }
        return crops;
    }

    static Rect Union(Rect a, Rect b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    }

    static void Invalidate(uint[] grid, int width, int height, IEnumerable<Rect> crops)
    {
        int cols = (width + TileHash.Tile - 1) / TileHash.Tile;
        foreach (var c in crops)
            for (int j = c.Y / TileHash.Tile; j <= (c.Bottom - 1) / TileHash.Tile; j++)
            for (int i = c.X / TileHash.Tile; i <= (c.Right - 1) / TileHash.Tile; i++)
                if (j * cols + i < grid.Length) grid[j * cols + i] = ~grid[j * cols + i];
    }

    /// <param name="Point">Screen point to act on: the fresh line's centre (null unless Ok).</param>
    public readonly record struct Verified(Rebind.Check Check, (int X, int Y)? Point, string? Text);

    /// <summary>Where a fresh read for id has to look (frame pixels), null when the id is unknown to this view.</summary>
    public Rect? RecheckArea(int id, int width, int height)
    {
        if (!_known.TryGetValue(id, out var k)) return null;
        int tol = Math.Max(k.Box.H, 24);
        return new Rect(k.Box.X - 4 * tol, k.Box.Y - tol, k.Box.W + 8 * tol, k.Box.H + 2 * tol).Intersect(new Rect(0, 0, width, height));
    }

    /// <summary>
    /// Before acting on an OCR ref: a fresh frame must still show its text near its place (Rebind.Recheck, 0.8).
    /// The last read's masks are blanked first and lines touching them never count, so a re-check cannot read a
    /// password field either.
    /// </summary>
    public Verified Recheck(int id, Rect window, byte[] px, int width, int height, int stride, Func<Rect, IReadOnlyList<OcrText>> recognize)
    {
        if (RecheckArea(id, width, height) is not { IsEmpty: false } area || !_known.TryGetValue(id, out var k))
            return new(new Rebind.Check(false, 0, null), null, null);
        Coverage.Blank(px, width, height, stride, 4, (0, 0), _masks);
        var lines = recognize(area).Where(l => !l.Box.IsEmpty && _masks.All(m => m.Intersect(l.Box).IsEmpty));
        var check = Rebind.Recheck(k.Text, k.Box, lines);
        if (!check.Ok || check.Line is not { } line) return new(check, null, null);
        var (cx, cy) = line.Box.Center;
        return new(check, (window.X + cx, window.Y + cy), line.Text);
    }
}
