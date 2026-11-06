namespace Uca.Core;

/// <summary>Window message numbers of low-level hook events (the values Windows uses).</summary>
static class InputMsg
{
    public const uint KeyDown = 0x100, KeyUp = 0x101, SysKeyDown = 0x104, SysKeyUp = 0x105, MouseMove = 0x200,
        LButtonDown = 0x201, LButtonUp = 0x202, RButtonDown = 0x204, RButtonUp = 0x205, MButtonDown = 0x207, MButtonUp = 0x208,
        XButtonDown = 0x20B, XButtonUp = 0x20C, MouseWheel = 0x20A, MouseHWheel = 0x20E;
}

/// <summary>A physical input event held back by the shield (keyboard: vk/scan/flags; mouse: point/data).</summary>
public readonly record struct RawInput(bool Keyboard, uint Msg, uint Vk, uint Scan, uint Flags, int X, int Y, uint MouseData)
{
    /// <summary>A key or mouse button going up (replaying only these can never press anything).</summary>
    public bool IsRelease => Keyboard
        ? Msg is InputMsg.KeyUp or InputMsg.SysKeyUp
        : Msg is InputMsg.LButtonUp or InputMsg.RButtonUp or InputMsg.MButtonUp or InputMsg.XButtonUp;
}

/// <summary>Who produced an event the low-level hooks saw.</summary>
public enum InputOrigin : byte
{
    /// <summary>The user's own keyboard or mouse.</summary>
    Physical,
    /// <summary>Injected by UCA (carries its dwExtraInfo marker).</summary>
    UcaMarked,
    /// <summary>Injected without UCA's marker: on-screen keyboard, voice typing, remote tools (UCA's replay is marked).</summary>
    ForeignInjected,
}

/// <summary>How much of the user's input a shield holds, weakest first (<see cref="ShieldState.Escalate"/> only goes up).</summary>
public enum ShieldMode : byte
{
    /// <summary>Hold only the keyboard (background actions: the cursor is not ours, keys might land in the wrong window).</summary>
    Keys,
    /// <summary>
    /// Keyboard bursts: hold keys, mouse buttons and the wheel, but leave the cursor live (nothing of ours moves it).
    /// A click would land in the user's pinned window mid-burst, and a wheel may follow the focus into the agent's target.
    /// </summary>
    KeysAndButtons,
    /// <summary>Hold keys, buttons and the wheel, swallow moves: the agent drives the real cursor.</summary>
    Full,
}

/// <summary>Whose shield it is, which decides where the user's Esc goes (it ends the shield either way).</summary>
public enum ShieldKind : byte
{
    /// <summary>
    /// A background action's guard (invisible to the user): their Esc reaches their own window (closes their popup) and
    /// does not stop UCA.
    /// </summary>
    Guard,
    /// <summary>
    /// A foreground burst: the user's Esc stops UCA only. It is swallowed, with its autorepeats and release, so it never
    /// lands in the agent's target (focused mid-burst) nor in the user's window.
    /// </summary>
    Burst,
}

/// <summary>What the hook does with one event.</summary>
public enum ShieldDecision : byte
{
    /// <summary>Let it through.</summary>
    Pass,
    /// <summary>Block it; it is kept for replay.</summary>
    Hold,
    /// <summary>Block it and forget it (mouse moves; events beyond <see cref="ShieldState.MaxHeld"/>, counted as dropped).</summary>
    Swallow,
    /// <summary>
    /// Let it through as the user's own while the shield goes on (moves under <see cref="ShieldMode.KeysAndButtons"/>):
    /// it shows the user is there, but does not abort the agent's action.
    /// </summary>
    Live,
    /// <summary>Esc in a guard: let it through; the shield is over and the agent's action is aborted.</summary>
    Abort,
    /// <summary>Esc in a burst: block it (it stops UCA only); the shield is over and the agent's action is aborted.</summary>
    AbortSwallowed,
    /// <summary>Ctrl+Alt+Esc while Ctrl and Alt were held back: block it; the caller switches control off.</summary>
    KillSwitch,
}

