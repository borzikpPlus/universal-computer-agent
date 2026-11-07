using Uca.Core;
using static Uca.Core.InputMsg;

namespace Uca.Core.Tests;

public class PresenceTests
{
    static readonly PresenceFacts Quiet = new(IdleMs: 5000, Held: null, ElevatedForeground: false, OnInputDesktop: true, InputHelper: null);

    [Fact]
    public void AQuietUserIsAdmitted() => Assert.Equal(Admission.Admit, Presence.Decide(Quiet).Admission);

    [Fact]
    public void AnActiveUserIsWaitedFor()
    {
        var v = Presence.Decide(Quiet with { IdleMs = 200 });
        Assert.Equal((Admission.Wait, ErrorCodes.UserActive), (v.Admission, v.Code));
        Assert.Equal(Admission.Admit, Presence.Decide(Quiet with { IdleMs = Presence.IdleBeforeBurstMs }).Admission);
    }

    [Fact]
    public void AHeldButtonBlocksEvenWhenIdle()
    {
        var v = Presence.Decide(Quiet with { Held = "the left mouse button" });
        Assert.Equal(Admission.Wait, v.Admission);
        Assert.Contains("left mouse button", v.Reason);
    }

    [Fact]
    public void AnElevatedForegroundCountsAsAnActiveUser()
    {
        // The hooks see nothing typed into it, so an hour of "idle" proves nothing.
        var v = Presence.Decide(Quiet with { ElevatedForeground = true, IdleMs = 3_600_000 });
        Assert.Equal((Admission.Wait, ErrorCodes.UserActive), (v.Admission, v.Code));
        Assert.Contains("administrator", v.Reason);
    }

    [Theory]
    [InlineData(UserNotification.Busy)]
    [InlineData(UserNotification.D3DFullScreen)]
    [InlineData(UserNotification.Presentation)]
    public void AFullScreenGameVideoOrSlideshowRefusesBursts(UserNotification n)
    {
        var v = Presence.Decide(Quiet with { Notification = n, IdleMs = 3_600_000 });
        Assert.Equal((Admission.Refuse, ErrorCodes.UserBusy), (v.Admission, v.Code));
        Assert.Contains("Background", v.Reason);
    }

    [Theory]
    [InlineData(UserNotification.AcceptsNotifications)]
    [InlineData(UserNotification.QuietTime)]
    [InlineData(UserNotification.App)]
    [InlineData(UserNotification.Unknown)]
    public void OrdinaryNotificationStatesAdmit(UserNotification n) =>
        Assert.Equal(Admission.Admit, Presence.Decide(Quiet with { Notification = n }).Admission);

    [Fact]
    public void AScreenSaverIsWaitedFor()
    {
        var v = Presence.Decide(Quiet with { Notification = UserNotification.NotPresent });
        Assert.Equal((Admission.Wait, ErrorCodes.UserActive), (v.Admission, v.Code));
    }

    [Fact]
    public void ALockedOrSecureDesktopIsWaitedFor()
    {
        var v = Presence.Decide(Quiet with { OnInputDesktop = false });
        Assert.Equal(Admission.Wait, v.Admission);
        Assert.Contains("locked", v.Reason);
    }

    [Theory]
    [InlineData("on-screen keyboard")]
    [InlineData("IME candidate window")]
    public void AVisibleInputHelperRefusesWithUserBusy(string helper)
    {
        var v = Presence.Decide(Quiet with { InputHelper = helper });
        Assert.Equal((Admission.Refuse, ErrorCodes.UserBusy), (v.Admission, v.Code));
        Assert.Contains(helper, v.Reason);
    }

    [Fact]
    public void RefusalOutranksWaiting()
    {
        var v = Presence.Decide(Quiet with { InputHelper = "touch keyboard", IdleMs = 0, Held = "Ctrl" });
        Assert.Equal(Admission.Refuse, v.Admission);
    }

    [Theory]
    [InlineData(InputOrigin.Physical, false, InputActivity.User)]
    [InlineData(InputOrigin.Physical, true, InputActivity.User)]
    [InlineData(InputOrigin.UcaMarked, false, InputActivity.None)] // UCA's own input and its replay of held input
    [InlineData(InputOrigin.UcaMarked, true, InputActivity.None)]
    [InlineData(InputOrigin.ForeignInjected, false, InputActivity.User)] // on-screen keyboard, voice typing, remote tools
    [InlineData(InputOrigin.ForeignInjected, true, InputActivity.Unattributed)] // UCA's own UIA/MSAA proxies may cause it
    public void AttributionOfHookEvents(InputOrigin origin, bool inPatternCall, InputActivity expected) =>
        Assert.Equal(expected, Presence.Attribute(origin, inPatternCall));

