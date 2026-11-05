using Uca.Core;
using static Uca.Core.CaptureRoute;

namespace Uca.Core.Tests;

// The policy Verdict in Uca.Core would win over the static import.
using Verdict = Uca.Core.CaptureRoute.Verdict;

/// <summary>Decision table over synthetic z-orders: a window capture never returns another window's pixels.</summary>
public class CaptureRouteTests
{
    static readonly Rect Screen = new(0, 0, 1920, 1080);
    const nint Target = 100;

    /// <summary>A synthetic top-level window. Disabled and click-through ones paint but WindowFromPoint looks through them.</summary>
    sealed record W(nint H, Rect B, nint Owner = 0, bool Disabled = false, bool ClickThrough = false, bool Hidden = false);

    /// <summary>
    /// Runs Decide the way CaptureService.Route does on a desktop given top-first: the walk lists visible windows above
    /// the target, the hit test returns the topmost hittable window, ownership follows the owner chain.
    /// </summary>
    static Verdict Run(W[] topFirst, Rect? region = null, uint affinity = 0)
    {
        var byH = topFirst.ToDictionary(w => w.H);
        int ti = Array.FindIndex(topFirst, w => w.H == Target);
        var above = topFirst.Take(ti).Where(w => !w.Hidden).Select(w => new Layer(w.H, w.B)).ToList();
        nint RootAt(int x, int y) =>
            topFirst.FirstOrDefault(w => !w.Hidden && !w.Disabled && !w.ClickThrough && w.B.Contains(x, y))?.H ?? 0;
        bool Own(nint h)
        {
            for (int i = 0; h != 0 && i < 16; h = byH.TryGetValue(h, out var w) ? w.Owner : 0, i++)
                if (h == Target) return true;
            return false;
        }
        return Decide(affinity, region ?? byH[Target].B, Screen, above, RootAt, Own);
    }

    static readonly W Win = new(Target, new(100, 100, 800, 600));
    static readonly W Desktop = new(1, Screen);

    [Fact]
    public void AloneOnTopIsScreenGrab() => Assert.Equal(new Verdict(Kind.Screen), Run([Win, Desktop]));

    [Fact]
    public void OverlappingWindowAboveNamesTheCover() =>
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([new(7, new(500, 400, 600, 500)), Win, Desktop]));

    [Fact]
    public void FullyCoveredNamesTheCover() =>
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([new(7, Screen), Win, Desktop]));

    [Fact]
    public void WindowAboveElsewhereDoesNotMatter() =>
        Assert.Equal(Kind.Screen, Run([new(7, new(1000, 0, 900, 1000)), Win, Desktop]).Kind);

    [Fact]
    public void WindowsBelowDoNotMatter() =>
        Assert.Equal(Kind.Screen, Run([Win, new(7, new(0, 0, 1920, 1080)), Desktop]).Kind);

    [Fact]
    public void OwnedPopupsAboveAreTheTargetsOwnPixels()
    {
        var menu = new W(8, new(150, 150, 200, 300), Owner: Target);
        var submenu = new W(9, new(340, 200, 200, 200), Owner: 8);
        Assert.Equal(Kind.Screen, Run([submenu, menu, Win, Desktop]).Kind);
    }

    [Fact]
    public void PopupOfAnotherAppIsACover() =>
        Assert.Equal(new Verdict(Kind.Surface, 8), Run([new(8, new(150, 150, 200, 300), Owner: 7), Win, new(7, Screen), Desktop]));

    [Fact]
    public void DisabledWindowAboveIsCaughtByTheWalk() =>
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([new(7, new(300, 300, 200, 200), Disabled: true), Win, Desktop]));

    [Fact]
    public void ClickThroughOverlayIsCaughtByTheWalk() =>
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([new(7, Screen, ClickThrough: true), Win, Desktop]));

    [Fact]
    public void SmallCoverBetweenGridPointsIsCaughtByTheWalk()
    {
        // Grid cells of an 800x600 window are 100x75 with probes at their centres: a 20x20 tooltip at a corner misses them.
        var tip = new W(7, new(105, 105, 20, 20));
        Assert.All(Grid(Win.B), p => Assert.False(tip.B.Contains(p.X, p.Y)));
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([tip, Win, Desktop]));
    }

    [Fact]
    public void HitTestCatchesWhatTheWalkCannotSee()
    {
        // A window the walk does not list (e.g. z-order changed in between) still shows up under the grid.
        var v = Decide(0, Win.B, Screen, [], (_, _) => 7, h => h == Target);
        Assert.Equal(new Verdict(Kind.Surface, 7), v);
    }

    [Fact]
    public void HiddenWindowAboveDoesNotMatter() =>
        Assert.Equal(Kind.Screen, Run([new(7, Screen, Hidden: true), Win, Desktop]).Kind);

    [Fact]
    public void ElementRegionClearOfTheCoverIsScreenGrab()
    {
        var cover = new W(7, new(600, 100, 400, 600));
        Assert.Equal(Kind.Screen, Run([cover, Win, Desktop], region: new(120, 120, 300, 200)).Kind);
        Assert.Equal(new Verdict(Kind.Surface, 7), Run([cover, Win, Desktop]));
    }

    [Theory]
    [InlineData(1u)]    // WDA_MONITOR
    [InlineData(0x11u)] // WDA_EXCLUDEFROMCAPTURE
    public void DisplayAffinityBlocksEvenOnTop(uint affinity) =>
        Assert.Equal(new Verdict(Kind.Blocked), Run([Win, Desktop], affinity: affinity));

    [Fact]
    public void DisplayAffinityBlocksWhenCoveredToo() =>
        Assert.Equal(Kind.Blocked, Run([new(7, Screen), Win, Desktop], affinity: 1).Kind);

    [Fact]
    public void PartlyOffScreenIsNeverGrabbedFromScreen()
    {
        var off = Win with { B = new(1500, 100, 800, 600) };
        Assert.Equal(new Verdict(Kind.Surface), Run([off, Desktop]));
    }

    [Fact]
    public void NothingUnderAPointIsNotTheTarget()
    {
        // A gap between monitors inside the virtual screen: no window there, so no verified pixels.
        var v = Decide(0, Win.B, Screen, [], (x, _) => x < 400 ? Target : 0, h => h == Target);
        Assert.Equal(new Verdict(Kind.Surface), v);
    }

    [Fact]
    public void EmptyRegionIsNotGrabbed() => Assert.Equal(Kind.Surface, Run([Win, Desktop], region: default(Rect)).Kind);

    [Fact]
    public void GridStaysInsideTheRegion()
    {
        var r = new Rect(-50, 10, 7, 3);
        var pts = Grid(r).ToList();
        Assert.Equal(GridSide * GridSide, pts.Count);
        Assert.All(pts, p => Assert.True(r.Contains(p.X, p.Y)));
    }
}