/// <param name="Held">Held events in the order they came, then <paramref name="Synthesized"/> releases appended.</param>
/// <param name="Synthesized">Releases appended for presses whose own release went through live (or was dropped).</param>
/// <param name="OverflowDropped">Events beyond <see cref="ShieldState.MaxHeld"/>: not kept, not let through.</param>
public readonly record struct ShieldResult(List<RawInput> Held, int Synthesized, bool Aborted, int OverflowDropped);

/// <summary>
/// The input shield's decisions, without the hooks. While the agent needs the real cursor/keyboard for a moment, the
/// user's physical input is held back instead of colliding with ours, then replayed where they were working. The
/// deadline is checked on every event, so the shield expires on its own even if the agent hangs; the agent's progress
/// extends it (<see cref="Heartbeat"/>), never beyond <see cref="HardCapMs"/>. Esc ends it at once and aborts the
/// agent's action (swallowed in a <see cref="ShieldKind.Burst"/>, see there). Physical input is held; unmarked injected input (on-screen keyboard, remote tools) only with
/// <see cref="HoldForeign"/>; UCA's marked input always passes. OnKey/OnMouse run inside the low-level hooks: they
/// never allocate and never block for long.
/// </summary>
public sealed class ShieldState(Func<long>? clock = null)
{
    public const int MaxHeld = 2000;
    /// <summary>No shield lasts longer, heartbeats or not: the user's input is theirs again after this.</summary>
    public const int HardCapMs = 8000;
    /// <summary>Input the agent would still send with less than this left could outlive the shield: it aborts instead.</summary>
    public const int AbortBelowMs = 50;
    /// <summary>What a burst's wrap-up (focus given back, at most 1.5 s, then the replay) needs of the shield.</summary>
    public const int WrapUpMs = 2000;
    /// <summary>Mouse buttons tracked: L, R, M, X1, X2 (the back/forward side buttons).</summary>
    public const int Buttons = 5;
    /// <summary>
    /// Longer than any keyboard delay (at most 1 s) or repeat interval: an Esc event this long after the last one of a
    /// swallowed press is a new press (the release was missed, e.g. on a desktop switch), not that press going on.
    /// </summary>
    public const int EscHeldGapMs = 1500;
    const uint VkEsc = 0x1B;

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    readonly List<RawInput> _buf = new(MaxHeld);
    // What the user physically holds down right now, as the hooks saw it (keys by VK; buttons L, R, M, X1, X2).
    readonly bool[] _keyDown = new bool[256];
    readonly bool[] _buttonDown = new bool[Buttons];
    // Releases lost to overflow: closed at End so a press that went through before can never stay stuck.
    // (Msg 0 = none; kept whole so the replayed release has the right scan code, extended flag and position.)
    readonly RawInput[] _keyUpDropped = new RawInput[256];
    readonly RawInput[] _buttonUpDropped = new RawInput[Buttons];
    long _until, _capAt;
    int _leaseMs;
    volatile ShieldMode _mode;
    volatile ShieldKind _kind;
    // A swallowed Esc press (hook thread only): its autorepeats and release are swallowed too, shield or not, so the
    // system never sees any of it (no repeat reaches the target, no key stays down).
    bool _escSwallowed;
    long _escAt;
    bool _aborted, _open, _clicked, _movedMouse;
    // The open shield is the focus guard's (TryBeginGuard); _gen counts every Begin.
    volatile bool _focusGuard;
    int _dropped, _gen;

    bool Shielding => _clock() < Volatile.Read(ref _until);

    /// <summary>
    /// UCA_SHIELD_FOREIGN: hold and replay unmarked injected input too, in order with the physical, as the user's own.
    /// Off by default: an on-screen keyboard's keys then reach the agent's target during a burst.
    /// </summary>
    public bool HoldForeign { get; init; }