    [Theory]
    [InlineData("OSKMainClass", "osk", "on-screen keyboard")]
    [InlineData("IPTip_Main_Window", "tabtip", "touch keyboard")]
    [InlineData("Windows.UI.Core.CoreWindow", "textinputhost", "touch keyboard or voice typing")]
    [InlineData("Microsoft.IME.UIManager.CandidateWindow.Host", "textinputhost", "touch keyboard or voice typing")]
    [InlineData("Microsoft.IME.UIManager.CandidateWindow.Host", "notepad", "IME candidate window")]
    [InlineData("Candidate", "ctfmon", "IME candidate window")]
    [InlineData("Notepad", "notepad", null)]
    [InlineData("CandidateList", "myapp", null)] // an app's own list named "Candidate…" is not an IME
    public void InputHelpers(string cls, string app, string? expected) => Assert.Equal(expected, Presence.InputHelperName(cls, app));

    [Theory]
    [InlineData(5_000, 4_000, 5_000, 0, 5_000)]       // the hooks saw the latest: theirs
    [InlineData(5_000, 9_000, 5_000, 0, 9_000)]       // the system took newer input no hook saw, UCA sent nothing (touchpad scrolling): the user's
    [InlineData(5_000, 9_000, 5_000, 8_900, 5_000)]   // newer, but within UCA's own injection slack: UCA's
    [InlineData(5_000, 9_000, 5_000, 8_700, 9_000)]   // past the slack: the user's again
    [InlineData(5_000, 9_000, 8_950, 0, 5_000)]       // the hooks saw an event then and judged it (filtered jitter, a proxy's injection): theirs stands
    [InlineData(-1_000_000, 9_000, -1_000_000, 0, 9_000)] // no hook event since the daemon started: the system knows better
    [InlineData(5_000, long.MinValue, 5_000, 0, 5_000)]   // GetLastInputInfo failed: never "input just now"
    public void TheUsersLastInputAlsoCountsWhatTheHooksMiss(long hooks, long system, long seen, long own, long expected) =>
        Assert.Equal(expected, Presence.UserLastInput(hooks, system, seen, own));
}

public class HeldInputsTests
{
    long _now = 10_000;
    HeldInputs New() => new(() => _now);
    const uint Ctrl = 0x11, Alt = 0x12, Del = 0x2E, A = 0x41;

    [Fact]
    public void AHeldButtonBlocksUntilReleased()
    {
        var h = New();
        h.OnButton(0, true);
        _now += 1000;
        Assert.Equal("the left mouse button", h.FirstHeld());
        h.OnButton(0, false);
        Assert.Null(h.FirstHeld());
    }

    [Fact]
    public void AStuckKeyFromCtrlAltDelExpires()
    {
        // The secure desktop takes the releases: the hooks never see them.
        var h = New();
        h.OnKey(Ctrl, true);
        h.OnKey(Alt, true);
        h.OnKey(Del, true);
        _now += 2000;
        Assert.Equal("Ctrl", h.FirstHeld());
        _now += HeldInputs.ExpireMs;
        Assert.Null(h.FirstHeld());
        // The user is back and moves the mouse: what went stale stays gone.
        h.OnEvent();
        h.OnKey(A, true);
        h.OnKey(A, false);
        Assert.Null(h.FirstHeld());
    }

    [Fact]
    public void AModifierHeldWhileTheUserKeepsTypingStaysHeld()
    {
        // Only the last pressed key auto-repeats: Ctrl held for a while is kept alive by the user's other input.
        var h = New();
        h.OnKey(Ctrl, true);
        for (int i = 0; i < 10; i++)
        {
            _now += 1500;
            h.OnKey(A, true);
            h.OnKey(A, false);
        }
        Assert.Equal("Ctrl", h.FirstHeld());
        h.OnKey(Ctrl, false);
        Assert.Null(h.FirstHeld());
    }

