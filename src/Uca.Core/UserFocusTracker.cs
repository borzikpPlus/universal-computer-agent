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
/// <see cref="ActedMs"/> (or during a burst, see <see cref="BurstBegin"/>) is adopted only through the user's click in it
/// or a window-switch gesture made after UCA acted and followed within <see cref="FollowMs"/>. One gesture switches once:
/// what comes to the front within <see cref="FollowMs"/> of its first adoption, nothing later. Hook-thread methods never
/// allocate; <see cref="NoteActed"/> and the burst calls come from the agent's threads.
/// </summary>
public sealed class UserFocusTracker(Func<long>? clock = null)
{
    public const int SwitchMs = 1500, TimingMs = 1000, ActedMs = 3000, FollowMs = 300;
    const int ActedSlots = 8;
    const long Never = long.MinValue / 2;

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    readonly int[] _actedPid = new int[ActedSlots];
    readonly long[] _actedTick = [Never, Never, Never, Never, Never, Never, Never, Never];
    int _actedNext, _lastActed = -1, _burstDepth;
    long _user, _clickRoot, _pending, _burstStart;
    int _pendingPid;
    // _switchTick: when the last gesture was made; _switchUntil: until when it may adopt a window UCA did not act on.
    long _switchTick = Never, _switchUntil = Never, _inputTick = Never;
    // The user's last click or command key (Enter, an F-key, a Ctrl/Alt/Win chord): input that may open a window.
    long _commandTick = Never;
    bool _alt, _ctrl, _altTab, _win, _winCombo;

    public long UserWindow => Volatile.Read(ref _user);

    /// <summary>A physical switch or click to another window this soon after a give-back is a focus fight (P0.T3b).</summary>
    public const int FightMs = 2000;
    long _gaveBack, _gaveBackTick = Never;
    int _fights;

    /// <summary>UCA just handed the foreground back to this window (end of a burst).</summary>
    public void NoteGiveBack(long hwnd)
    {
        lock (_lock) (_gaveBack, _gaveBackTick) = (hwnd, _clock());
    }

    /// <summary>Focus fights since the last call: the user switched or clicked away from what UCA gave back, within FightMs.</summary>
    public int TakeFights() => Interlocked.Exchange(ref _fights, 0);

    /// <summary>When the user last made a window-switch gesture: a switch is activity, and a burst waits it out.</summary>
    public long LastSwitchTick => Volatile.Read(ref _switchTick);

