using System.Text.Json;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// Working alongside the user. Most actions run in the background (UI Automation patterns, DOM) and never touch the
/// real cursor, keyboard or focus. The few that need them run as a short "burst": wait for a pause in the user's
/// activity, hold their input back (shield), act, put their window and cursor back, replay what they typed.
/// Keyboard-only bursts are invisible: the user's window is pinned on top while the target takes focus behind it.
/// </summary>
public sealed partial class Agent
{
    nint _pinned; // the user's window held on top during a keyboard burst
    (int X, int Y) _cursorBack; // where the burst puts the cursor back: the user's, as it was when it became ours
    ShieldMode _burstMode; // the running burst's shield, escalated by BeforeMouse (for the disturbance ledger)
    nint _userWindow; // foreground when the current act/run began
    long _actionStart;
    /// <summary>The user pressed Esc during a burst of the current act/run: the rest of a plan must not run.</summary>
    volatile bool _userStopped;

    /// <summary>Called when an act/run begins (under the lease); end=true when it is over.</summary>
    void NoteUserWindow(bool end = false)
    {
        _userWindow = end ? 0 : NotOwn(WindowService.Foreground());
        _actionStart = Environment.TickCount64;
    }

    /// <summary>
    /// The window to give back: the user's own as the hooks judged it (<see cref="UserFocusTracker"/>), so a target
    /// that activated itself along the way (some apps do on SetValue/Invoke) is never mistaken for the user's. When
    /// that window is gone, hidden or minimized: the one in front when the action began, unless a physical click
    /// since then means the user picked a window themselves.
    /// </summary>
    nint UserWindow()
    {
        var tracked = NotOwn((nint)Ui.Focus.UserWindow);
        if (tracked != 0 && Windows.Describe(tracked) is { } w && !w.Has(WindowFlags.Minimized) && !w.Has(WindowFlags.OtherDesktop)
            && WindowService.IsVisible(tracked))
            return tracked;
        // A minimized window is nobody's working window (it may still be "active" after being minimized in front).
        if (_userWindow != 0 && Monitor.LastClickTick <= _actionStart && Windows.Describe(_userWindow) is { } uw && !uw.Has(WindowFlags.Minimized))
            return _userWindow;
        var fg = NotOwn(WindowService.Foreground());
        return fg != 0 && !WindowService.IsMinimized(fg) ? fg : 0;
    }

    /// <summary>UCA's own windows are never the user's: 0 instead.</summary>
    static nint NotOwn(nint h) => WindowService.IsOwn(h) ? 0 : h;

    /// <summary>
    /// Hands the foreground back to the user's window and keeps it there until it has stayed put for 200 ms (and at
    /// least minMs passed): windows opened or activated by an action often grab focus again a moment later.
    /// </summary>
    /// <param name="stop">Checked before each step: true ends it at once (the user picked another window meanwhile).</param>
    void GiveBack(nint user, int minMs, Func<bool>? stop = null)
    {
        // A minimized window is never brought back up for this: activation would restore it on the user's screen.
        if (Windows.Describe(user) is not { } uw || uw.Has(WindowFlags.Minimized)) return;
        long start = Environment.TickCount64;
        try { GiveBackLoop(user, minMs, stop); }
        finally
        {
            bool back = WindowService.Foreground() == user;
            Dist().NoteGiveBack(Environment.TickCount64 - start, back);
            if (back) Ui.Focus.NoteGiveBack(user); // a switch away from it right after is a focus fight
        }
    }

    void GiveBackLoop(nint user, int minMs, Func<bool>? stop)
    {
        long now = Environment.TickCount64, minUntil = now + minMs, giveUp = now + 1500, stableSince = 0;
        while ((now = Environment.TickCount64) < giveUp && stop?.Invoke() != true)
        {
            if (WindowService.Foreground() != user)
            {
                stableSince = 0;
                try { Windows.Activate(user, Input); }
                catch (UcaException) { /* the user's window may refuse focus; their input is replayed regardless */ }
            }
            else if (stableSince == 0) stableSince = now;
            else if (now >= minUntil && now - stableSince >= 200) return;
            Thread.Sleep(30);
        }
    }

