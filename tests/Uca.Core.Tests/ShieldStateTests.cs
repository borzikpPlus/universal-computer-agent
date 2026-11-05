using Uca.Core;
using static Uca.Core.InputMsg;

namespace Uca.Core.Tests;

/// <summary>A ShieldState on a hand-driven clock, plus shorthands for hook events.</summary>
sealed class ShieldRig
{
    public long Now = 1_000;
    public readonly ShieldState S;
    public ShieldRig() => S = new ShieldState(() => Now);

    public ShieldDecision Key(uint vk, bool down, InputOrigin o = InputOrigin.Physical, bool sys = false) =>
        S.OnKey(o, down ? (sys ? SysKeyDown : KeyDown) : (sys ? SysKeyUp : KeyUp), vk, vk + 0x100, 0);

    public ShieldDecision Mouse(uint msg, int x = 10, int y = 20, InputOrigin o = InputOrigin.Physical) => S.OnMouse(o, msg, x, y, 0);
}

public class ShieldStateTests
{
    const uint A = 0x41, B = 0x42, Ctrl = 0x11, LCtrl = 0xA2, RCtrl = 0xA3, Alt = 0x12, LAlt = 0xA4, RAlt = 0xA5, Esc = 0x1B;
    const ShieldDecision Pass = ShieldDecision.Pass, Hold = ShieldDecision.Hold, Swallow = ShieldDecision.Swallow;

    static (uint Msg, uint Vk)[] Keys(List<RawInput> l) => [.. l.Select(e => (e.Msg, e.Vk))];

    [Fact]
    public void WithoutAShieldEverythingPasses()
    {
        var r = new ShieldRig();
        Assert.Equal(Pass, r.Key(A, true));
        Assert.Equal(Pass, r.Key(Esc, true));
        Assert.Equal(Pass, r.Mouse(LButtonDown));
        Assert.Equal(Pass, r.Mouse(MouseMove));
        var end = r.S.End();
        Assert.Empty(end.Held);
        Assert.False(end.Aborted);
    }