    [Fact]
    public void AButtonHeldDuringADragStaysHeldWhileTheMouseMoves()
    {
        var h = New();
        h.OnButton(1, true);
        for (int i = 0; i < 8; i++) { _now += 1000; h.OnEvent(); }
        Assert.Equal("the right mouse button", h.FirstHeld());
    }

    [Fact]
    public void ReconcileDropsWhatTheSystemSaysIsUp()
    {
        var h = New();
        h.OnKey(Ctrl, true);
        h.OnButton(0, true);
        h.Reconcile(vk => vk == Ctrl, swapped: false);
        Assert.Equal("Ctrl", h.FirstHeld());
        h.Reconcile(_ => false, swapped: false);
        Assert.Null(h.FirstHeld());
    }

    [Fact]
    public void ReconcileReadsPhysicalButtonsWhenSwapped()
    {
        // Left-handed setup: the logical left button is the physical right one (VK_RBUTTON).
        var h = New();
        h.OnButton(0, true);
        h.Reconcile(vk => vk == 0x02, swapped: true);
        Assert.Equal("the left mouse button", h.FirstHeld());
        Assert.Equal(0x01, HeldInputs.ButtonVk(1, swapped: true));
        Assert.Equal(0x05, HeldInputs.ButtonVk(3, swapped: false));
        Assert.Equal(0x06, HeldInputs.ButtonVk(4, swapped: true));
    }

    [Fact]
    public void ResetForgetsEverything()
    {
        var h = New();
        h.OnKey(Ctrl, true);
        h.OnButton(4, true);
        h.Reset();
        Assert.Null(h.FirstHeld());
        h.OnKey(Ctrl, false); // a release after the reset must not drive the count negative
        h.OnKey(A, true);
        Assert.Equal("key 0x41", h.FirstHeld());
    }

    [Fact]
    public void FuzzNothingIsEverHeldAfterSilenceAndAllReleasedMeansNothingHeld()
    {
        var rng = new Random(1313);
        for (int run = 0; run < 300; run++)
        {
            var h = New();
            var down = new HashSet<int>();
            for (int i = 0; i < 60; i++)
            {
                _now += rng.Next(0, 2500);
                int what = rng.Next(4);
                if (what == 0) h.OnEvent();
                else if (what == 1) { int b = rng.Next(ShieldState.Buttons); bool d = rng.Next(2) == 0; h.OnButton(b, d); if (d) down.Add(1000 + b); else down.Remove(1000 + b); }
                else { int vk = rng.Next(1, 256); bool d = rng.Next(2) == 0; h.OnKey((uint)vk, d); if (d) down.Add(vk); else down.Remove(vk); }
                if (down.Count == 0) Assert.Null(h.FirstHeld());
            }
            _now += HeldInputs.ExpireMs + 1;
            Assert.Null(h.FirstHeld());
        }
    }
}

public class UserFocusTrackerTests
{
    long _now = 100_000;
    UserFocusTracker New(long user = 1) { var t = new UserFocusTracker(() => _now); t.Reset(user); return t; }
    const long UserWin = 1, Target = 2, Other = 3, Taskbar = 9;
    const int UserPid = 10, TargetPid = 20, OtherPid = 30;