    /// <summary>
    /// A background (pattern) action. Meant to leave the screen alone, but some providers activate their window while
    /// doing it (UIA SetValue on a Win32 edit does): the user's window stays pinned on top so nothing shows, their
    /// keys are held meanwhile, and their window gets the focus back.
    /// </summary>
    /// <param name="bounded">The call returns within a fixed time whatever the app does (Invoke's 1.5 s wait): only such a
    /// call may run inside a plan's open burst, where the target, not the user's window, has the focus.</param>
    T Quietly<T>(Func<T> body, bool bounded = false)
    {
        // Inside a burst (navigate's address bar) the shield, the pin and the give-back are the burst's: a second shield
        // would drop its held keys and end it early, a give-back would hand the user's window the burst's keys.
        if (_inBody > 0) return body();
        if (Plan.Current is not null)
        {
            // A bounded pattern call in the app the plan's burst is in runs inside it: a menu the step before opened stays
            // open for it (P2.T19). Any other is not this burst's: it wraps up first, and an Esc or a switch-off the user
            // made meanwhile stops here.
            if (Plan.TryJoin(_stepPid, mergeable: bounded, keyboard: true, PlanFacts()) != PlanBursts<BurstScope>.Join.No)
                return InBurstQuietly(body);
            if (_userStopped) throw new UcaException(ErrorCodes.PausedByUser, "the user pressed Esc; action not started. Wait for the user or ask them.");
            if (Ui.ControlDisabled)
                throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");
        }
        EnterFocus();
        try { return QuietlyCore(body); }
        finally
        {
            ExitFocus();
            Ui.RecheckSteal();
        }
    }

    T QuietlyCore<T>(Func<T> body)
    {
        var user = UserWindow();
        var trackedBefore = Ui.Focus.UserWindow;
        Dist().BeginBurst(BurstTier.Quiet);
        bool pinned = user != 0 && Pin(user);
        long shieldStart = Environment.TickCount64;
        Ui.ShieldBegin(3000, ShieldMode.Keys, ShieldKind.Guard);
        Ui.Focus.BurstBegin();
        Ui.PatternCallBegin();
        try { return body(); }
        finally
        {
            Ui.PatternCallEnd();
            // UIA/MSAA proxies inside the target inject unmarked input of their own: not the user, but not provably UCA either.
            if (Ui.TakeUnattributed() is var n and > 0) Journal.Write(new() { ["kind"] = "unattributed", ["events"] = n, ["during"] = "pattern" });
            // Some providers activate a moment after returning: watch briefly before letting the user's keys through.
            for (int i = 0; i < 4 && WindowService.Foreground() == user; i++) Thread.Sleep(20);
            // The mouse stays live here: a window the user picked meanwhile (the tracker adopted their click or switch)
            // is their choice, not the provider's grab. A click inside their own pinned window is not: focus goes back.
            if (user != 0 && WindowService.Foreground() != user && Ui.Focus.UserWindow == trackedBefore) GiveBack(user, 0);
            if (pinned) Unpin(user);
            // Invisible to the user and their Esc reaches their own app: it closes their popup, it does not stop UCA.
            try { EndShield(user, ShieldMode.Keys, shieldStart, honourEsc: false); }
            finally { Ui.Focus.BurstEnd(); }
        }
    }

    /// <summary>
    /// Replays what the user typed meanwhile, but only into their own window: if it could not be given back, their
    /// keystrokes (a password, a message ending in Enter) would land in the agent's target instead.
    /// </summary>
    void EndShield(nint user, ShieldMode mode, long since, bool honourEsc = true)
    {
        var r = Ui.ShieldEnd();
        long holdMs = Environment.TickCount64 - since;
        if (r.Aborted && honourEsc) _userStopped = true;
        var replay = ShieldState.ForReplay(r.Held, user == 0 || WindowService.Foreground() == user);
        Dist().NoteShield(mode, holdMs, r, replay);
        // The replay is marked as UCA's, so the hooks do not show it to the tracker: an Alt+Tab of the user's in it
        // must still count as their switch (noted before it happens).
        foreach (var e in replay)
            if (e.Keyboard) Ui.Focus.OnKey(e.Vk, !e.IsRelease);
        Input.Replay(replay);
    }

    void Quietly(Action body) => Quietly(() => { body(); return 0; });

