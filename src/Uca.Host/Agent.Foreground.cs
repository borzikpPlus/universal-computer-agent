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
    const int IdleBeforeBurstMs = 1000;
    nint _pinned; // the user's window held on top during a keyboard burst
    nint _userWindow; // foreground when the current act/run began
    long _actionStart;
    /// <summary>The user pressed Esc during a burst of the current act/run: the rest of a plan must not run.</summary>
    volatile bool _userStopped;

    /// <summary>Called when an act/run begins (under the lease); end=true when it is over.</summary>
    void NoteUserWindow(bool end = false)
    {
        _userWindow = end ? 0 : WindowService.Foreground();
        _actionStart = Environment.TickCount64;
    }

    /// <summary>
    /// The window to give back: the one in front when the action began, so a target that activated itself along the
    /// way (some apps do on SetValue/Invoke) is never mistaken for the user's. A physical click since then means the
    /// user picked a window themselves.
    /// </summary>
    nint UserWindow() =>
        _userWindow != 0 && Monitor.LastClickTick <= _actionStart && Windows.Describe(_userWindow) is not null ? _userWindow : WindowService.Foreground();

    /// <summary>
    /// Hands the foreground back to the user's window and keeps it there until it has stayed put for 200 ms (and at
    /// least minMs passed): windows opened or activated by an action often grab focus again a moment later.
    /// </summary>
    void GiveBack(nint user, int minMs)
    {
        if (Windows.Describe(user) is null) return;
        long start = Environment.TickCount64;
        try { GiveBackLoop(user, minMs); }
        finally { Dist().NoteGiveBack(Environment.TickCount64 - start, WindowService.Foreground() == user); }
    }

    void GiveBackLoop(nint user, int minMs)
    {
        long now = Environment.TickCount64, minUntil = now + minMs, giveUp = now + 1500, stableSince = 0;
        while ((now = Environment.TickCount64) < giveUp)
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
    T Quietly<T>(Func<T> body)
    {
        var user = UserWindow();
        Dist().BeginBurst(BurstTier.Quiet);
        bool pinned = user != 0 && Pin(user);
        long shieldStart = Environment.TickCount64;
        Ui.ShieldBegin(3000, keysOnly: true);
        try { return body(); }
        finally
        {
            // Some providers activate a moment after returning: watch briefly before letting the user's keys through.
            for (int i = 0; i < 4 && WindowService.Foreground() == user; i++) Thread.Sleep(20);
            if (user != 0 && WindowService.Foreground() != user) GiveBack(user, 0);
            if (pinned) Unpin(user);
            // Invisible to the user and their Esc reaches their own app: it closes their popup, it does not stop UCA.
            EndShield(user, ShieldMode.KeysOnly, shieldStart, honourEsc: false);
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
        Input.Replay(replay);
    }

    void Quietly(Action body) => Quietly(() => { body(); return 0; });

    /// <param name="peek">A read-only look at a covered window (journaled as a peek, not an action).</param>
    async Task<T> ForegroundAsync<T>(Func<Task<T>> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false, bool peek = false)
    {
        var dist = Dist();
        long idleStart = Environment.TickCount64;
        try { await WaitUserIdle(waitIdleMs, ct); }
        finally { dist.IdleWaitMs += Environment.TickCount64 - idleStart; }
        // The wait above can take a while: the user may have switched control off (Ctrl+Alt+Esc) or pressed Esc meanwhile.
        if (Ui.ControlDisabled)
            throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");
        if (_userStopped) throw new UcaException(ErrorCodes.PausedByUser, "the user pressed Esc; action not started. Wait for the user or ask them.");
        // An approved act is re-checked here, after the idle wait and right before any input: the check ActCore made
        // before Perform is up to 90 s old by now (keep this order: _recheck).
        if (_recheck is { } recheck) await recheck();
        bool restore = !keepFocus; // the user may be watching without touching anything: always give their window back
        var prevFg = UserWindow();
        var prevCursor = InputService.Cursor();
        long shieldStart = Environment.TickCount64;
        Ui.ShieldBegin(shieldMs);
        try
        {
            Input.BeginAction();
            _pinned = keyboard && restore && prevFg != 0 && Pin(prevFg) ? prevFg : 0;
            // Pinned, the target takes focus behind the user's window; unpinned, the user sees it come to the front.
            dist.BeginBurst(peek ? BurstTier.Peek : _pinned != 0 ? BurstTier.Keys : BurstTier.Front);
            return await body();
        }
        finally
        {
            try
            {
                if (restore && prevFg != 0) GiveBack(prevFg, 350);
            }
            finally
            {
                if (_pinned != 0) Unpin(_pinned); // after its focus is back, so it never drops below the target
                _pinned = 0;
                InputService.SetCursor(prevCursor);
                dist.NoteCursor(InputService.Cursor() == prevCursor);
                EndShield(prevFg, ShieldMode.All, shieldStart);
            }
        }
    }

    Task<T> Foreground<T>(Func<T> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false, bool peek = false) =>
        ForegroundAsync(() => Task.FromResult(body()), ct, keepFocus, shieldMs, waitIdleMs, keyboard, peek);

    /// <summary>Real mouse input inside a keyboard burst: the target must really be in front under the cursor.</summary>
    void BeforeMouse(nint hwnd)
    {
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

    async Task WaitUserIdle(int maxMs, CancellationToken ct)
    {
        var until = Environment.TickCount64 + maxMs;
        while (Monitor.ActiveWithin(IdleBeforeBurstMs))
        {
            if (Environment.TickCount64 > until)
                throw new UcaException(ErrorCodes.UserActive,
                    $"this step needs the real cursor/keyboard for a moment, but the user kept typing/moving for {maxMs / 1000}s", retryable: true);
            await Task.Delay(100, ct);
        }
    }

    /// <summary>
    /// Read-only peek at a covered window (some apps render nothing while covered): brief burst, user's window put back.
    /// Returns null when it could not be done quickly without disturbing the user.
    /// </summary>
    T? InFront<T>(nint hwnd, Func<T> read) where T : class
    {
        // A window hidden to the tray would be shown by bringing it in front, which UCA never does.
        if (Ui.ControlDisabled || Windows.Describe(hwnd) is { } dw && (dw.Has(WindowFlags.OtherDesktop) || dw.Has(WindowFlags.Hidden)) || !_lease.Wait(2000)) return null;
        try
        {
            return Foreground(() =>
            {
                Windows.Activate(hwnd, Input);
                Thread.Sleep(150);
                return read();
            }, CancellationToken.None, waitIdleMs: 3000, peek: true).GetAwaiter().GetResult();
        }
        catch (UcaException) { return null; }
        finally { _lease.Release(); }
    }
}
