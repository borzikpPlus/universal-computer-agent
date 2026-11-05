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
            var (held, _) = Ui.ShieldEnd();
            Input.Replay(held);
        }
    }

    void Quietly(Action body) => Quietly(() => { body(); return 0; });

    async Task<T> ForegroundAsync<T>(Func<Task<T>> body, CancellationToken ct, bool keepFocus = false, int shieldMs = 3000, int waitIdleMs = 90_000,
        bool keyboard = false)
    {
        await WaitUserIdle(waitIdleMs, ct);
        bool restore = !keepFocus; // the user may be watching without touching anything: always give their window back
        var prevFg = UserWindow();
        var prevCursor = InputService.Cursor();
        Ui.ShieldBegin(shieldMs);
        Input.BeginAction();
        _pinned = keyboard && restore && prevFg != 0 && Windows.PinOnTop(prevFg) ? prevFg : 0;
        try
        {
            return await body();
        }
        finally
        {
            if (restore && prevFg != 0) GiveBack(prevFg, 350);
            if (_pinned != 0) WindowService.Unpin(_pinned); // after its focus is back, so it never drops below the target
            _pinned = 0;
            InputService.SetCursor(prevCursor);
            var (held, _) = Ui.ShieldEnd();
            Input.Replay(held);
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
        if (Ui.ControlDisabled || !_lease.Wait(2000)) return null;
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