    /// <summary>What an open burst wraps up at its end (<see cref="CloseBurst"/>): the window and state it gives back.</summary>
    sealed class BurstScope
    {
        public nint PrevFg;
        public long TrackedBefore, ShieldStart;
        public bool Restore;
        /// <summary>Plan steps that ran in it (the one that opened it included).</summary>
        public int Steps = 1;
    }

    PlanBursts<BurstScope>? _planBursts;
    /// <summary>P2.T19: the burst a plan keeps open across its steps in one app (see <see cref="PlanBursts{T}"/>).</summary>
    PlanBursts<BurstScope> Plan => _planBursts ??= new(CloseKept);
    /// <summary>Set by the plan for one act step: the next step, one that may join its burst (P2.T19).</summary>
    JsonElement? _keepForNext;
    Session? _keepSession;

    /// <summary>
    /// Whether the running step's burst stays open: the next step may join it and works in the same app, its window
    /// found from its ref (or the session's window) without any UI Automation call.
    /// </summary>
    bool KeepFor(int pid)
    {
        if (pid == 0 || _keepForNext is not { } next || _keepSession is not { } s) return false;
        try
        {
            nint h = PlanSteps.WindowOf(next) is { } wref ? Windows.HandleOf(wref) : s.LastWindow != 0 ? SessionWindowOrZero(s) : 0;
            return h != 0 && Windows.Describe(h)?.Pid == pid;
        }
        catch (UcaException) { return false; } // a ref that is gone: that step fails on its own, outside this burst
    }

    /// <summary>A background pattern call inside the plan's open burst: its shield, pin and give-back are the burst's.</summary>
    T InBurstQuietly<T>(Func<T> body)
    {
        if (Ledger.Value is { } c) c.Merged++;
        Plan.Current!.Steps++;
        _inBody++;
        Ui.PatternCallBegin();
        try { return body(); }
        finally
        {
            Ui.PatternCallEnd();
            if (Ui.TakeUnattributed() is var n and > 0) Journal.Write(new() { ["kind"] = "unattributed", ["events"] = n, ["during"] = "pattern" });
            _inBody--;
        }
    }
    /// <summary>A burst's body runs (its own or a joined step's): background actions in it are the burst's.</summary>
    int _inBody;
    /// <summary>The window and app the running act step works on (set by ActCore; 0 for browser tab actions): what a plan burst joins by.</summary>
    nint _stepWindow;
    int _stepPid;

    /// <summary>What the plan burst's decisions need now. The heartbeat (only with a burst open) also extends its shield.</summary>
    PlanBursts<BurstScope>.Facts PlanFacts() => new(Environment.TickCount64, Plan.Current is null ? 0 : Ui.ShieldHeartbeat(),
        UserChose: Plan.Current is { } b && Ui.Focus.UserWindow != b.TrackedBefore,
        Stop: Ui.ControlDisabled || _userStopped || _recheck is not null, Pinned: _pinned != 0, MouseHeld: _burstMode == ShieldMode.Full);

    /// <param name="peek">A read-only look at a covered window (journaled as a peek, not an action).</param>
    /// <param name="merge">Input on the step's window that may share a burst with the plan's next steps there (P2.T19).</param>
    async Task<T> ForegroundAsync<T>(Func<Task<T>> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false, bool peek = false, bool merge = false)
    {
        merge = merge && !keepFocus && !peek;
        if (Plan.TryJoin(_stepPid, merge, keyboard, PlanFacts()) is var join and not PlanBursts<BurstScope>.Join.No)
            return await InPlanBurst(join, body);
        var b = await OpenBurst(ct, keepFocus, shieldMs, waitIdleMs, keyboard, peek);
        bool kept = false;
        try
        {
            T result;
            _inBody++;
            try { result = await body(); }
            finally { _inBody--; }
            // The agent showed this window on purpose (window activate, focus, tab activate): the one to keep from now on.
            if (keepFocus && WindowService.Foreground() is var shown and not 0) Ui.Focus.Reset(shown);
            kept = merge && KeepFor(_stepPid) && Plan.Keep(b, _stepPid, merge, b.ShieldStart);
            return result;
        }
        finally { if (!kept) CloseBurst(b); }
    }