    /// <summary>The UCA_SHIELD_FOREIGN value: on for 1, true, on, yes.</summary>
    public static bool ForeignFromEnv(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    /// <summary>
    /// The mode of a foreground burst. A keyboard burst leaves the cursor live, unless the focus follows the mouse
    /// (SPI_GETACTIVEWINDOWTRACKING): a live move would then activate whatever window it crosses.
    /// </summary>
    public static ShieldMode ForBurst(bool keyboard, bool activeWindowTracking) =>
        keyboard && !activeWindowTracking ? ShieldMode.KeysAndButtons : ShieldMode.Full;

    /// <param name="leaseMs">How long the shield holds without a <see cref="Heartbeat"/> (at most <see cref="HardCapMs"/>).</param>
    /// <param name="kind">Where the user's Esc goes: to their window (a background guard) or nowhere (a burst).</param>
    public void Begin(int leaseMs, ShieldMode mode = ShieldMode.Full, ShieldKind kind = ShieldKind.Guard)
    {
        lock (_lock) BeginLocked(leaseMs, mode, kind);
    }

    void BeginLocked(int leaseMs, ShieldMode mode, ShieldKind kind)
    {
        long now = _clock();
        // Over the focus guard's shield, still holding (a burst starting while the guard caught a steal): what it holds
        // is kept, and this shield replays it.
        if (!(_open && _focusGuard && Shielding))
        {
            _buf.Clear();
            _dropped = 0;
            Array.Clear(_keyUpDropped);
            Array.Clear(_buttonUpDropped);
        }
        _focusGuard = false;
        _gen++;
        _aborted = false;
        _mode = mode;
        _kind = kind;
        _open = true;
        _clicked = _movedMouse = false;
        _leaseMs = Math.Clamp(leaseMs, 0, HardCapMs);
        _capAt = now + HardCapMs;
        Volatile.Write(ref _until, now + _leaseMs);
    }

    /// <summary>
    /// The focus guard's shield (keys only; Esc reaches the user's window): begins only when no shield is open, so never
    /// over a burst's or a background action's. A shield begun over it takes it over (<see cref="Begin"/>); its
    /// <paramref name="gen"/> then no longer ends anything (<see cref="EndIf"/>).
    /// </summary>
    public bool TryBeginGuard(int leaseMs, out int gen)
    {
        lock (_lock)
        {
            gen = 0;
            if (_open) return false;
            BeginLocked(leaseMs, ShieldMode.Keys, ShieldKind.Guard);
            _focusGuard = true;
            gen = _gen;
            return true;
        }
    }

    /// <summary>The open shield is the focus guard's (hook thread: its held keys still count as the user's activity).</summary>
    public bool FocusGuardOpen => _focusGuard;

    /// <summary>The shield begun as <paramref name="gen"/> is still open and nobody took it over.</summary>
    public bool IsCurrent(int gen)
    {
        lock (_lock) return _open && _gen == gen;
    }

    /// <summary>Ends the shield begun as <paramref name="gen"/>; null when it already ended or another took it over.</summary>
    public ShieldResult? EndIf(int gen)
    {
        lock (_lock) return _open && _gen == gen ? EndLocked() : null;
    }

    /// <summary>
    /// The agent made progress: the shield holds another lease from now, never past <see cref="HardCapMs"/> after
    /// Begin. Returns the ms left: long.MaxValue without a shield, 0 once it expired or Esc ended it (it stays over:
    /// the user's input has gone through live since).
    /// </summary>
    public long Heartbeat()
    {
        lock (_lock)
        {
            if (!_open) return long.MaxValue;
            long now = _clock(), until = Volatile.Read(ref _until);
            if (now >= until) return 0;
            until = Math.Min(Math.Max(until, now + _leaseMs), _capAt);
            Volatile.Write(ref _until, until);
            return until - now;
        }
    }

    /// <summary>
    /// Holds more from now on (a keyboard burst needs the real mouse after all). Returns whether the mode changed; the
    /// cursor was the user's until here, so their earlier live moves no longer count (<see cref="UserMovedMouse"/>).
    /// </summary>
    public bool Escalate(ShieldMode mode)
    {
        lock (_lock)
        {
            if (!_open || mode <= _mode) return false;
            _mode = mode;
            _movedMouse = false;
            return true;
        }
    }

    /// <summary>
    /// A press of the user's mouse button went through live during this shield (a background action's shield, or after
    /// it expired). Which window they picked, if any, is the focus tracker's call: a click in their own pinned window
    /// picks nothing.
    /// </summary>
    public bool UserClicked => Volatile.Read(ref _clicked);

    /// <summary>A mouse event of the user's went through live during this shield: the cursor is where they put it.</summary>
    public bool UserMovedMouse => Volatile.Read(ref _movedMouse);

    bool IsUsers(InputOrigin o) => o == InputOrigin.Physical || (o == InputOrigin.ForeignInjected && HoldForeign);

    /// <summary>Notes a mouse event of the user's that goes through live while the shield is open.</summary>
    ShieldDecision LiveMouse(ShieldDecision d, bool press)
    {
        if (Volatile.Read(ref _open))
        {
            Volatile.Write(ref _movedMouse, true);
            if (press) Volatile.Write(ref _clicked, true);
        }
        return d;
    }

    /// <summary>
    /// Ends the shield; returns the user's held-back input (to replay) and whether they pressed Esc. A key or button
    /// pressed while held but released after the shield expired (its release went through live) gets its release
    /// appended, so replaying the press can never leave Ctrl/Alt/a mouse button stuck down.
    /// </summary>
    public ShieldResult End()
    {
        lock (_lock) return EndLocked();
    }

    ShieldResult EndLocked()
    {
        Volatile.Write(ref _until, 0);
        _focusGuard = false;
        _open = false;
        var held = new List<RawInput>(_buf);
        _buf.Clear();
        var openKeys = new Dictionary<uint, RawInput>();
        var openButtons = new Dictionary<int, RawInput>();
        foreach (var e in held)
        {
            if (e.Keyboard)
            {
                if (e.IsRelease) openKeys.Remove(e.Vk);
                else openKeys[e.Vk] = e;
            }
            else if (ButtonOf(e.Msg, e.MouseData) is var (b, down) && b >= 0)
            {
                if (down) openButtons[b] = e;
                else openButtons.Remove(b);
            }
        }
        int n = held.Count;
        foreach (var (vk, down) in openKeys)
            if (!_keyDown[vk & 0xFF])
            {
                held.Add(down with { Msg = down.Msg == InputMsg.SysKeyDown ? InputMsg.SysKeyUp : InputMsg.KeyUp });
                _keyUpDropped[vk & 0xFF] = default;
            }
        foreach (var (b, down) in openButtons)
            if (!_buttonDown[b])
            {
                held.Add(down with { Msg = down.Msg + 1 }); // WM_xBUTTONUP follows WM_xBUTTONDOWN
                _buttonUpDropped[b] = default;
            }
        for (int vk = 0; vk < 256; vk++)
            if (_keyUpDropped[vk].Msg != 0 && !_keyDown[vk]) held.Add(_keyUpDropped[vk]);
        for (int b = 0; b < Buttons; b++)
            if (_buttonUpDropped[b].Msg != 0 && !_buttonDown[b]) held.Add(_buttonUpDropped[b]);
        Array.Clear(_keyUpDropped);
        Array.Clear(_buttonUpDropped);
        return new ShieldResult(held, held.Count - n, _aborted, _dropped);
    }

    /// <summary>
    /// What to replay: everything into the user's own window; anywhere else only the releases (their keystrokes, a
    /// password or a message ending in Enter, would land in the agent's target; releases leave nothing stuck).
    /// </summary>
    public static List<RawInput> ForReplay(List<RawInput> held, bool intoUserWindow) =>
        intoUserWindow ? held : held.FindAll(static e => e.IsRelease);

    public ShieldDecision OnKey(InputOrigin origin, uint msg, uint vk, uint scan, uint flags)
    {
        if (!IsUsers(origin)) return ShieldDecision.Pass;
        bool down = msg is InputMsg.KeyDown or InputMsg.SysKeyDown, wasDown = _keyDown[vk & 0xFF];
        _keyDown[vk & 0xFF] = down;
        if (vk == VkEsc && _escSwallowed)
        {
            long now = _clock();
            if (now - _escAt <= EscHeldGapMs)
            {
                // The swallowed press goes on (autorepeat) or ends: after the shield too, or a repeat would reach the target.
                _escAt = now;
                _escSwallowed = down;
                return ShieldDecision.Swallow;
            }
            _escSwallowed = false; // its release was missed: this is a new press
        }
        // A burst's Esc stops UCA only from Begin to End: also once the lease ran out (the wrap-up, a step that missed its
        // heartbeat), when it would otherwise reach the agent's target that has the focus.
        bool burstEsc = vk == VkEsc && down && !wasDown && _kind == ShieldKind.Burst && Volatile.Read(ref _open);
        if (!Shielding && !burstEsc) return ShieldDecision.Pass;
        bool killSwitch = vk == VkEsc && down && (_keyDown[0x11] || _keyDown[0xA2] || _keyDown[0xA3]) && (_keyDown[0x12] || _keyDown[0xA4] || _keyDown[0xA5]);
        // The focus guard's Esc is a key like any other: the stealer is still in front, it belongs in the user's window.
        if (vk == VkEsc && (!_focusGuard || killSwitch)) // the user wants their machine back now
        {
            Volatile.Write(ref _until, 0);
            lock (_lock) _aborted = true;
            // Ctrl and Alt were held back, so the system never sees the kill-switch hotkey: the caller honours it.
            if (killSwitch) return ShieldDecision.KillSwitch;
            if (_kind == ShieldKind.Guard) return ShieldDecision.Abort;
            // A burst. The release of a press made before it goes through: the system saw that press, an up does
            // nothing. A fresh press is swallowed whole; a repeat of an earlier (live) press only this once, so its
            // release still reaches the system and nothing stays down.
            if (!down) return ShieldDecision.Abort;
            if (!wasDown)
            {
                _escSwallowed = true;
                _escAt = _clock();
            }
            return ShieldDecision.AbortSwallowed;
        }
        return Hold(new RawInput(true, msg, vk, scan, flags, 0, 0, 0), !down, (int)(vk & 0xFF), keyboard: true);
    }

    public ShieldDecision OnMouse(InputOrigin origin, uint msg, int x, int y, uint mouseData)
    {
        if (!IsUsers(origin)) return ShieldDecision.Pass;
        var (b, down) = ButtonOf(msg, mouseData);
        if (b >= 0) lock (_lock) _buttonDown[b] = down;
        bool press = b >= 0 && down;
        var mode = _mode;
        if (!Shielding || mode == ShieldMode.Keys) return LiveMouse(ShieldDecision.Pass, press);
        if (msg == InputMsg.MouseMove) // under Full the cursor goes back to where the user left it anyway
            return mode == ShieldMode.Full ? ShieldDecision.Swallow : LiveMouse(ShieldDecision.Live, press: false);
        var d = Hold(new RawInput(false, msg, 0, 0, 0, x, y, mouseData), b >= 0 && !down, b, keyboard: false);
        return d == ShieldDecision.Pass ? LiveMouse(d, press) : d;
    }

    /// <summary>Holds the event if the shield is still open; Pass = let it through (End already took the buffer).</summary>
    ShieldDecision Hold(in RawInput e, bool release, int slot, bool keyboard)
    {
        lock (_lock)
        {
            if (!_open || !Shielding) return ShieldDecision.Pass;
            if (_buf.Count < MaxHeld)
            {
                _buf.Add(e);
                return ShieldDecision.Hold;
            }
            _dropped++;
            if (release) (keyboard ? _keyUpDropped : _buttonUpDropped)[slot] = e;
            return ShieldDecision.Swallow;
        }
    }

    /// <summary>
    /// Button index (L=0, R=1, M=2, X1=3, X2=4, else -1) and whether msg presses it. An X button is named by the high
    /// word of mouseData (XBUTTON1 = 1, XBUTTON2 = 2).
    /// </summary>
    public static (int Button, bool Down) ButtonOf(uint msg, uint mouseData) => msg switch
    {
        InputMsg.LButtonDown => (0, true), InputMsg.LButtonUp => (0, false),
        InputMsg.RButtonDown => (1, true), InputMsg.RButtonUp => (1, false),
        InputMsg.MButtonDown => (2, true), InputMsg.MButtonUp => (2, false),
        InputMsg.XButtonDown => (XSlot(mouseData), true), InputMsg.XButtonUp => (XSlot(mouseData), false),
        _ => (-1, false),
    };

    static int XSlot(uint mouseData) => (mouseData >> 16) switch { 1 => 3, 2 => 4, _ => -1 };

}
