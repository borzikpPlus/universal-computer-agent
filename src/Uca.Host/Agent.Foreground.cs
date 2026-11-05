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
        bool pinned = user != 0 && Windows.PinOnTop(user);
        Ui.ShieldBegin(3000, keysOnly: true);
        try { return body(); }
        finally
        {
            // Some providers activate a moment after returning: watch briefly before letting the user's keys through.
            for (int i = 0; i < 4 && WindowService.Foreground() == user; i++) Thread.Sleep(20);
            if (user != 0 && WindowService.Foreground() != user) GiveBack(user, 0);
            if (pinned) WindowService.Unpin(user);
            // Invisible to the user and their Esc reaches their own app: it closes their popup, it does not stop UCA.
            EndShield(user, honourEsc: false);
        }
    }

    /// <summary>
    /// Replays what the user typed meanwhile, but only into their own window: if it could not be given back, their
    /// keystrokes (a password, a message ending in Enter) would land in the agent's target instead.
    /// </summary>
    void EndShield(nint user, bool honourEsc = true)
    {
        var (held, aborted) = Ui.ShieldEnd();
        if (aborted && honourEsc) _userStopped = true;
        if (user == 0 || WindowService.Foreground() == user) Input.Replay(held);
        else Input.Replay(held.Where(e => e.IsRelease).ToList()); // releases only: nothing stays stuck, nothing is typed
    }

    void Quietly(Action body) => Quietly(() => { body(); return 0; });

    async Task<T> ForegroundAsync<T>(Func<Task<T>> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false)
    {
        await WaitUserIdle(waitIdleMs, ct);
        // The wait above can take a while: the user may have switched control off (Ctrl+Alt+Esc) or pressed Esc meanwhile.
        if (Ui.ControlDisabled)
            throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");
        if (_userStopped) throw new UcaException(ErrorCodes.PausedByUser, "the user pressed Esc; action not started. Wait for the user or ask them.");
        bool restore = !keepFocus; // the user may be watching without touching anything: always give their window back
        var prevFg = UserWindow();
        var prevCursor = InputService.Cursor();
        Ui.ShieldBegin(shieldMs);
        try
        {
            Input.BeginAction();
            _pinned = keyboard && restore && prevFg != 0 && Windows.PinOnTop(prevFg) ? prevFg : 0;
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
                if (_pinned != 0) WindowService.Unpin(_pinned); // after its focus is back, so it never drops below the target
                _pinned = 0;
                InputService.SetCursor(prevCursor);
                EndShield(prevFg);
            }
        }
    }

    Task<T> Foreground<T>(Func<T> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false) =>
        ForegroundAsync(() => Task.FromResult(body()), ct, keepFocus, shieldMs, waitIdleMs, keyboard);

    /// <summary>Real mouse input inside a keyboard burst: the target must really be in front under the cursor.</summary>
    void BeforeMouse(nint hwnd)
    {
        if (_pinned == 0) return;
        WindowService.Unpin(_pinned);
        _pinned = 0;
        WindowService.Raise(hwnd);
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
        if (Ui.ControlDisabled || Windows.Describe(hwnd)?.Has(WindowFlags.OtherDesktop) == true || !_lease.Wait(2000)) return null;
        try
        {
            return Foreground(() =>
            {
                Windows.Activate(hwnd, Input);
                Thread.Sleep(150);
                return read();
            }, CancellationToken.None, waitIdleMs: 3000).GetAwaiter().GetResult();
        }
        catch (UcaException) { return null; }
        finally { _lease.Release(); }
    }
}