    /// <summary>
    /// The wrap-up of a burst plan steps shared: journaled on its own ("plan_burst"), since the steps' records were
    /// written while it was still open.
    /// </summary>
    void CloseKept(BurstScope b)
    {
        var c = Ledger.Value;
        var stepRecord = c?.Dist;
        var own = new DisturbanceRecord();
        if (c is not null) c.Dist = own;
        try { CloseBurst(b); }
        finally
        {
            if (c is not null)
            {
                c.Dist = stepRecord;
                var e = new Dictionary<string, object?> { ["kind"] = "plan_burst", ["steps"] = b.Steps };
                own.WriteTo(e);
                Journal.Write(e);
            }
        }
    }

    /// <summary>A plan step inside the burst an earlier step left open: no idle wait, no new shield, no give-back now.</summary>
    async Task<T> InPlanBurst<T>(PlanBursts<BurstScope>.Join join, Func<Task<T>> body)
    {
        if (join == PlanBursts<BurstScope>.Join.WithMouse) BeforeMouse(_stepWindow);
        Dist().Raise(_pinned != 0 ? BurstTier.Keys : BurstTier.Front); // bursts stays 0: this step opened none
        if (Ledger.Value is { } c) c.Merged++;
        Plan.Current!.Steps++;
        Input.BeginAction();
        bool keep = KeepFor(_stepPid);
        try
        {
            _inBody++;
            try { return await body(); }
            finally { _inBody--; }
        }
        catch
        {
            keep = false; // a failed step ends the burst: the next one starts from a fresh look
            throw;
        }
        finally { if (!keep) ClosePlan(null); } // stays open only for a next step that joins it
    }

    async Task<BurstScope> OpenBurst(CancellationToken ct, bool keepFocus, int shieldMs, int waitIdleMs, bool keyboard, bool peek)
    {
        var dist = Dist();
        long idleStart = Environment.TickCount64;
        // The focus guard stays out from here on (released after the replay below). One that was giving the user's window
        // back held their keys meanwhile: wait for them to pause again before taking the keyboard.
        try
        {
            do await WaitUserIdle(waitIdleMs, ct);
            while (!await EnterFocusAsync(ct));
        }
        finally { dist.IdleWaitMs += Environment.TickCount64 - idleStart; }
        var b = new BurstScope { Restore = !keepFocus }; // the user may be watching without touching anything: always give their window back
        try
        {
            // The wait above can take a while: the user may have switched control off (Ctrl+Alt+Esc) or pressed Esc meanwhile.
            if (Ui.ControlDisabled)
                throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");
            if (_userStopped) throw new UcaException(ErrorCodes.PausedByUser, "the user pressed Esc; action not started. Wait for the user or ask them.");
            // An approved act is re-checked here, after the idle wait and right before any input: the check ActCore made
            // before Perform is up to 90 s old by now (keep this order: _recheck).
            if (_recheck is { } recheck) await recheck();
            b.PrevFg = UserWindow();
            b.TrackedBefore = Ui.Focus.UserWindow;
            _cursorBack = InputService.Cursor();
            b.ShieldStart = Environment.TickCount64;
            // A keyboard burst leaves the cursor live (nothing of ours moves it), unless focus follows the mouse.
            // Esc in a burst stops UCA only: swallowed, so it reaches neither the target nor the user's window.
            _burstMode = ShieldState.ForBurst(keyboard, WindowService.ActiveWindowTracking());
        }
        catch
        {
            ExitFocus();
            throw;
        }
        Ui.ShieldBegin(shieldMs, _burstMode, ShieldKind.Burst);
        Ui.Focus.BurstBegin(); // the target activating itself at any point of the burst is never the user's choice
        Interlocked.Increment(ref _inBurst);
        Windows.TakeRestored(); // only what this burst restores goes back to the taskbar
        Windows.TakeRaised();   // ...and only what it brings up goes back to its place
        try
        {
            Input.BeginAction();
            _pinned = keyboard && b.Restore && b.PrevFg != 0 && Pin(b.PrevFg) ? b.PrevFg : 0;
            // Pinned, the target takes focus behind the user's window; unpinned, the user sees it come to the front.
            dist.BeginBurst(peek ? BurstTier.Peek : _pinned != 0 ? BurstTier.Keys : BurstTier.Front);
            if (Ledger.Value is { } c) c.Flips++;
        }
        catch
        {
            CloseBurst(b);
            throw;
        }
        return b;
    }

