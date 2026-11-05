namespace Uca.Core;

/// <summary>
/// Where a window capture's pixels may come from. A screen grab returns whatever is on top, so it is honest only
/// where the target (or a popup it owns) is verifiably the window shown; anything else would be another window's
/// pixels labelled as the target. Pure: the Windows side supplies the hit-test and z-order facts.
/// </summary>
public static class CaptureRoute
{
    public enum Kind
    {
        /// <summary>The region is verifiably the target's: BitBlt from the screen (live frame, GPU and elevated apps too).</summary>
        Screen,
        /// <summary>Not verifiably visible: only the window's own surface (PrintWindow); black means nothing to return.</summary>
        Surface,
        /// <summary>The app excludes the window from capture (display affinity): no pixels, no OCR.</summary>
        Blocked,
    }

    /// <summary>Cover = the window whose pixels a screen grab would have returned (0 = none known: off screen, gap).</summary>
    public readonly record struct Verdict(Kind Kind, nint Cover = 0);

    /// <summary>A visible, uncloaked, non-minimized top-level window above the target in z-order.</summary>
    public readonly record struct Layer(nint Hwnd, Rect Bounds);

    public const int GridSide = 8;

    /// <summary>Sample points spread over the region, cell centres so edges shared with neighbours are not probed.</summary>
    public static IEnumerable<(int X, int Y)> Grid(Rect r, int n = GridSide)
    {
        for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
            yield return (r.X + (int)((2L * i + 1) * r.W / (2 * n)), r.Y + (int)((2L * j + 1) * r.H / (2 * n)));
    }

    /// <param name="affinity">GetWindowDisplayAffinity of the target (0 = WDA_NONE).</param>
    /// <param name="region">Screen area to capture (window or element bounds).</param>
    /// <param name="screen">Virtual screen: a region partly outside it cannot be grabbed whole.</param>
    /// <param name="above">Windows above the target (GW_HWNDPREV walk); catches disabled and click-through ones
    /// that WindowFromPoint looks through although they still paint over the target.</param>
    /// <param name="rootAt">GA_ROOT of WindowFromPoint at a screen point (0 = nothing there).</param>
    /// <param name="own">True for the target itself and the popups it owns (menus, tooltips, dialogs).</param>
    public static Verdict Decide(uint affinity, Rect region, Rect screen, IReadOnlyList<Layer> above,
        Func<int, int, nint> rootAt, Func<nint, bool> own)
    {
        if (affinity != 0) return new(Kind.Blocked);
        if (region.IsEmpty || !screen.Contains(region)) return new(Kind.Surface);
        foreach (var (x, y) in Grid(region))
        {
            var root = rootAt(x, y);
            if (!own(root)) return new(Kind.Surface, root);
        }
        foreach (var l in above)
            if (!own(l.Hwnd) && !l.Bounds.Intersect(region).IsEmpty) return new(Kind.Surface, l.Hwnd);
        return new(Kind.Screen);
    }
}
