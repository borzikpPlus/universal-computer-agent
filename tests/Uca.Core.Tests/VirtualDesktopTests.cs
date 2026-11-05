using Uca.Core;

namespace Uca.Core.Tests;

public class VirtualDesktopTests
{
    static readonly Guid D1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid D2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid D3 = Guid.Parse("33333333-3333-3333-3333-333333333333");
    static readonly Guid[] Three = [D1, D2, D3];
    const int Shell = VirtualDesktops.CloakedShell;

    static WindowInfo Win(WindowFlags flags = WindowFlags.None, int desk = 0, string cls = "Notepad") =>
        new("w5", 0x1234, 42, "notepad", "Untitled - Notepad", cls, "app", new Rect(10, 20, 800, 600), null, flags) { Desktop = desk };

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void UncloakedOrUnreadableIsCurrent(int? cloaked) =>
        Assert.Equal((DesktopPlace.Current, 0), VirtualDesktops.Classify(cloaked, Three, D1, false, D2));

    [Theory]
    [InlineData(VirtualDesktops.CloakedApp)]
    [InlineData(VirtualDesktops.CloakedInherited)]
    [InlineData(VirtualDesktops.CloakedShell | VirtualDesktops.CloakedInherited)]
    [InlineData(VirtualDesktops.CloakedApp | VirtualDesktops.CloakedShell)]
    public void OnlyTheShellCloakAloneMeansAnotherDesktop(int cloaked) =>
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(cloaked, Three, D1, false, D2).Place);

    [Fact]
    public void SingleDesktopDropsEveryCloakedWindowAsBefore()
    {
        // Even when the manager claims another desktop: with one desktop nothing can be elsewhere.
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, [], Guid.Empty, false, D2).Place);
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, [D1], D1, null, null).Place);
    }

    [Fact]
    public void NumbersTheDesktopFromTheRegistryOrder()
    {
        Assert.Equal((DesktopPlace.Other, 2), VirtualDesktops.Classify(Shell, Three, D1, false, D2));
        Assert.Equal((DesktopPlace.Other, 1), VirtualDesktops.Classify(Shell, Three, D3, false, D1));
    }

    [Fact]
    public void ManagerRefinesTheCloak()
    {
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, Three, D1, true, D2).Place);       // on this desktop
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, Three, D1, false, Guid.Empty).Place); // on no desktop
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, Three, D1, null, D1).Place);          // id = current
    }

    [Fact]
    public void LiveManagerOutranksAStaleRegistry()
    {
        // Just after the user switched away from desk1, the cached CurrentVirtualDesktop still says desk1.
        Assert.Equal((DesktopPlace.Other, 1), VirtualDesktops.Classify(Shell, Three, D1, false, D1));
        Assert.Equal((DesktopPlace.Other, 0), VirtualDesktops.Classify(Shell, Three, D1, false, null));
    }

    [Fact]
    public void UntrackedWindowIsHiddenShellUi() // TYPE_E_ELEMENTNOTFOUND maps to Guid.Empty
    {
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, Three, D1, null, Guid.Empty).Place);
        Assert.Equal(DesktopPlace.Hidden, VirtualDesktops.Classify(Shell, Three, D1, false, Guid.Empty).Place);
    }

    [Fact]
    public void ManagerErrorIsUnknownDesktopNotDropped()
    {
        Assert.Equal((DesktopPlace.Other, 0), VirtualDesktops.Classify(Shell, Three, D1, null, null)); // RPC failure, Explorer hung
        Assert.Equal((DesktopPlace.Other, 0), VirtualDesktops.Classify(Shell, Three, Guid.Empty, false, Guid.NewGuid()));
    }

    [Fact]
    public void ParsesRegistryBlobs()
    {
        var blob = new byte[40]; // two GUIDs and a stray tail
        D1.ToByteArray().CopyTo(blob, 0);
        D2.ToByteArray().CopyTo(blob, 16);
        Assert.Equal([D1, D2], VirtualDesktops.ParseIds(blob));
        Assert.Empty(VirtualDesktops.ParseIds(null));
        Assert.Equal(D2, VirtualDesktops.ParseId(D2.ToByteArray()));
        Assert.Equal(Guid.Empty, VirtualDesktops.ParseId(new byte[3]));
    }

    [Fact]
    public void WindowLineUnchangedOnTheUsersDesktop() =>
        Assert.Equal("w5 app \"Untitled - Notepad\" notepad [10,20 800x600] fg", Format.Window(Win(WindowFlags.Foreground)));

    [Fact]
    public void WindowLineLabelsTheDesktop()
    {
        Assert.Equal("w5 app \"Untitled - Notepad\" notepad [10,20 800x600] desk2", Format.Window(Win(WindowFlags.OtherDesktop, 2)));
        Assert.EndsWith("] other desktop", Format.Window(Win(WindowFlags.OtherDesktop)));
    }

    [Fact]
    public void EveryActOnAnotherDesktopIsRefused()
    {
        var ex = Assert.Throws<UcaException>(() => VirtualDesktops.RefuseAct(Win(WindowFlags.OtherDesktop, 3)));
        Assert.Equal(ErrorCodes.OtherDesktop, ex.Code);
        Assert.Contains("desk3", ex.Message);
        VirtualDesktops.RefuseAct(Win());
        VirtualDesktops.RefuseAct(null);
    }

    [Fact]
    public void ReadsAreLabelled()
    {
        Assert.Contains("may be stale", VirtualDesktops.ReadNote("Chrome_WidgetWin_1"));
        Assert.Contains("suspended", VirtualDesktops.ReadNote("ApplicationFrameWindow"));
        Assert.Equal("(other desktop: read-only)\n", VirtualDesktops.ReadNote("Notepad"));
    }
}
