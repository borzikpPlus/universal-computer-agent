using Uca.Core;
using static Uca.Core.InputMsg;

namespace Uca.Core.Tests;

/// <summary>A ShieldState on a hand-driven clock, plus shorthands for hook events.</summary>
sealed class ShieldRig
{
    public long Now = 1_000;
    public readonly ShieldState S;
    public ShieldRig(bool holdForeign = false) => S = new ShieldState(() => Now) { HoldForeign = holdForeign };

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

    // ---- Focus guard shield (P2.T5) ----

    [Fact]
    public void TheGuardHoldsKeysOnlyAndEndsOnlyItsOwnShield()
    {
        var r = new ShieldRig();
        Assert.True(r.S.TryBeginGuard(2000, out int gen));
        Assert.True(r.S.IsCurrent(gen));
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Pass, r.Mouse(LButtonDown)); // the user's click goes through: picking a window stays theirs
        var end = r.S.EndIf(gen);
        Assert.NotNull(end);
        Assert.Equal([(KeyDown, A)], Keys(end.Value.Held));
        Assert.Null(r.S.EndIf(gen)); // already over
        Assert.False(r.S.IsCurrent(gen));
    }

    [Fact]
    public void TheGuardNeverBeginsOverAnotherShield()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.Full, ShieldKind.Burst);
        Assert.Equal(Hold, r.Key(A, true));
        Assert.False(r.S.TryBeginGuard(2000, out _));
        Assert.Equal([(KeyDown, A)], Keys(r.S.End().Held)); // the burst's held keys are intact
    }

    [Fact]
    public void ABurstStartingOverTheGuardTakesItsKeysOver()
    {
        var r = new ShieldRig();
        Assert.True(r.S.TryBeginGuard(2000, out int gen));
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Hold, r.Key(A, false));
        r.Now += 100;
        r.S.Begin(3000, ShieldMode.Full, ShieldKind.Burst);
        Assert.False(r.S.IsCurrent(gen));
        Assert.Null(r.S.EndIf(gen)); // the guard must not end the burst's shield
        Assert.Equal(Hold, r.Mouse(LButtonDown)); // the burst's mode now
        Assert.Equal(Hold, r.Key(B, true));
        var end = r.S.End();
        Assert.Equal([(KeyDown, A), (KeyUp, A), (KeyDown, B)], Keys(end.Held.Where(e => e.Keyboard).ToList()));
    }

    [Fact]
    public void TheGuardHoldsEscLikeAnyKeyButNotTheKillSwitch()
    {
        var r = new ShieldRig();
        Assert.True(r.S.TryBeginGuard(2000, out int gen));
        Assert.Equal(Hold, r.Key(Esc, true));  // the stealer is in front: it would cancel the agent's dialog
        Assert.Equal(Hold, r.Key(Esc, false));
        Assert.Equal(Hold, r.Key(A, true));    // and the hold goes on
        var end = r.S.EndIf(gen);
        Assert.Equal([(KeyDown, Esc), (KeyUp, Esc), (KeyDown, A)], Keys(end!.Value.Held));
        Assert.False(end.Value.Aborted);

        Assert.True(r.S.TryBeginGuard(2000, out _));
        r.Key(Ctrl, true);
        r.Key(Alt, true);
        Assert.Equal(ShieldDecision.KillSwitch, r.Key(Esc, true));
    }

    [Fact]
    public void AnExpiredGuardHandsNothingStaleToTheNextShield()
    {
        var r = new ShieldRig();
        Assert.True(r.S.TryBeginGuard(2000, out _));
        Assert.Equal(Hold, r.Key(A, true));
        r.Now += 2500; // the guard's worker never came: its keys go live from here
        Assert.Equal(Pass, r.Key(A, false));
        r.S.Begin(3000);
        Assert.Empty(r.S.End().Held);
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
        r.S.Begin(3000, ShieldMode.Keys);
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

    [Fact]
    public void GuardEscGoesThroughToTheUsersWindow()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.Keys, ShieldKind.Guard);
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, true)); // closes their popup
        r.Now += 600;
        Assert.Equal(Pass, r.Key(Esc, true)); // autorepeat
        Assert.Equal(Pass, r.Key(Esc, false));
        var end = r.S.End();
        Assert.True(end.Aborted);
        Assert.Equal([(KeyDown, A)], Keys(end.Held));
    }

    [Theory]
    [InlineData(ShieldMode.KeysAndButtons)]
    [InlineData(ShieldMode.Full)]
    public void BurstEscStopsUcaOnlyWithItsRepeatsAndRelease(ShieldMode mode)
    {
        var r = new ShieldRig();
        r.S.Begin(3000, mode, ShieldKind.Burst);
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(ShieldDecision.AbortSwallowed, r.Key(Esc, true));
        Assert.Equal(Pass, r.Key(A, false)); // the shield is over
        r.Now += 900; // keyboard delay, then autorepeat: still the same press, after the shield too
        Assert.Equal(Swallow, r.Key(Esc, true));
        r.Now += 30;
        Assert.Equal(Swallow, r.Key(Esc, true));
        var end = r.S.End();
        Assert.True(end.Aborted);
        Assert.Equal([(KeyDown, A), (KeyUp, A)], Keys(end.Held)); // Esc is never replayed
        r.Now += 30;
        Assert.Equal(Swallow, r.Key(Esc, false));
        Assert.Equal(Pass, r.Key(Esc, true)); // the next press is the user's again
        Assert.Equal(Pass, r.Key(Esc, false));
    }

    [Fact]
    public void BurstEscReleaseOfAPressMadeBeforeGoesThrough()
    {
        var r = new ShieldRig();
        Assert.Equal(Pass, r.Key(Esc, true)); // the system saw the press: an up leaves nothing down
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, false));
        Assert.True(r.S.End().Aborted);
    }

    [Fact]
    public void BurstSwallowsARepeatOfAnEarlierPressOnceAndLetsItsReleaseThrough()
    {
        var r = new ShieldRig();
        Assert.Equal(Pass, r.Key(Esc, true));
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        Assert.Equal(ShieldDecision.AbortSwallowed, r.Key(Esc, true)); // the repeat would reach the target
        Assert.Equal(Pass, r.Key(Esc, true));
        Assert.Equal(Pass, r.Key(Esc, false)); // the system saw the press: it gets its release
        Assert.True(r.S.End().Aborted);
    }

    [Fact]
    public void BurstEscAfterTheLeaseRanOutIsStillSwallowedUntilEnd()
    {
        var r = new ShieldRig();
        r.S.Begin(1000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        r.Now += 1500; // the lease ran out mid-burst or in the wrap-up: the target may have the focus
        Assert.Equal(Pass, r.Key(A, true));
        Assert.Equal(ShieldDecision.AbortSwallowed, r.Key(Esc, true));
        Assert.Equal(Swallow, r.Key(Esc, false));
        Assert.True(r.S.End().Aborted);
        Assert.Equal(Pass, r.Key(Esc, true)); // after End it is the user's again
        Assert.Equal(Pass, r.Key(Esc, false));
        r.S.Begin(1000, ShieldMode.Keys, ShieldKind.Guard);
        r.Now += 1500;
        Assert.Equal(Pass, r.Key(Esc, true)); // a guard's Esc reaches the user's own window
    }

    [Fact]
    public void BurstEscWhoseReleaseWasMissedIsNotSwallowedForever()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        Assert.Equal(ShieldDecision.AbortSwallowed, r.Key(Esc, true));
        r.S.End();
        r.Now += ShieldState.EscHeldGapMs + 1; // its release never reached the hook (a desktop switch)
        Assert.Equal(Pass, r.Key(Esc, true));
        Assert.Equal(Pass, r.Key(Esc, false));
    }

    [Fact]
    public void BurstKillSwitchAndInjectedEscAreAsInAGuard()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        Assert.Equal(Pass, r.Key(Esc, true, InputOrigin.UcaMarked));
        Assert.Equal(Pass, r.Key(Esc, true, InputOrigin.ForeignInjected));
        Assert.Equal(Hold, r.Key(LCtrl, true));
        Assert.Equal(Hold, r.Key(LAlt, true, sys: true));
        Assert.Equal(ShieldDecision.KillSwitch, r.Key(Esc, true, sys: true));
        Assert.True(r.S.End().Aborted);
    }

    [Fact]
    public void BurstHoldsForeignEscOnlyWithTheSwitch()
    {
        var r = new ShieldRig(holdForeign: true);
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        Assert.Equal(ShieldDecision.AbortSwallowed, r.Key(Esc, true, InputOrigin.ForeignInjected)); // an on-screen keyboard's Esc
        Assert.Equal(Swallow, r.Key(Esc, false, InputOrigin.ForeignInjected));
        Assert.True(r.S.End().Aborted);
    }

    [Fact]
    public void AGuardAfterABurstLetsEscThroughAgain()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysAndButtons, ShieldKind.Burst);
        r.Key(Esc, true);
        r.Key(Esc, false);
        r.S.End();
        r.S.Begin(3000, ShieldMode.Keys, ShieldKind.Guard);
        Assert.Equal(ShieldDecision.Abort, r.Key(Esc, true));
        Assert.Equal(Pass, r.Key(Esc, false));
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

    // ---- Modes ----------------------------------------------------------------------------------------------

    [Fact]
    public void KeysAndButtonsLeavesTheCursorLiveAndHoldsTheRest()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysAndButtons);
        Assert.Equal(ShieldDecision.Live, r.Mouse(MouseMove, 1, 1));
        Assert.Equal(Hold, r.Mouse(LButtonDown, 5, 6));
        Assert.Equal(Hold, r.Mouse(LButtonUp, 5, 6));
        Assert.Equal(Hold, r.Mouse(MouseWheel, 7, 8)); // it may follow the focus into the agent's target
        Assert.Equal(Hold, r.Key(A, true));
        Assert.Equal(Hold, r.Key(A, false));
        Assert.True(r.S.UserMovedMouse);
        Assert.False(r.S.UserClicked);
        var end = r.S.End();
        Assert.Equal([LButtonDown, LButtonUp, MouseWheel, KeyDown, KeyUp], end.Held.Select(e => e.Msg));
    }

    [Fact]
    public void FullFreezesTheCursorAndNothingGoesLive()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.Full);
        Assert.Equal(Swallow, r.Mouse(MouseMove));
        Assert.Equal(Hold, r.Mouse(RButtonDown));
        Assert.Equal(Hold, r.Key(A, true));
        Assert.False(r.S.UserMovedMouse);
        Assert.False(r.S.UserClicked);
    }

    [Fact]
    public void KeysModeClickCountsAsTheUsersChoice()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.Keys);
        Assert.Equal(Pass, r.Mouse(MouseWheel));
        Assert.True(r.S.UserMovedMouse);
        Assert.False(r.S.UserClicked);
        Assert.Equal(Pass, r.Mouse(LButtonDown));
        Assert.True(r.S.UserClicked);
    }

    [Fact]
    public void AfterExpiryTheUsersMouseIsLiveAndCounts()
    {
        var r = new ShieldRig();
        r.S.Begin(1000);
        r.Now += 1000;
        Assert.Equal(Pass, r.Key(A, true)); // a live key is not a choice of window
        Assert.False(r.S.UserClicked);
        Assert.Equal(Pass, r.Mouse(MouseMove));
        Assert.True(r.S.UserMovedMouse);
        Assert.Equal(Pass, r.Mouse(MButtonDown));
        Assert.True(r.S.UserClicked);
    }

    [Fact]
    public void LiveFlagsOnlyCountWhileTheShieldIsOpen()
    {
        var r = new ShieldRig();
        r.Mouse(LButtonDown);
        r.Mouse(LButtonUp);
        r.S.Begin(3000, ShieldMode.Keys);
        Assert.False(r.S.UserClicked); // before Begin
        r.Mouse(LButtonDown);
        r.S.End();
        r.S.Begin(3000, ShieldMode.Keys);
        Assert.False(r.S.UserClicked); // Begin starts clean
        Assert.False(r.S.UserMovedMouse);
        r.S.End();
        r.Mouse(LButtonUp);
        r.Mouse(LButtonDown);
        Assert.False(r.S.UserClicked); // after End
    }

    [Fact]
    public void InjectedMouseNeverCountsAsTheUsers()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.Keys);
        r.Mouse(LButtonDown, o: InputOrigin.UcaMarked);
        r.Mouse(MouseMove, o: InputOrigin.ForeignInjected);
        Assert.False(r.S.UserMovedMouse);
        Assert.False(r.S.UserClicked);
    }

    [Fact]
    public void EscalateToFullFreezesTheCursorFromThere()
    {
        var r = new ShieldRig();
        r.S.Begin(3000, ShieldMode.KeysAndButtons);
        Assert.Equal(ShieldDecision.Live, r.Mouse(MouseMove));
        Assert.True(r.S.UserMovedMouse);
        Assert.True(r.S.Escalate(ShieldMode.Full));
        Assert.False(r.S.UserMovedMouse); // the cursor was theirs until now: it goes back to where it is
        Assert.Equal(Swallow, r.Mouse(MouseMove));
        Assert.False(r.S.UserMovedMouse);
        Assert.False(r.S.Escalate(ShieldMode.Full)); // already
        Assert.False(r.S.Escalate(ShieldMode.Keys)); // never down
        Assert.Equal(Swallow, r.Mouse(MouseMove));
        r.S.End();
        Assert.False(r.S.Escalate(ShieldMode.Full)); // no shield
    }

    [Theory]
    [InlineData(true, false, ShieldMode.KeysAndButtons)]
    [InlineData(true, true, ShieldMode.Full)] // focus follows the mouse: a live cursor would activate windows
    [InlineData(false, false, ShieldMode.Full)]
    [InlineData(false, true, ShieldMode.Full)]
    public void BurstModes(bool keyboard, bool tracking, ShieldMode mode) => Assert.Equal(mode, ShieldState.ForBurst(keyboard, tracking));

    // ---- Heartbeat and cap --------------------------------------------------------------------------------

    [Fact]
    public void HeartbeatExtendsByTheLease()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Now += 2000;
        Assert.Equal(3000, r.S.Heartbeat());
        r.Now += 2999;
        Assert.Equal(Hold, r.Key(A, true)); // 4999 ms in: the original lease would have expired
        r.Now += 1;
        Assert.Equal(Pass, r.Key(B, true));
    }

    [Fact]
    public void HeartbeatsNeverPassTheHardCap()
    {
        var r = new ShieldRig();
        long start = r.Now;
        r.S.Begin(3000);
        while (r.Now - start < 7900)
        {
            r.Now += 100;
            Assert.True(r.S.Heartbeat() <= ShieldState.HardCapMs - (r.Now - start));
        }
        Assert.Equal(100, r.S.Heartbeat());
        r.Now += 60;
        Assert.True(r.S.Heartbeat() < ShieldState.AbortBelowMs); // the agent's next input step aborts here
        Assert.Equal(Hold, r.Key(A, true));
        r.Now = start + ShieldState.HardCapMs;
        Assert.Equal(0, r.S.Heartbeat());
        Assert.Equal(Pass, r.Key(B, true));
    }

    [Fact]
    public void LeaseLongerThanTheCapIsCapped()
    {
        var r = new ShieldRig();
        r.S.Begin(60_000);
        r.Now += ShieldState.HardCapMs - 1;
        Assert.Equal(Hold, r.Key(A, true));
        r.Now += 1;
        Assert.Equal(Pass, r.Key(B, true));
    }

    [Fact]
    public void AnExpiredShieldStaysExpired()
    {
        // The user's input has gone through live since: holding again mid-way would split their keystrokes.
        var r = new ShieldRig();
        r.S.Begin(1000);
        r.Now += 1500;
        Assert.Equal(0, r.S.Heartbeat());
        Assert.Equal(Pass, r.Key(A, true));
        Assert.Equal(0, r.S.Heartbeat());
    }

    [Fact]
    public void EscEndsItForTheHeartbeatToo()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        r.Key(Esc, true);
        Assert.Equal(0, r.S.Heartbeat());
    }

    [Fact]
    public void WithoutAShieldTheHeartbeatSaysUnlimited()
    {
        var r = new ShieldRig();
        Assert.Equal(long.MaxValue, r.S.Heartbeat());
        r.S.Begin(3000);
        r.S.End();
        Assert.Equal(long.MaxValue, r.S.Heartbeat());
    }

    // ---- Foreign injected input (UCA_SHIELD_FOREIGN) --------------------------------------------------------

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData(" ON ", true)]
    [InlineData("yes", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("off", false)]
    public void ForeignSwitch(string? value, bool on) => Assert.Equal(on, ShieldState.ForeignFromEnv(value));

    [Fact]
    public void ForeignOnHoldsUnmarkedInjectedInOrderWithPhysical()
    {
        long now = 1000;
        var s = new ShieldState(() => now) { HoldForeign = true };
        s.Begin(3000);
        Assert.Equal(Hold, s.OnKey(InputOrigin.ForeignInjected, KeyDown, A, 1, 0));
        Assert.Equal(Hold, s.OnKey(InputOrigin.Physical, KeyDown, B, 2, 0));
        Assert.Equal(Hold, s.OnKey(InputOrigin.ForeignInjected, KeyUp, A, 1, 0));
        Assert.Equal(Hold, s.OnMouse(InputOrigin.ForeignInjected, LButtonDown, 3, 4, 0));
        Assert.Equal(Swallow, s.OnMouse(InputOrigin.ForeignInjected, MouseMove, 3, 4, 0));
        Assert.Equal(Pass, s.OnKey(InputOrigin.UcaMarked, KeyDown, A, 1, 0)); // ours (and our replay) always passes
        Assert.Equal(Pass, s.OnMouse(InputOrigin.UcaMarked, LButtonDown, 3, 4, 0));
        var end = s.End();
        Assert.Equal([(KeyDown, A), (KeyDown, B), (KeyUp, A), (LButtonDown, 0u)], Keys(end.Held));
    }

    [Fact]
    public void ForeignOnClosesAForeignPressReleasedLive()
    {
        long now = 1000;
        var s = new ShieldState(() => now) { HoldForeign = true };
        s.Begin(1000);
        Assert.Equal(Hold, s.OnKey(InputOrigin.ForeignInjected, KeyDown, LCtrl, 5, 0));
        now += 1500;
        Assert.Equal(Pass, s.OnKey(InputOrigin.ForeignInjected, KeyUp, LCtrl, 5, 0));
        var end = s.End();
        Assert.Equal([(KeyDown, LCtrl), (KeyUp, LCtrl)], Keys(end.Held));
        Assert.Equal(1, end.Synthesized);
    }

    [Fact]
    public void ForeignOffLetsItThroughAsBefore()
    {
        var r = new ShieldRig();
        r.S.Begin(3000);
        Assert.Equal(Pass, r.Key(A, true, InputOrigin.ForeignInjected));
        Assert.Equal(Pass, r.Mouse(LButtonDown, o: InputOrigin.ForeignInjected));
        Assert.Empty(r.S.End().Held);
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