    [Fact]
    public void AltTabUpdatesTheUserWindow()
    {
        var t = New();
        t.NoteActed(TargetPid); // even UCA's own target, when the user switches to it
        _now += 100;
        t.OnKey(0x12, true);
        t.OnKey(0x09, true);
        t.OnKey(0x09, false);
        _now += 700;
        t.OnKey(0x12, false);
        _now += 50; // the switcher's pick comes to the front as Alt goes up
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Target, TargetPid));
        Assert.Equal(Target, t.UserWindow);
    }

    [Fact]
    public void AltTabPicksAsAltGoesUp()
    {
        var t = New();
        t.OnKey(0xA4, true);
        t.OnKey(0x09, true);
        _now += 4000; // browsing the switcher a while
        t.OnKey(0xA4, false);
        _now += 300;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Other, OtherPid));
    }

    [Fact]
    public void ASelfActivatingTargetAfterTheUsersClickElsewhereIsNotAdopted()
    {
        var t = New();
        t.OnClick(Other, shell: false);
        Assert.Equal(FocusAdoption.Click, t.OnForeground(Other, OtherPid));
        t.NoteActed(TargetPid);
        _now += 200; // the target activates itself a moment after UCA's Invoke, right after the user's click
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        Assert.Equal(Other, t.UserWindow);
        // The user keeps typing in what they think is their window: still not the target's.
        t.OnKey(0x41, true);
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void TheUsersClickInTheTargetAdoptsIt()
    {
        var t = New();
        t.NoteActed(TargetPid);
        t.OnClick(Target, shell: false);
        Assert.Equal(FocusAdoption.Click, t.OnForeground(Target, TargetPid));
        Assert.Equal(Target, t.UserWindow);
    }

    [Fact]
    public void AClickIntoAWindowThatCameUpFirstAdoptsIt()
    {
        var t = New();
        t.NoteActed(TargetPid);
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        _now += 500;
        t.OnClick(Target, shell: false);
        Assert.Equal(Target, t.UserWindow);
    }

    [Fact]
    public void ActedProcessIsNotAdoptedByTimingButOthersAre()
    {
        var t = New();
        t.NoteActed(TargetPid);
        t.OnKey(0x0D, true); // the user pressed Enter in their own window just now
        _now += 300;
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        Assert.Equal(FocusAdoption.Timing, t.OnForeground(Other, OtherPid)); // their Enter opened a window
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void ActedLongerAgoThanTheWindowIsAdoptedByTimingAgain()
    {
        var t = New();
        t.NoteActed(TargetPid);
        _now += UserFocusTracker.ActedMs + 1;
        t.OnKey(0x4E, true);
        Assert.Equal(FocusAdoption.Timing, t.OnForeground(Target, TargetPid));
    }

    [Fact]
    public void AWindowThatPopsUpWithoutAnyUserInputIsNotAdoptedUntilTheyTypeIntoIt()
    {
        var t = New();
        _now += 5000;
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Other, OtherPid));
        Assert.Equal(UserWin, t.UserWindow);
        t.OnKey(0x41, true);
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void WinKeyAndTaskbarClicksAreSwitchGestures()
    {
        var t = New();
        t.NoteActed(TargetPid);
        _now += 100; // the user's gesture comes after UCA acted, and the switch right after it
        t.OnKey(0x5B, true);
        t.OnKey(0x5B, false);
        _now += 200;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Target, TargetPid));

        var t2 = New();
        t2.NoteActed(TargetPid);
        _now += 5000;
        t2.OnClick(Taskbar, shell: true);
        _now += 400;
        Assert.Equal(FocusAdoption.Switch, t2.OnForeground(Target, TargetPid));
        Assert.True(UserFocusTracker.IsShellSurface("Shell_TrayWnd"));
        Assert.True(UserFocusTracker.IsShellSurface("Shell_SecondaryTrayWnd"));
        Assert.False(UserFocusTracker.IsShellSurface("Notepad"));
    }

    [Fact]
    public void AGestureLongAgoDoesNotCount()
    {
        var t = New();
        t.NoteActed(TargetPid);
        t.OnKey(0x5B, true);
        t.OnKey(0x5B, false);
        _now += UserFocusTracker.SwitchMs + 1;
        t.NoteActed(TargetPid);
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
    }

    [Fact]
    public void AnOldClickInAWindowDoesNotAdoptItAfterTheUserMovedOn()
    {
        var t = New();
        t.OnClick(Target, shell: false);
        t.OnForeground(Target, TargetPid);
        t.OnKey(0x12, true); t.OnKey(0x09, true); t.OnKey(0x12, false);
        t.OnForeground(Other, OtherPid); // Alt+Tab elsewhere
        _now += 10_000;
        t.NoteActed(TargetPid);
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void FuzzAnActedProcessIsNeverAdoptedWithoutClickOrGesture()
    {
        // Random user events (typing, clicks in their own windows, no switch gestures) interleaved with UCA acting on
        // the target and the target activating itself: the target is never adopted while UCA acted on it within
        // ActedMs (later, a user typing into it while it sits in front has chosen it).
        var rng = new Random(1314);
        for (int run = 0; run < 300; run++)
        {
            var t = New();
            long acted = long.MinValue / 2;
            for (int i = 0; i < 80; i++)
            {
                _now += rng.Next(0, 800);
                switch (rng.Next(5))
                {
                    case 0: t.OnKey((uint)rng.Next(0x41, 0x5A), rng.Next(2) == 0); break;
                    case 1: { long w = rng.Next(2) == 0 ? UserWin : Other; t.OnClick(w, shell: false); t.OnForeground(w, w == UserWin ? UserPid : OtherPid); break; }
                    case 2: t.NoteActed(TargetPid); acted = _now; break;
                    case 3: t.NoteActed(TargetPid); acted = _now; _now += rng.Next(0, 500); t.OnForeground(Target, TargetPid); break;
                    default: t.OnForeground(rng.Next(2) == 0 ? UserWin : Other, rng.Next(2) == 0 ? UserPid : OtherPid); break;
                }
                if (t.UserWindow == Target) Assert.True(_now - acted > UserFocusTracker.ActedMs, $"run {run} step {i}");
            }
        }
    }
}