    /// <summary>A burst's wrap-up: the user's window, stack and cursor back, then their held input replayed into it.</summary>
    void CloseBurst(BurstScope b)
    {
        try
        {
            Ui.ShieldHeartbeat(); // the wrap-up below still needs the user's input held (within the cap)
            // Restored only if the user picked a window themselves meanwhile: a click or switch gesture that the
            // tracker adopted. A live click inside their own pinned window does not count, nor do keys of theirs
            // that went through live: those belong in their window, so it is given back.
            bool userChose = Ui.Focus.UserWindow != b.TrackedBefore;
            if (b.Restore && b.PrevFg != 0 && !userChose) GiveBack(b.PrevFg, 350);
        }
        finally
        {
            if (_pinned != 0) Unpin(_pinned); // after its focus is back, so it never drops below the target
            _pinned = 0;
            // A minimized window UCA restored only to type or click in goes back to the taskbar: never left open on
            // the user's screen. Not when the agent showed it on purpose, nor the window the user is in now.
            // Restored from minimized to act on: minimized again once the whole act or plan is done (after its effects
            // were read, and not between the steps of a plan). Shown on purpose (keepFocus): left open.
            var restored = Windows.TakeRestored();
            lock (_toMinimize)
            {
                foreach (var h in restored)
                    if (b.Restore) _toMinimize.Add(h);
                    else _toMinimize.Remove(h);
                // Shown on purpose: also when an earlier step of the plan restored it.
                if (!b.Restore) _toMinimize.Remove(WindowService.Foreground());
            }
            // A window brought up to act on goes back under the window it was under: the user's stack stays as it was
            // (also when there was no window of theirs to pin, the desktop in front). Never their window, nor the one
            // in front now.
            foreach (var (h, below) in Windows.TakeRaised())
                if (b.Restore && h != b.PrevFg && !WindowService.IsFrontOrOwnsFront(h)) WindowService.PutBack(h, below);
            // Their own cursor (moved live in a keyboard burst, or after the shield expired) stays where they put it.
            if (!Ui.ShieldUserMovedMouse)
            {
                InputService.SetCursor(_cursorBack);
                Dist().NoteCursor(InputService.Cursor() == _cursorBack);
            }
            try { EndShield(b.PrevFg, _burstMode, b.ShieldStart); }
            finally
            {
                Interlocked.Decrement(ref _inBurst);
                Ui.Focus.BurstEnd();
                ExitFocus();
                Ui.RecheckSteal();
            }
        }
    }

    readonly HashSet<nint> _toMinimize = [];

    /// <summary>
    /// End of an act or plan, after its effects were read: the windows its bursts restored from minimized go back to the
    /// taskbar, without taking the focus. Not while another act holds the lease (they wait for its end), not the window in
    /// front or owning it, nor one blocked by a modal dialog it opened (the dialog would vanish with it).
    /// </summary>
    void MinimizeRestored()
    {
        if (!_lease.Wait(0)) return;
        try
        {
            List<nint> list;
            lock (_toMinimize)
            {
                list = [.. _toMinimize];
                _toMinimize.Clear();
            }
            foreach (var h in list)
                if (!WindowService.IsFrontOrOwnsFront(h) && WindowService.IsEnabled(h)) WindowService.Reminimize(h);
        }
        finally { _lease.Release(); }
    }

    // ---- Focus guard: late steals after an action -----------------------------------------------------------------

    readonly Lock _focusLock = new();
    int _focusUsers;         // bursts and background actions running: they give the focus back themselves
    volatile bool _guarding; // the focus guard is handing the user's window back
    int _inBurst;            // a burst's body runs (acts are serialized by the lease)

    /// <summary>Longest wait for a running focus guard (its give-back caps at 1.5 s): a stuck one does not hold UCA up.</summary>
    const int FocusWaitMs = UiThread.GuardLeaseMs + 1000;

    /// <summary>A background action starts: the focus guard stays out, and one running finishes first.</summary>
    void EnterFocus()
    {
        lock (_focusLock) _focusUsers++;
        for (long until = Environment.TickCount64 + FocusWaitMs; _guarding && Environment.TickCount64 < until;) Thread.Sleep(10);
    }

