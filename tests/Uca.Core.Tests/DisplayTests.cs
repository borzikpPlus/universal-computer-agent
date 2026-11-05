using Uca.Core;

namespace Uca.Core.Tests;

public class DisplayTests
{
    static readonly RawMonitor Laptop = new(new Rect(0, 0, 1920, 1200), new Rect(0, 0, 1920, 1152), 120, true);
    static readonly RawMonitor Right = new(new Rect(1920, 0, 2560, 1440), new Rect(1920, 0, 2560, 1400), 96, false);
    static readonly RawMonitor Left = new(new Rect(-1280, 0, 1280, 1024), new Rect(-1280, 0, 1280, 1024), 96, false);

    static WindowInfo Win(int monitor = 0) =>
        new("w3", 42, 7, "notepad", "notes.txt - Notepad", "Notepad", "app", new Rect(100, 50, 800, 600), null, WindowFlags.Foreground, monitor);

    [Fact]
    public void PrimaryIsM1ThenLeftToRight()
    {
        var m = Displays.Number([Right, Laptop, Left]);
        Assert.Equal([1, 2, 3], m.Select(x => x.Number));
        Assert.True(m[0].Primary);
        Assert.Equal(Left.Bounds, m[1].Bounds);
        Assert.Equal(Right.Bounds, m[2].Bounds);
    }

    [Fact]
    public void SingleMonitorOutputIsByteIdentical()
    {
        // Same text as before monitors existed: no header, no m-label.
        Assert.Equal("w3 app \"notes.txt - Notepad\" notepad [100,50 800x600] fg", Format.Window(Win()));
        Assert.Equal("", Format.Monitors(Displays.Number([Laptop])));
        Assert.Equal("", Format.Monitors([]));
    }

    [Fact]
    public void TwoMonitorsGetLabelsAndHeader()
    {
        Assert.Equal("w3 app \"notes.txt - Notepad\" notepad [100,50 800x600] m2 fg", Format.Window(Win(2)));
        Assert.Equal("m1 [0,0 1920x1200] 120dpi primary\nm2 [1920,0 2560x1440] 96dpi\n",
            Format.Monitors(Displays.Number([Laptop, Right])));
    }

    [Fact]
    public void WindowBelongsToTheMonitorShowingMostOfIt()
    {
        var m = Displays.Number([Laptop, Right]);
        Assert.Equal(1, Displays.MonitorOf(m, new Rect(1500, 100, 600, 400))!.Number); // 420 px left, 180 px right
        Assert.Equal(2, Displays.MonitorOf(m, new Rect(1800, 100, 600, 400))!.Number);
        Assert.Equal(2, Displays.MonitorOf(m, new Rect(5000, 100, 100, 100))!.Number);   // off every screen: nearest
        Assert.Null(Displays.MonitorOf([], new Rect(0, 0, 10, 10)));
    }

    [Fact]
    public void DefaultCaptureIsTheWorkingWindowsMonitor()
    {
        var m = Displays.Number([Laptop, Right]);
        Assert.Equal(2, Displays.CaptureMonitor(m, new Rect(2000, 100, 800, 600), new Rect(10, 10, 300, 300))!.Number);
        Assert.Equal(1, Displays.CaptureMonitor(m, null, new Rect(10, 10, 300, 300))!.Number); // no session window: foreground's
        Assert.Equal(1, Displays.CaptureMonitor(m, null, null)!.Number);                       // neither: primary
        Assert.Equal(1, Displays.CaptureMonitor(m, default(Rect), null)!.Number);              // empty rect is no window
    }

    sealed class FakeScreens
    {
        public List<RawMonitor> Now = [Laptop, Right];
        public Displays D => _d ??= new Displays(() => Now);
        Displays? _d;
    }

    [Fact]
    public void VersionIsStableWhileNothingChanges()
    {
        var f = new FakeScreens();
        int v = f.D.Current().Version;
        Assert.Equal(v, f.D.Current().Version);
        f.D.Check(v, "c1"); // no throw
    }

    [Theory]
    [InlineData("dpi")]
    [InlineData("unplug")]
    [InlineData("plug")]
    [InlineData("resolution")]
    [InlineData("dock")]
    [InlineData("primary")]
    public void StaleRefRefusedAfterDisplayChange(string change)
    {
        var f = new FakeScreens();
        int v = f.D.Current().Version;
        f.Now = change switch
        {
            "dpi" => [Laptop with { Dpi = 144 }, Right],
            "unplug" => [Laptop],
            "plug" => [Laptop, Right, Left],
            "resolution" => [Laptop, Right with { Bounds = new Rect(1920, 0, 1920, 1080) }],
            "dock" => [Right with { Primary = true }], // laptop docked with its lid closed
            _ => [Laptop with { Primary = false }, Right with { Primary = true }],
        };
        var ex = Assert.Throws<UcaException>(() => f.D.Check(v, "c7"));
        Assert.Equal(ErrorCodes.StaleRef, ex.Code);
        Assert.Contains("c7", ex.Message);
        f.D.Check(f.D.Current().Version, "c8"); // a capture taken after the change is fine
    }

    [Fact]
    public void DisplayMessageStalesEvenIfTheChangeWasUndone()
    {
        // Monitor unplugged and plugged back between two reads: only WM_DISPLAYCHANGE tells.
        var f = new FakeScreens();
        int v = f.D.Current().Version;
        f.D.Invalidate();
        Assert.Throws<UcaException>(() => f.D.Check(v, "c1"));
        int v2 = f.D.Current().Version;
        Assert.Equal(v2, f.D.Current().Version); // no further bumps once re-read
    }

    [Fact]
    public void EnumerationOrderDoesNotChangeTheVersion()
    {
        var f = new FakeScreens();
        int v = f.D.Current().Version;
        f.Now = [Right, Laptop];
        Assert.Equal(v, f.D.Current().Version);
    }

    [Fact]
    public void WorkAreaChangeKeepsCapturesValid()
    {
        // Taskbar moved or an appbar docked: no screen pixel moved, so image points still map correctly.
        var f = new FakeScreens();
        int v = f.D.Current().Version;
        f.Now = [Laptop with { WorkArea = new Rect(0, 48, 1920, 1152) }, Right];
        f.D.Check(v, "c1"); // no throw
    }

    [Fact]
    public void WindowPointFollowsAMovedWindow()
    {
        var then = new Rect(100, 50, 800, 600);
        Assert.Equal((150, 80), Displays.Follow((150, 80), then, then, "w3@(50,30)"));
        Assert.Equal((2050, 130), Displays.Follow((150, 80), then, new Rect(2000, 100, 800, 600), "w3@(50,30)")); // to m2
    }

    [Fact]
    public void WindowPointRefusedOnceTheWindowIsGoneOrResized()
    {
        var then = new Rect(100, 50, 800, 600);
        foreach (var now in new Rect?[] { null, default(Rect), new Rect(100, 50, 1000, 600), new Rect(100, 50, 1000, 750) }) // gone, empty, resized, rescaled 125%
        {
            var ex = Assert.Throws<UcaException>(() => Displays.Follow((150, 80), then, now, "c4@(150,80)"));
            Assert.Equal(ErrorCodes.StaleRef, ex.Code);
            Assert.Contains("c4@(150,80)", ex.Message);
        }
    }
}