public class UserFocusSwitchTests
{
    long _now = 100_000;
    UserFocusTracker New(long user = 1) { var t = new UserFocusTracker(() => _now); t.Reset(user); return t; }
    const long UserWin = 1, Target = 2, Other = 3, Third = 4, Taskbar = 9;
    const int TargetPid = 20, OtherPid = 30, ThirdPid = 40, ShellPid = 90;

    void AltTab(UserFocusTracker t, int holdMs)
    {
        t.OnKey(0x12, true);
        t.OnKey(0x09, true);
        t.OnKey(0x09, false);
        _now += holdMs;
        t.OnKey(0x12, false);
    }

    [Fact]
    public void UcasTargetComingUpAMomentAfterTheUsersAltTabIsNotAdopted()
    {
        // The user Alt+Tabs to Telegram and stops; UCA's queued burst activates its target about a second later.
        var t = New();
        t.NoteActed(TargetPid);
        _now += 200;
        AltTab(t, 300);
        _now += 30;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Other, OtherPid));
        _now += 1150;
        t.BurstBegin();
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        t.BurstEnd();
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void ASwitchAwayRightAfterAGiveBackIsAFocusFight()
    {
        var t = New();
        t.NoteGiveBack(UserWin);
        _now += 500;
        AltTab(t, 200);
        _now += 30;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Other, OtherPid));
        _now += 100;
        t.OnClick(Third, shell: false);
        t.OnForeground(Third, ThirdPid); // a second switch after the same give-back counts once
        Assert.Equal(1, t.TakeFights());
        Assert.Equal(0, t.TakeFights()); // taken

        // Later than FightMs, or back to the window UCA gave back: no fight.
        t.NoteGiveBack(Third);
        _now += UserFocusTracker.FightMs + 1;
        t.OnClick(Other, shell: false);
        t.OnForeground(Other, OtherPid);
        t.NoteGiveBack(Other);
        _now += 100;
        t.OnClick(Other, shell: false);
        Assert.Equal(0, t.TakeFights());
    }

    [Fact]
    public void OneGestureSwitchesOnce()
    {
        // A staging window and the pick right after it are both adopted; a window popping up later is not.
        var t = New();
        AltTab(t, 1000); // long enough that the Tab press is no Timing evidence either
        _now += 20;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Taskbar, ShellPid));
        _now += 40;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Other, OtherPid));
        _now += UserFocusTracker.FollowMs + 1;
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Third, ThirdPid));
        Assert.Equal(Other, t.UserWindow);
    }

    [Fact]
    public void AWinComboDoesNotSwitchAgainAsWinGoesUp()
    {
        var t = New();
        t.OnKey(0x5B, true);
        t.OnKey(0x31, true); // Win+1
        t.OnKey(0x31, false);
        _now += 1400;
        t.OnKey(0x5B, false);
        _now += 200;
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Other, OtherPid));
        // A lone Win opens Start as it goes up: that is a switch.
        t.OnKey(0x5B, true);
        _now += 100;
        t.OnKey(0x5B, false);
        _now += 100;
        Assert.Equal(FocusAdoption.Switch, t.OnForeground(Third, ThirdPid));
    }

    [Fact]
    public void ASwitchIsActivityForTheBurstsIdleWait()
    {
        var t = New();
        t.OnKey(0x12, true);
        t.OnKey(0x09, true);
        _now += 2000;
        t.OnKey(0x12, false);
        Assert.Equal(_now, t.LastSwitchTick);
    }

    [Fact]
    public void TheBurstsTargetStaysActedOnForTheWholeBurst()
    {
        // NoteActed long before the burst (the idle wait), a burst past ActedMs: the user's live keys never adopt it.
        var t = New();
        t.NoteActed(TargetPid);
        _now += 60_000;
        t.BurstBegin();
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid));
        _now += 7000;
        t.OnKey(0x41, true);
        Assert.Equal(UserWin, t.UserWindow);
        t.BurstEnd();
        _now += UserFocusTracker.ActedMs;
        t.OnKey(0x41, true);
        Assert.Equal(UserWin, t.UserWindow);
        _now += 1; // long after UCA acted, typing into what sits in front is a choice
        t.OnKey(0x41, true);
        Assert.Equal(Target, t.UserWindow);
    }

    [Fact]
    public void FuzzUcasTargetIsNeverAdoptedThroughTheUsersSwitchGestures()
    {
        // Random typing and switch gestures (Alt+Tab, Win, Win+number, taskbar) to other windows, interleaved with UCA
        // bursts that wait for the user to be idle, then activate their target, with the user's keys going through
        // live mid-burst: the target is never adopted within ActedMs of a burst or of UCA acting on it.
        var rng = new Random(1315);
        for (int run = 0; run < 300; run++)
        {
            var t = New();
            long acted = long.MinValue / 2, lastInput = long.MinValue / 2;
            void Key(uint vk, bool down) { t.OnKey(vk, down); if (down) lastInput = _now; }
            void Check(int i) { if (t.UserWindow == Target) Assert.True(_now - acted > UserFocusTracker.ActedMs, $"run {run} step {i}"); }
            for (int i = 0; i < 60; i++)
            {
                _now += rng.Next(0, 800);
                long w = rng.Next(2) == 0 ? Other : Third;
                int pid = w == Other ? OtherPid : ThirdPid;
                switch (rng.Next(6))
                {
                    case 0: Key((uint)rng.Next(0x41, 0x5A), rng.Next(2) == 0); break;
                    case 1:
                        Key(0x12, true); Key(0x09, true); Key(0x09, false);
                        _now += rng.Next(0, 1500);
                        Key(0x12, false);
                        _now += rng.Next(0, 200);
                        t.OnForeground(w, pid);
                        break;
                    case 2:
                        Key(0x5B, true);
                        if (rng.Next(2) == 0) { Key(0x31, true); Key(0x31, false); }
                        _now += rng.Next(0, 400);
                        Key(0x5B, false);
                        _now += rng.Next(0, 200);
                        t.OnForeground(w, pid);
                        break;
                    case 3:
                        t.OnClick(Taskbar, shell: true); lastInput = _now;
                        t.OnForeground(Taskbar, ShellPid);
                        _now += rng.Next(0, 200);
                        t.OnForeground(w, pid);
                        break;
                    case 4:
                    {
                        t.NoteActed(TargetPid);
                        acted = _now;
                        // Admission: a quiet second since the user's last key, click or switch.
                        _now = Math.Max(_now, Math.Max(lastInput, t.LastSwitchTick) + 1000) + rng.Next(0, 300);
                        t.BurstBegin();
                        acted = _now;
                        long end = _now + rng.Next(0, 8000);
                        t.OnForeground(Target, TargetPid);
                        Check(i);
                        while ((_now += rng.Next(0, 2500)) < end)
                        {
                            Key((uint)rng.Next(0x41, 0x5A), true); // the lease ran out: their keys go through live
                            acted = _now;
                            Check(i);
                        }
                        t.BurstEnd();
                        acted = _now;
                        break;
                    }
                    default: t.OnForeground(w, pid); break;
                }
                Check(i);
            }
        }
    }

    // ---- Focus guard (P2.T5) ----

    /// <summary>A burst on the target ended a moment ago, the user's window was given back.</summary>
    UserFocusTracker AfterBurst()
    {
        var t = New();
        t.NoteActed(TargetPid);
        t.BurstBegin();
        _now += 400;
        t.BurstEnd();
        return t;
    }

    [Fact]
    public void ALateDialogOfTheTargetIsAStealWhileTheUserTypes()
    {
        var t = AfterBurst();
        _now += 600;
        t.OnKey(0x41, true); // typing in their own window
        t.OnKey(0x41, false);
        _now += 50;
        Assert.Equal(FocusAdoption.NotAdopted, t.OnForeground(Target, TargetPid)); // Save As opens 650 ms late
        Assert.True(t.Stolen(Target, TargetPid));
        Assert.Equal(UserWin, t.UserWindow);
    }

    [Fact]
    public void NoStealDuringABurstOrLongAfterIt()
    {
        var t = New();
        t.NoteActed(TargetPid);
        t.BurstBegin();
        _now += 300;
        Assert.False(t.Stolen(Target, TargetPid)); // the burst gives the focus back itself
        t.BurstEnd();
        _now += UserFocusTracker.ActedMs + 1;
        Assert.False(t.Stolen(Target, TargetPid));
    }

    [Fact]
    public void NoStealForAProcessUcaDidNotActOnOrForTheUsersWindow()
    {
        var t = AfterBurst();
        _now += 500;
        Assert.False(t.Stolen(Other, OtherPid));
        Assert.False(t.Stolen(UserWin, TargetPid));
        Assert.False(t.Stolen(0, TargetPid));
    }

    [Theory]
    [InlineData(0x0D, false)] // Enter on a link
    [InlineData(0x74, false)] // F5
    [InlineData(0x54, true)]  // Ctrl+T
    public void AUserCommandJustBeforeIsTheirs(uint vk, bool ctrl)
    {
        var t = AfterBurst();
        _now += 300;
        if (ctrl) t.OnKey(0x11, true);
        t.OnKey(vk, true);
        t.OnKey(vk, false);
        if (ctrl) t.OnKey(0x11, false);
        _now += 200;
        Assert.False(t.Stolen(Target, TargetPid));
        _now += UserFocusTracker.TimingMs;
        Assert.True(t.Stolen(Target, TargetPid)); // a command long ago explains nothing
    }

    [Fact]
    public void ADialogOfTheTargetIsAStealEvenRightAfterTheUsersEnter()
    {
        var t = AfterBurst();
        _now += 300;
        t.OnKey(0x0D, true); // Enter in their own chat, another process
        t.OnKey(0x0D, false);
        _now += 100;
        Assert.False(t.Stolen(Target, TargetPid));
        Assert.True(t.Stolen(Target, TargetPid, ownDialog: true));
    }

    [Fact]
    public void ModifiersLostOnTheSecureDesktopDoNotTurnTypingIntoCommands()
    {
        var t = AfterBurst();
        t.OnKey(0x5B, true); // Win+L: the release happens on the lock screen
        t.OnKey(0x4C, true);
        t.ResetModifiers();  // EVENT_SYSTEM_DESKTOPSWITCH
        _now += UserFocusTracker.TimingMs + 1;
        t.NoteActed(TargetPid);
        t.OnKey(0x41, true); // plain typing after unlock
        _now += 100;
        Assert.True(t.Stolen(Target, TargetPid));
    }

    [Fact]
    public void AClickJustBeforeIsTheirsAndALoneModifierIsNot()
    {
        var t = AfterBurst();
        _now += 300;
        t.OnClick(UserWin, shell: false);
        _now += 200;
        Assert.False(t.Stolen(Target, TargetPid));

        var t2 = AfterBurst();
        _now += 300;
        t2.OnKey(0x10, true); // Shift for a capital letter
        t2.OnKey(0x11, true); // a lone Ctrl
        t2.OnKey(0x11, false);
        t2.OnKey(0x10, false);
        _now += 100;
        Assert.True(t2.Stolen(Target, TargetPid));
    }
}

public class ShieldXButtonTests
{
    [Fact]
    public void XButtonsAreTrackedAndReleased()
    {
        long now = 1000;
        var s = new ShieldState(() => now);
        Assert.Equal((3, true), ShieldState.ButtonOf(XButtonDown, 1u << 16));
        Assert.Equal((4, false), ShieldState.ButtonOf(XButtonUp, 2u << 16));
        Assert.Equal(-1, ShieldState.ButtonOf(XButtonDown, 0).Button);
        s.Begin(1000);
        Assert.Equal(ShieldDecision.Hold, s.OnMouse(InputOrigin.Physical, XButtonDown, 5, 6, 2u << 16));
        now += 2000; // the shield expired: the release goes through live
        Assert.Equal(ShieldDecision.Pass, s.OnMouse(InputOrigin.Physical, XButtonUp, 5, 6, 2u << 16));
        var r = s.End();
        Assert.Equal(1, r.Synthesized);
        var up = r.Held[^1];
        Assert.True(up.IsRelease);
        Assert.Equal((XButtonUp, 2u << 16), (up.Msg, up.MouseData)); // the right side button, so replay presses nothing stuck
    }
}
