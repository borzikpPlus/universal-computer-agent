namespace Uca.Core;

/// <summary>How a new foreground window was judged.</summary>
public enum FocusAdoption : byte
{
    /// <summary>It already is the user's window.</summary>
    Same,
    /// <summary>The user's last physical click landed in it.</summary>
    Click,
    /// <summary>Alt+Tab, Win, Alt/Ctrl+Esc or a taskbar click came just before.</summary>
    Switch,
    /// <summary>The user typed or clicked just before (Ctrl+N, Enter on a link) or typed into it right after.</summary>
    Timing,
    /// <summary>It came to the front on its own, or because of UCA: the user's window stays what it was.</summary>
    NotAdopted,
}

/// <summary>
/// Which window is the user's, decided synchronously in the hooks as each event arrives, so a burst knows where to give
/// the focus back. Judging by timing alone would adopt UCA's own target when it activates itself a moment after an
/// action (some providers do on Invoke/SetValue): a new foreground of a process UCA acted on in the last
/// <see cref="ActedMs"/> is adopted only through the user's click in it or a window-switch gesture. Hook-thread methods
/// never allocate; <see cref="NoteActed"/> comes from the agent's threads.
/// </summary>
public sealed class UserFocusTracker(Func<long>? clock = null)
{
    public const int SwitchMs = 1500, TimingMs = 1000, ActedMs = 3000;
    const int ActedSlots = 8;
    const long Never = long.MinValue / 2;

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    readonly int[] _actedPid = new int[ActedSlots];
    readonly long[] _actedTick = [Never, Never, Never, Never, Never, Never, Never, Never];
    int _actedNext;
    long _user, _clickRoot, _pending;
    int _pendingPid;
    long _switchTick = Never, _inputTick = Never;
    bool _alt, _ctrl, _altTab;

    public long UserWindow => Volatile.Read(ref _user);

    /// <summary>Starts over from a known window (daemon start: the foreground then).</summary>
    public void Reset(long hwnd)
    {
        lock (_lock)
        {
            Volatile.Write(ref _user, hwnd);
            _pending = 0;
            _clickRoot = 0;
        }
    }

    /// <summary>UCA is about to act on a window of this process (before it might activate itself).</summary>
    public void NoteActed(int pid)
    {
        if (pid == 0) return;
        lock (_lock)
        {
            long now = _clock();
            for (int i = 0; i < ActedSlots; i++)
                if (_actedPid[i] == pid) { _actedTick[i] = now; return; }
            _actedPid[_actedNext] = pid;
            _actedTick[_actedNext] = now;
            _actedNext = (_actedNext + 1) % ActedSlots;
        }
    }

    /// <summary>The user's click; root = the WindowFromPoint root under it. shell = taskbar, Task View, Start.</summary>
    public void OnClick(long root, bool shell)
    {
        lock (_lock)
        {
            long now = _clock();
            _inputTick = now;
            _clickRoot = root;
            if (shell) _switchTick = now;
            // The window came first, the click into it second (a dialog popped up, the user clicked in it).
            if (root != 0 && root == _pending) Adopt(root);
        }
    }

    /// <summary>The user's key going down or up (VK).</summary>
    public void OnKey(uint vk, bool down)
    {
        lock (_lock)
        {
            long now = _clock();
            switch (vk)
            {
                case 0x12 or 0xA4 or 0xA5: // Alt
                    if (!down && _altTab) _switchTick = now; // the switcher picks its window as Alt goes up
                    _alt = down;
                    if (!down) _altTab = false;
                    break;
                case 0x11 or 0xA2 or 0xA3: _ctrl = down; break;
                case 0x09 when down && _alt: _altTab = true; _switchTick = now; break;
                case 0x1B when down && (_alt || _ctrl): _switchTick = now; break;
                case 0x5B or 0x5C: _switchTick = now; break; // Win: Start, Win+number, Win+Tab
            }
            if (!down) return;
            _inputTick = now;
            // A window that came up by itself and the user is now typing into: theirs, unless UCA just acted on it
            // (then the keys may be the user's while UCA's target sits in front by mistake).
            if (_pending != 0 && !ActedRecently(_pendingPid, now)) Adopt(_pending);
        }
    }

    /// <summary>EVENT_SYSTEM_FOREGROUND (root window and its process).</summary>
    public FocusAdoption OnForeground(long hwnd, int pid)
    {
        lock (_lock)
        {
            long now = _clock();
            if (hwnd == 0) return FocusAdoption.NotAdopted;
            if (hwnd == _user) { _pending = 0; return FocusAdoption.Same; }
            if (hwnd == _clickRoot) return Adopt(hwnd, FocusAdoption.Click);
            if (_altTab || now - _switchTick <= SwitchMs) return Adopt(hwnd, FocusAdoption.Switch);
            if (!ActedRecently(pid, now) && now - _inputTick <= TimingMs) return Adopt(hwnd, FocusAdoption.Timing);
            _pending = hwnd;
            _pendingPid = pid;
            return FocusAdoption.NotAdopted;
        }
    }

    FocusAdoption Adopt(long hwnd, FocusAdoption how = FocusAdoption.Timing)
    {
        Volatile.Write(ref _user, hwnd);
        _pending = 0;
        // A click in another window long ago must not adopt that window later, when it activates itself.
        if (how != FocusAdoption.Click && _clickRoot != hwnd) _clickRoot = 0;
        return how;
    }

    bool ActedRecently(int pid, long now)
    {
        if (pid == 0) return false;
        for (int i = 0; i < ActedSlots; i++)
            if (_actedPid[i] == pid && now - _actedTick[i] <= ActedMs) return true;
        return false;
    }

    /// <summary>Shell surfaces a click on which switches windows (WindowFromPoint root class names).</summary>
    public static bool IsShellSurface(ReadOnlySpan<char> className) =>
        className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd" or "XamlExplorerHostIslandWindow"
            or "MultitaskingViewFrame" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
}