    /// <summary>
    /// A burst starts: the focus guard stays out. False when it waited for a running one: it has left again then, and the
    /// caller waits for the user to pause (the guard held their keys) before trying again.
    /// </summary>
    async Task<bool> EnterFocusAsync(CancellationToken ct)
    {
        lock (_focusLock) _focusUsers++;
        bool waited = false;
        try
        {
            for (long until = Environment.TickCount64 + FocusWaitMs; _guarding; waited = true)
            {
                if (Environment.TickCount64 >= until) return true; // stuck: go on
                await Task.Delay(10, ct);
            }
        }
        catch
        {
            ExitFocus();
            throw;
        }
        if (waited) ExitFocus();
        return !waited;
    }

    void ExitFocus()
    {
        lock (_focusLock) _focusUsers--;
    }

    void OnFocusStolen(nint stealer, nint user, int gen) => _ = Task.Run(() => GuardFocus(stealer, user, gen));

    /// <summary>
    /// A window of a process UCA acted on came to the front by itself after the action (<see cref="UiThread.FocusStolen"/>;
    /// the user's keys are held since): give the user's window back, unless they pick another meanwhile, then replay
    /// their keys into it. A burst or background action starting meanwhile takes the guard's shield over instead: it gives
    /// the focus back and replays itself.
    /// </summary>
    void GuardFocus(nint stealer, nint user, int gen)
    {
        bool guarding = false;
        try
        {
            long start = Environment.TickCount64, until = start + UiThread.GuardLeaseMs;
            while (true)
            {
                lock (_focusLock)
                    if (_focusUsers == 0 && !_guarding) { _guarding = guarding = true; break; }
                if (!Ui.ShieldIsCurrent(gen)) return; // taken over
                if (Environment.TickCount64 > until) break; // a burst still winding up: end the hold below
                Thread.Sleep(10);
            }
            var app = Windows.Describe(stealer)?.App;
            // Never switch the user's virtual desktop or restore their minimized window for this.
            if (guarding && Windows.Describe(user) is { } w && !w.Has(WindowFlags.OtherDesktop) && !w.Has(WindowFlags.Minimized))
                GiveBack(user, 0, stop: () => Ui.Focus.UserWindow != user);
            if (Ui.ShieldEndIf(gen) is not { } r) return;
            bool back = WindowService.Foreground() == user;
            var replay = ShieldState.ForReplay(r.Held, back);
            foreach (var e in replay)
                if (e.Keyboard) Ui.Focus.OnKey(e.Vk, !e.IsRelease);
            Input.Replay(replay);
            Journal.Write(new()
            {
                ["kind"] = "focus_guard", ["app"] = app, ["back"] = back, ["ms"] = Environment.TickCount64 - start,
                ["held"] = r.Held.Count, ["replayed"] = replay.Count,
            });
        }
        catch (Exception ex) { Host.Log.Error(ex, "focus guard"); }
        finally { if (guarding) _guarding = false; }
    }

    Task<T> Foreground<T>(Func<T> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false, bool peek = false, bool merge = false) =>
        ForegroundAsync(() => Task.FromResult(body()), ct, keepFocus, shieldMs, waitIdleMs, keyboard, peek, merge);

    /// <summary>Real mouse input inside a keyboard burst: the target must really be in front under the cursor.</summary>
    void BeforeMouse(nint hwnd)
    {
        // The cursor becomes ours: the user's moves are held from here on, and it goes back to where they had it now.
        if (Ui.ShieldEscalate(ShieldMode.Full)) { _cursorBack = InputService.Cursor(); _burstMode = ShieldMode.Full; }
        if (_pinned == 0) return;
        Unpin(_pinned);
        _pinned = 0;
        Dist().Raise(BurstTier.Front);
        WindowService.Raise(hwnd);
    }

    /// <summary>
    /// Pins the user's window on top, noted in the burst record first so a crash cannot leave it TOPMOST. A window
    /// already topmost is the user's own choice: never pinned, so never unpinned either.
    /// </summary>
    bool Pin(nint h)
    {
        if (Windows.Describe(h) is not { } w || w.Has(WindowFlags.Topmost)) return false;
        Burst.Pin(h, w.Pid);
        if (Windows.PinOnTop(h, w)) return true;
        Burst.Unpin(h);
        return false;
    }

