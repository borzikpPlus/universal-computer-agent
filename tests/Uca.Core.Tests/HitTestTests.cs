using Uca.Core;

namespace Uca.Core.Tests;

public class HitTestTests
{
    const nint Target = 10, Popup = 11, Menu = 12, UserWin = 20, Overlay = 30;
    static bool Own(nint h) => h is Target or Popup or Menu;
    static string Name(nint h) => $"w{h}";
    static HitTest.Facts Clear => new(Target, RootEnabled: true, Cover: 0, MenuMode: false, MenuAtPoint: false, MoveSize: false, ForeignCapture: false);

    [Fact]
    public void ThePointOnTheTargetOrItsPopupIsClicked()
    {
        Assert.Null(HitTest.Decide(Clear, Own, Name));
        Assert.Null(HitTest.Decide(Clear with { Root = Popup }, Own, Name));
    }

    [Fact]
    public void TheUsersWindowOverThePointIsOccluded()
    {
        var r = HitTest.Decide(Clear with { Root = UserWin }, Own, Name);
        Assert.Equal(ErrorCodes.Occluded, r?.Code);
        Assert.Contains("w20", r?.Reason);
        Assert.Equal(ErrorCodes.Occluded, HitTest.Decide(Clear with { Root = 0 }, Own, Name)?.Code);
    }

    [Fact]
    public void ADisabledOrClickThroughCoverWindowFromPointLooksThroughIsOccluded()
    {
        var r = HitTest.Decide(Clear with { Cover = Overlay }, Own, Name);
        Assert.Equal(ErrorCodes.Occluded, r?.Code);
        Assert.Contains("w30", r?.Reason);
    }

    [Fact]
    public void ADisabledTargetIsBusy() =>
        Assert.Equal(ErrorCodes.AppBusy, HitTest.Decide(Clear with { RootEnabled = false }, Own, Name)?.Code);

    [Fact]
    public void MenuModeAllowsOnlyAClickOnTheMenu()
    {
        Assert.Equal(ErrorCodes.AppBusy, HitTest.Decide(Clear with { MenuMode = true }, Own, Name)?.Code);
        Assert.Null(HitTest.Decide(Clear with { Root = Menu, MenuMode = true, MenuAtPoint = true }, Own, Name));
    }

    [Fact]
    public void CaptureAndMoveSizeModesAreBusy()
    {
        Assert.Equal(ErrorCodes.AppBusy, HitTest.Decide(Clear with { ForeignCapture = true }, Own, Name)?.Code);
        Assert.Equal(ErrorCodes.AppBusy, HitTest.Decide(Clear with { MoveSize = true }, Own, Name)?.Code);
    }
}
