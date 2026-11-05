using Uca.Core;

namespace Uca.Core.Tests;

public class ConfirmGateTests
{
    const long Shown = 10_000;

    [Fact]
    public void DialogNeverActivatesButKeepsTaskbarButtonAndTopmost()
    {
        // A WinForms FixedDialog's own style plus a tool-window bit someone might add: the result must still flash.
        long ex = ConfirmGate.ExStyle(0x10000 | ConfirmGate.ExToolWindow);
        Assert.Equal(ConfirmGate.ExNoActivate, ex & ConfirmGate.ExNoActivate);
        Assert.Equal(ConfirmGate.ExAppWindow, ex & ConfirmGate.ExAppWindow);
        Assert.Equal(ConfirmGate.ExTopmost, ex & ConfirmGate.ExTopmost);
        Assert.Equal(0, ex & ConfirmGate.ExToolWindow);
        Assert.Equal(0x10000, ex & 0x10000); // the base style is kept
        Assert.Equal(3, ConfirmGate.MaNoActivate); // MA_NOACTIVATE: the click is delivered, not eaten (4)
    }

    [Fact]
    public void FreshArmedPhysicalPressOnAllowApproves()
    {
        long press = Shown + ConfirmGate.ArmMs + 200;
        Assert.True(ConfirmGate.IsPhysicalApproval(press + 120, press, Shown, pressInsideAllow: true));
    }

    [Fact]
    public void PressBeforeArmingDoesNotApprove()
    {
        // The user was already clicking where the dialog popped up.
        long press = Shown + ConfirmGate.ArmMs - 1;
        Assert.False(ConfirmGate.IsPhysicalApproval(press + 50, press, Shown, true));
        Assert.True(ConfirmGate.IsPhysicalApproval(Shown + ConfirmGate.ArmMs + 50, Shown + ConfirmGate.ArmMs, Shown, true));
    }

    [Fact]
    public void InjectedClickLeavesOnlyAnOldPhysicalPressAndDoesNotApprove()
    {
        // Injected input never updates the hook's physical press: the button-up an injected click produces is judged
        // against the user's last real press, which is stale (or outside the button).
        long realPress = Shown + 1_000;
        Assert.False(ConfirmGate.IsPhysicalApproval(realPress + ConfirmGate.FreshMs, realPress, Shown, true));
        Assert.False(ConfirmGate.IsPhysicalApproval(realPress + 100, realPress, Shown, pressInsideAllow: false));
    }

    [Fact]
    public void NoPhysicalPressOrNotShownYetNeverApproves()
    {
        const long never = -1_000_000; // PhysicalInputMonitor's initial value
        Assert.False(ConfirmGate.IsPhysicalApproval(5_000, never, Shown, true));
        Assert.False(ConfirmGate.IsPhysicalApproval(5_000, 4_900, long.MaxValue, true)); // OnShown not reached
    }
}