    [Fact]
    public void HoldsPhysicalKeysAndReturnsThemInOrder()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Hold, r.Key(A, false));
        Assert.Equal(Hold, r.Key(B, true));
        Assert.Equal(Hold, r.Key(B, false));
        var end = r.S.End();
        Assert.Equal([(KeyDown, A), (KeyUp, A), (KeyDown, B), (KeyUp, B)], Keys(end.Held));
        Assert.Equal(0, end.Synthesized);
        Assert.Equal(0, end.OverflowDropped);
        Assert.Equal(A + 0x100, end.Held[0].Scan);
    }

    [Theory]
    [InlineData(InputOrigin.UcaMarked)]
    [InlineData(InputOrigin.ForeignInjected)]
    public void InjectedInputPassesAndIsNotTakenForTheUser(InputOrigin o)
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Pass, r.Key(Ctrl, true, o));
        Assert.Equal(Pass, r.Key(Alt, true, o));
        Assert.Equal(Pass, r.Mouse(LButtonDown, o: o));
        // Injected Ctrl+Alt is not the user's: Esc is a plain abort, not the kill switch.
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, true));
        Assert.Empty(r.S.End().Held);
    }

    [Fact]
    public void KeysOnlyLetsTheMouseThrough()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysOnly);
        Assert.Equal(Pass, r.Mouse(MouseMove));
        Assert.Equal(Pass, r.Mouse(LButtonDown));
        Assert.Equal(Pass, r.Mouse(LButtonUp));
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Hold, r.Key(A, false));
        Assert.Equal(2, r.S.End().Held.Count);
    }

    [Fact]
    public void MovesAreSwallowedClicksAndWheelHeld()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Swallow, r.Mouse(MouseMove));
        Assert.Equal(Hold, r.Mouse(LButtonDown, 5, 6));
        Assert.Equal(Hold, r.Mouse(LButtonUp, 5, 6));
        Assert.Equal(Hold, r.Mouse(MouseWheel, 7, 8));
        var end = r.S.End();
        Assert.Equal([LButtonDown, LButtonUp, MouseWheel], end.Held.Select(e => e.Msg));
        Assert.Equal((5, 6), (end.Held[0].X, end.Held[0].Y));
        Assert.Equal(0, end.OverflowDropped); // moves are not overflow
    }

    [Fact]
    public void ExpiresOnItsOwnAtTheDeadline()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Now += 2999;
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Hold, r.Key(A, false));
        r.Now += 1;
        Assert.Equal(Pass, r.Key(B, true));
        Assert.Equal(Pass, r.Mouse(LButtonDown));
        Assert.Equal(Pass, r.Key(B, false));
        Assert.Equal(Pass, r.Mouse(LButtonUp));
        Assert.Equal(2, r.S.End().Held.Count);
    }

    [Fact]
    public void StuckKeyNov2026_ReleaseAfterExpiryIsAppended()
    {
        // Ctrl pressed while held, released after the shield had expired: its release went through live, so replaying
        // only the press used to leave Ctrl down system-wide.
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(LCtrl, true));
        r.Now += 3500;
        Assert.Equal(Pass, r.Key(LCtrl, false));
        var end = r.S.End();
        Assert.Equal([(KeyDown, LCtrl), (KeyUp, LCtrl)], Keys(end.Held));
        Assert.Equal(1, end.Synthesized);
        Assert.Equal(LCtrl + 0x100, end.Held[1].Scan); // same scan code and flags as the press
    }

    [Fact]
    public void StuckButtonNov2026_ReleaseAfterExpiryIsAppended()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Mouse(RButtonDown, 40, 50));
        r.Now += 3500;
        Assert.Equal(Pass, r.Mouse(RButtonUp, 41, 51));
        var end = r.S.End();
        Assert.Equal([RButtonDown, RButtonUp], end.Held.Select(e => e.Msg));
        Assert.Equal((40, 50), (end.Held[1].X, end.Held[1].Y));
        Assert.Equal(1, end.Synthesized);
    }

    [Fact]
    public void AltPressIsClosedWithSysKeyUp()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(LAlt, true, sys: true));
        r.Now += 5000;
        Assert.Equal(Pass, r.Key(LAlt, false, sys: true));
        Assert.Equal([(SysKeyDown, LAlt), (SysKeyUp, LAlt)], Keys(r.S.End().Held));
    }

    [Fact]
    public void KeyStillPhysicallyDownGetsNoRelease()
    {
        // The user still holds it: their own release comes later, live, and closes the replayed press.
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Key(Ctrl, true);
        r.Mouse(LButtonDown);
        var end = r.S.End();
        Assert.Equal(2, end.Held.Count);
        Assert.Equal(0, end.Synthesized);
        Assert.Equal(Pass, r.Key(Ctrl, false));
        Assert.Equal(Pass, r.Mouse(LButtonUp));
    }

    [Fact]
    public void EscAbortsLetsItThroughAndEndsTheShield()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, true));
        Assert.Equal(Pass, r.Key(Esc, false));
        Assert.Equal(Pass, r.Key(A, false));
        Assert.Equal(Pass, r.Mouse(LButtonDown));
        var end = r.S.End();
        Assert.True(end.Aborted);
        Assert.Equal([(KeyDown, A), (KeyUp, A)], Keys(end.Held)); // A's live release closes the held press
    }

    [Fact]
    public void EscReleaseDuringTheShieldAlsoAborts()
    {
        var r = new ShieldRig();
        r.Key(Esc, true); // pressed before the shield
        r.S.Begin(3000);
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, false));
        Assert.True(r.S.End().Aborted);
    }

    [Theory]
    [InlineData(Ctrl, Alt)]
    [InlineData(LCtrl, LAlt)]
    [InlineData(RCtrl, RAlt)]
    [InlineData(LCtrl, RAlt)]
    public void KillSwitchWithModifiersHeldBack(uint ctrl, uint alt)
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(ctrl, true));
        Assert.Equal(Hold, r.Key(alt, true, sys: true));
        Assert.Equal(ShieldDecision.KillSwitch, r.Key(Esc, true, sys: true));
        // The shield is over: the rest goes through live, and the held modifiers get their releases.
        Assert.Equal(Pass, r.Key(Esc, false, sys: true));
        Assert.Equal(Pass, r.Key(alt, false, sys: true));
        Assert.Equal(Pass, r.Key(ctrl, false));
        var end = r.S.End();
        Assert.True(end.Aborted);
        Assert.Equal(2, end.Synthesized);
        Assert.Equal([(KeyDown, ctrl), (SysKeyDown, alt), (KeyUp, ctrl), (SysKeyUp, alt)], Keys(end.Held));
    }

    [Fact]
    public void KillSwitchWithModifiersPressedBeforeTheShield()
    {
        var r = new ShieldRig();
        Assert.Equal(Pass, r.Key(LCtrl, true));
        Assert.Equal(Pass, r.Key(LAlt, true, sys: true));
        r.S.Begin(3000);
        Assert.Equal(ShieldDecision.KillSwitch, r.Key(Esc, true, sys: true));
        Assert.True(r.S.End().Aborted);
    }

    [Fact]
    public void EscWithOnlyOneModifierIsAPlainAbort()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Key(LCtrl, true);
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, true));
        var r2 = new ShieldRig();
        r2.S.Begin(3000);
        r2.Key(LAlt, true, sys: true);
        Assert.Equal(ShieldDecision.Abort, r2.Key(Esc, true, sys: true));
    }

    [Fact]
    public void CtrlAltEscWithoutAShieldIsTheSystemHotkeysJob()
    {
        var r = new ShieldRig();
        r.Key(LCtrl, true);
        r.Key(LAlt, true, sys: true);
        Assert.Equal(Pass, r.Key(Esc, true, sys: true));
    }

    [Fact]
    public void LostKeyUpAcrossADesktopSwitch_NextPhysicalReleaseResyncs()
    {
        // Ctrl+Alt+Del: the key-ups go to the secure desktop and the hooks never see them.
        var r = new ShieldRig();
        r.Key(LCtrl, true);
        r.Key(LAlt, true, sys: true);
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(LCtrl, true));
        r.Now += 4000;
        Assert.Equal(Pass, r.Key(LCtrl, false)); // the user's next real release clears the stale state
        var end = r.S.End();
        Assert.Equal([(KeyDown, LCtrl), (KeyUp, LCtrl)], Keys(end.Held));
    }

    [Fact]
    public void LostKeyUpAcrossADesktopSwitch_ShieldOnlyClosesWhatItHeld()
    {
        var r = new ShieldRig();
        r.Key(LCtrl, true); // its release is lost
        r.S.Begin(3000);
        r.Key(A, true);
        r.Now += 4000;
        r.Key(A, false);
        var end = r.S.End();
        Assert.Equal([(KeyDown, A), (KeyUp, A)], Keys(end.Held)); // no Ctrl release invented from a stale tracker
    }

    [Fact]
    public void LostKeyUpAcrossADesktopSwitch_PhantomCtrlErrsTowardStopping()
    {
        // A stale Ctrl plus the user's real Alt+Esc reads as the kill switch: control goes off (safe side) until the
        // user re-enables it. Reconciling with GetAsyncKeyState is a later roadmap task.
        var r = new ShieldRig();
        r.Key(LCtrl, true);
        r.S.Begin(3000);
        r.Key(LAlt, true, sys: true);
        Assert.Equal(ShieldDecision.KillSwitch, r.Key(Esc, true, sys: true));
    }

    [Fact]
    public void BeyondTheCapEventsAreCountedAsDropped()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        for (int i = 0; i < ShieldState.MaxHeld; i++) Assert.Equal(Hold, r.Mouse(MouseWheel));
        Assert.Equal(Swallow, r.Mouse(MouseWheel));
        Assert.Equal(Swallow, r.Key(A, true));
        var end = r.S.End();
        Assert.Equal(ShieldState.MaxHeld, end.Held.Count);
        Assert.Equal(2, end.OverflowDropped);
    }

    [Fact]
    public void ReleasesDroppedOnOverflowAreStillReplayed()
    {
        // Pressed live before the shield, released into a full buffer: without its release it would stay down.
        var r = new ShieldRig();
        r.Key(RCtrl, true);
        r.Mouse(LButtonDown, 3, 4);
        r.S.Begin(3000);
        for (int i = 0; i < ShieldState.MaxHeld; i++) r.Mouse(MouseWheel);
        Assert.Equal(Swallow, r.Key(RCtrl, false));
        Assert.Equal(Swallow, r.Mouse(LButtonUp, 3, 4));
        var end = r.S.End();
        Assert.Equal(2, end.Synthesized);
        Assert.Equal(2, end.OverflowDropped);
        Assert.Equal((KeyUp, RCtrl, RCtrl + 0x100), (end.Held[^2].Msg, end.Held[^2].Vk, end.Held[^2].Scan));
        Assert.Equal((LButtonUp, 3, 4), (end.Held[^1].Msg, end.Held[^1].X, end.Held[^1].Y));
    }

    [Fact]
    public void BeginStartsClean()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Key(A, true);
        r.Key(Esc, true);
        r.S.Begin(3000);
        Assert.Equal(Hold, r.Key(B, true));
        var end = r.S.End();
        Assert.False(end.Aborted);
        Assert.Equal([(KeyDown, B)], Keys(end.Held));
    }

    [Fact]
    public void AfterEndNothingIsHeld()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Key(A, true);
        r.S.End();
        Assert.Equal(Pass, r.Key(A, false));
        Assert.Equal(Pass, r.Mouse(MouseMove));
        Assert.Empty(r.S.End().Held);
    }

    [Fact]
    public void OutsideTheUserWindowOnlyReleasesAreReplayed()
    {
        var held = new List<RawInput>
        {
            new(true, KeyDown, A, 0, 0, 0, 0, 0), new(true, KeyUp, Ctrl, 0, 0, 0, 0, 0), new(false, LButtonDown, 0, 0, 0, 1, 1, 0),
            new(false, MouseWheel, 0, 0, 0, 1, 1, 0), new(false, MButtonUp, 0, 0, 0, 1, 1, 0), new(true, SysKeyUp, Alt, 0, 0, 0, 0, 0),
        };
        Assert.Same(held, ShieldState.ForReplay(held, intoUserWindow: true));
        Assert.Equal([KeyUp, MButtonUp, SysKeyUp], ShieldState.ForReplay(held, intoUserWindow: false).Select(e => e.Msg));
    }

    [Fact]
    public void TheDecisionFunctionAllocatesNothing()
    {
        var r = new ShieldRig();
        void Burst()
        {
            r.Key(A, true); r.Key(A, false); r.Key(B, true, InputOrigin.UcaMarked); r.Key(B, false, InputOrigin.ForeignInjected);
            r.Mouse(MouseMove); r.Mouse(LButtonDown); r.Mouse(LButtonUp); r.Mouse(MouseWheel);
        }
        r.S.Begin(1_000_000);
        Burst(); // JIT and first-touch out of the way
        r.S.End();
        // The runtime itself (tiered JIT call counting, OSR) now and then allocates on this thread mid-loop; an
        // allocation by the decision function would show in every attempt, so one clean attempt of three proves it.
        var attempts = new List<long>();
        for (int attempt = 0; attempt < 3 && (attempts.Count == 0 || attempts[^1] != 0); attempt++)
        {
            r.S.Begin(1_000_000);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 600; i++) Burst(); // fills the buffer and runs into overflow
            r.Key(LCtrl, true); r.Key(LAlt, true, sys: true); r.Key(Esc, true); // kill switch path
            for (int i = 0; i < 100; i++) Burst(); // no shield any more
            attempts.Add(GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(r.S.End().OverflowDropped > 0);
        }
        Assert.True(attempts[^1] == 0, "allocated bytes per attempt: " + string.Join(", ", attempts));
    }
}