    /// <summary>Starts over from a known window (daemon start: the foreground then; a window the agent showed).</summary>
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
                if (_actedPid[i] == pid) { _actedTick[i] = now; _lastActed = i; return; }
            _actedPid[_actedNext] = pid;
            _actedTick[_actedNext] = now;
            _lastActed = _actedNext;
            _actedNext = (_actedNext + 1) % ActedSlots;
        }
    }

    /// <summary>
    /// A burst (or a background action's guard) starts: the process UCA noted last is its target, and what UCA acted on
    /// counts as acted on until <see cref="ActedMs"/> past <see cref="BurstEnd"/>, however long the burst (and the idle
    /// wait before it) took. Nests.
    /// </summary>
    public void BurstBegin()
    {
        lock (_lock)
        {
            if (_burstDepth++ > 0) return;
            _burstStart = _clock();
            if (_lastActed >= 0) _actedTick[_lastActed] = _burstStart;
        }
    }

    public void BurstEnd()
    {
        lock (_lock)
        {
            if (_burstDepth == 0 || --_burstDepth > 0) return;
            long now = _clock();
            for (int i = 0; i < ActedSlots; i++)
                if (_actedTick[i] >= _burstStart - ActedMs) _actedTick[i] = now;
        }
    }

    /// <summary>The user's click; root = the WindowFromPoint root under it. shell = taskbar, Task View, Start.</summary>
    public void OnClick(long root, bool shell)
    {
        lock (_lock)
        {
            long now = _clock();
            _inputTick = _commandTick = now;
            _clickRoot = root;
            if (shell) Gesture(now);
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
                    if (!down && _altTab) Gesture(now); // the switcher picks its window as Alt goes up
                    _alt = down;
                    if (!down) _altTab = false;
                    break;
                case 0x11 or 0xA2 or 0xA3: _ctrl = down; break;
                case 0x09 when down && _alt: _altTab = true; Gesture(now); break;
                case 0x1B when down && (_alt || _ctrl): Gesture(now); break;
                case 0x5B or 0x5C: // Win+number, Win+Tab as Win goes down; Start as a lone Win goes up
                    if (down) { if (!_win) _winCombo = false; _win = true; Gesture(now); }
                    else { if (!_winCombo) Gesture(now); _win = false; }
                    break;
            }
            if (!down) return;
            if (_win && vk is not (0x5B or 0x5C)) _winCombo = true;
            _inputTick = now;
            if (IsCommand(vk)) _commandTick = now;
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
            if (Switched(pid, now))
            {
                // One gesture, one switch: a staging window and the pick right after it, not UCA's target a moment later.
                if (!_altTab) _switchUntil = Math.Min(_switchUntil, now + FollowMs);
                return Adopt(hwnd, FocusAdoption.Switch);
            }
            if (!ActedRecently(pid, now) && now - _inputTick <= TimingMs) return Adopt(hwnd, FocusAdoption.Timing);
            _pending = hwnd;
            _pendingPid = pid;
            return FocusAdoption.NotAdopted;
        }
    }

    /// <summary>
    /// A foreground just judged <see cref="FocusAdoption.NotAdopted"/> that UCA caused, for the focus guard to hand the
    /// user's window back: a process UCA acted on within <see cref="ActedMs"/>, no burst running (a burst gives the focus
    /// back itself), and no click or command key of the user's within <see cref="TimingMs"/> that could have opened it
    /// (a hotkey, Enter on a link: theirs, however UCA-like it looks). Plain typing does not count: those are the keys
    /// that must not land in a window that came up by itself.
    /// </summary>
    /// <param name="ownDialog">A dialog owned by a window of its own process while the user works in another process
    /// (Save As of the target): no click or key in their own window opens it, so their input before it does not count.</param>
    public bool Stolen(long hwnd, int pid, bool ownDialog = false)
    {
        lock (_lock)
        {
            long now = _clock();
            return hwnd != 0 && _user != 0 && hwnd != _user && _burstDepth == 0 && ActedRecently(pid, now)
                && (ownDialog || now - _commandTick > TimingMs);
        }
    }

    /// <summary>
    /// The desktop switched (lock, UAC, Ctrl+Alt+Del): modifier releases made there never reach the hooks, so held
    /// Alt/Ctrl/Win flags would make every key afterwards look like a command or a switch.
    /// </summary>
    public void ResetModifiers()
    {
        lock (_lock) _alt = _ctrl = _altTab = _win = _winCombo = false;
    }

    /// <summary>A key press that can open or switch a window: Enter, an F-key, any key in a Ctrl, Alt or Win chord.</summary>
    bool IsCommand(uint vk) => vk is 0x0D or (>= 0x70 and <= 0x87)
        || ((_alt || _ctrl || _win) && vk is not (0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C));

    FocusAdoption Adopt(long hwnd, FocusAdoption how = FocusAdoption.Timing)
    {
        // The user's own gesture away from the window UCA just gave back: that was not where they wanted to be (or UCA's
        // hand-back got in their way). Counted once per give-back.
        if (how is FocusAdoption.Click or FocusAdoption.Switch && _gaveBack != 0 && hwnd != _gaveBack && _clock() - _gaveBackTick <= FightMs)
        {
            Interlocked.Increment(ref _fights);
            _gaveBack = 0;
        }
        Volatile.Write(ref _user, hwnd);
        _pending = 0;
        // A click in another window long ago must not adopt that window later, when it activates itself.
        if (how != FocusAdoption.Click && _clickRoot != hwnd) _clickRoot = 0;
        return how;
    }

    void Gesture(long now)
    {
        Volatile.Write(ref _switchTick, now);
        _switchUntil = now + SwitchMs;
    }

    /// <summary>
    /// A switch gesture explains this foreground. For a process UCA acted on, only a gesture made after UCA acted and
    /// followed closely: UCA's own activation comes later (a burst waits for the user to be idle after a switch).
    /// </summary>
    bool Switched(int pid, long now)
    {
        long acted = ActedTick(pid, now);
        if (acted == Never) return _altTab || now <= _switchUntil;
        return _switchTick > acted && now - _switchTick <= FollowMs && now <= _switchUntil;
    }

    bool ActedRecently(int pid, long now) => ActedTick(pid, now) != Never;

    /// <summary>When UCA last acted on this process, while that still counts (within ActedMs or a burst); else Never.</summary>
    long ActedTick(int pid, long now)
    {
        if (pid == 0) return Never;
        long since = (_burstDepth > 0 ? Math.Min(now, _burstStart) : now) - ActedMs;
        for (int i = 0; i < ActedSlots; i++)
            if (_actedPid[i] == pid && _actedTick[i] >= since) return _actedTick[i];
        return Never;
    }

    /// <summary>Shell surfaces a click on which switches windows (WindowFromPoint root class names).</summary>
    public static bool IsShellSurface(ReadOnlySpan<char> className) =>
        className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd" or "XamlExplorerHostIslandWindow"
            or "MultitaskingViewFrame" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
}