    void Unpin(nint h)
    {
        WindowService.Unpin(h);
        Burst.Unpin(h);
    }

    /// <summary>
    /// On daemon start: undoes what a crashed predecessor left behind (pinned window, keys down) and tells the user
    /// once if their clipboard was swapped for the agent's text, which cannot be brought back.
    /// </summary>
    public void RecoverBurst()
    {
        if (_burstFile is null) return;
        var left = BurstRecord.Load(_burstFile);
        if (left.IsEmpty) return;
        Host.Log.Write($"recovering after a crash mid-burst: {left.Serialize().ReplaceLineEndings("; ")}");
        ReleaseBurst(left, notify: true);
    }

    /// <summary>Unhandled exception: the process is going down, undo what can be undone while it still runs.</summary>
    public void AfterCrash() => ReleaseBurst(Burst.State, notify: false);

    /// <summary>
    /// Unpins and releases what the record names (judged by <see cref="BurstRecovery"/>). Without a tray to tell the
    /// user (shutdown, crash), the clipboard part stays recorded for the next start.
    /// </summary>
    void ReleaseBurst(BurstState s, bool notify)
    {
        if (s.IsEmpty) return;
        try
        {
            var plan = BurstRecovery.Plan(s, h => Windows.Describe((nint)h)?.Pid, h => Windows.Describe((nint)h)?.Has(WindowFlags.Topmost) == true,
                InputService.IsDown);
            if (plan.Unpin != 0) WindowService.Unpin((nint)plan.Unpin);
            foreach (var vk in plan.KeyUps)
                try { Input.Release(vk); } catch (UcaException) { /* secure desktop: nothing more to do */ }
            if (plan.ClipboardNote && notify)
                Ui.Notify("UCA", "UCA перезапустился посреди вставки текста: в буфере обмена может быть текст агента вместо вашего.");
            Burst.Set(notify ? BurstState.None : s.Leftover);
        }
        catch (Exception ex) { Host.Log.Error(ex, "burst recovery"); } // recovery must never be the next crash
    }

    /// <summary>Waits until <see cref="Presence.Decide"/> admits a burst: a quiet user, nothing held, no admin window in front.</summary>
    async Task WaitUserIdle(int maxMs, CancellationToken ct)
    {
        var until = Environment.TickCount64 + maxMs;
        while (true)
        {
            var v = Presence.Decide(PresenceNow());
            if (v.Admission == Admission.Admit) return;
            if (v.Admission == Admission.Refuse) throw new UcaException(v.Code!, v.Reason, retryable: true);
            if (Environment.TickCount64 > until)
                throw new UcaException(v.Code!, $"this step needs the real cursor/keyboard for a moment, but {v.Reason} for {maxMs / 1000}s", retryable: true);
            await Task.Delay(100, ct);
        }
    }

    /// <summary>The user's last input, with what the hooks cannot see (touchpad scrolling): <see cref="Presence.UserLastInput"/>.</summary>
    long UserLastInputTick() => Presence.UserLastInput(Monitor.LastInputTick, WindowService.LastInputTick(), InputService.LastOwnInputTick);

    /// <summary>What the hooks and the desktop say about the user right now (see <see cref="PresenceFacts"/>).</summary>
    PresenceFacts PresenceNow()
    {
        bool onDesktop = WindowService.OnInputDesktop();
        var fg = WindowService.Foreground();
        bool elevated = fg != 0 && Windows.Describe(fg)?.Has(WindowFlags.Elevated) == true;
        // GetAsyncKeyState sees the user's keys only from the same integrity level on the input desktop.
        if (!onDesktop) Ui.Held.Reset();
        else if (!elevated) Ui.Held.Reconcile(vk => InputService.IsDown((ushort)vk), WindowService.ButtonsSwapped());
        // A window switch is activity too (Alt goes up long after the last key press): UCA's target coming to the front
        // right after it would pass for the user's pick.
        long now = Environment.TickCount64, idle = Math.Min(now - UserLastInputTick(), now - Ui.Focus.LastSwitchTick);
        return new PresenceFacts(idle, Ui.Held.FirstHeld(), elevated, onDesktop,
            onDesktop ? Windows.InputHelperVisible() : null, WindowService.Notification());
    }
}
