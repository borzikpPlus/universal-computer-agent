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
    /// <summary>Injected by anyone else, including UCA's replay of held input.</summary>
    ForeignInjected,
}

public enum ShieldMode : byte
{
    /// <summary>Hold keys and mouse buttons: the agent drives the real cursor.</summary>
    All,
    /// <summary>Hold only the keyboard (background actions: the cursor is not ours, keys might land in the wrong window).</summary>
    KeysOnly,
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
    /// <summary>Esc: let it through; the shield is over and the agent's action is aborted.</summary>
    Abort,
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
/// deadline is checked on every event, so the shield expires on its own even if the agent hangs; Esc ends it at once
/// and aborts the agent's action. Only physical input is ever held; injected input (UCA's own, others') passes.
/// OnKey/OnMouse run inside the low-level hooks: they never allocate and never block for long.
/// </summary>
public sealed class ShieldState(Func<long>? clock = null)
{
    public const int MaxHeld = 2000;
    /// <summary>Mouse buttons tracked: L, R, M, X1, X2 (the back/forward side buttons).</summary>
    public const int Buttons = 5;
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
    long _until;
    bool _aborted, _keysOnly, _open;
    int _dropped;

    bool Shielding => _clock() < Volatile.Read(ref _until);

    public void Begin(int maxMs, ShieldMode mode = ShieldMode.All)
    {
        lock (_lock)
        {
            _buf.Clear();
            _aborted = false;
            _keysOnly = mode == ShieldMode.KeysOnly;
            _open = true;
            _dropped = 0;
            Array.Clear(_keyUpDropped);
            Array.Clear(_buttonUpDropped);
        }
        Volatile.Write(ref _until, _clock() + maxMs);
    }

    /// <summary>
    /// Ends the shield; returns the user's held-back input (to replay) and whether they pressed Esc. A key or button
    /// pressed while held but released after the shield expired (its release went through live) gets its release
    /// appended, so replaying the press can never leave Ctrl/Alt/a mouse button stuck down.
    /// </summary>
    public ShieldResult End()
    {
        Volatile.Write(ref _until, 0);
        lock (_lock)
        {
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
    }

    /// <summary>
    /// What to replay: everything into the user's own window; anywhere else only the releases (their keystrokes, a
    /// password or a message ending in Enter, would land in the agent's target; releases leave nothing stuck).
    /// </summary>
    public static List<RawInput> ForReplay(List<RawInput> held, bool intoUserWindow) =>
        intoUserWindow ? held : held.FindAll(static e => e.IsRelease);

    public ShieldDecision OnKey(InputOrigin origin, uint msg, uint vk, uint scan, uint flags)
    {
        if (origin != InputOrigin.Physical) return ShieldDecision.Pass;
        bool down = msg is InputMsg.KeyDown or InputMsg.SysKeyDown;
        _keyDown[vk & 0xFF] = down;
        if (!Shielding) return ShieldDecision.Pass;
        if (vk == VkEsc) // the user wants their machine back now
        {
            Volatile.Write(ref _until, 0);
            lock (_lock) _aborted = true;
            // Ctrl and Alt were held back, so the system never sees the kill-switch hotkey: the caller honours it.
            return down && (_keyDown[0x11] || _keyDown[0xA2] || _keyDown[0xA3]) && (_keyDown[0x12] || _keyDown[0xA4] || _keyDown[0xA5])
                ? ShieldDecision.KillSwitch : ShieldDecision.Abort;
        }
        return Hold(new RawInput(true, msg, vk, scan, flags, 0, 0, 0), !down, (int)(vk & 0xFF), keyboard: true);
    }

    public ShieldDecision OnMouse(InputOrigin origin, uint msg, int x, int y, uint mouseData)
    {
        if (origin != InputOrigin.Physical) return ShieldDecision.Pass;
        var (b, down) = ButtonOf(msg, mouseData);
        if (b >= 0) lock (_lock) _buttonDown[b] = down;
        if (!Shielding || _keysOnly) return ShieldDecision.Pass;
        if (msg == InputMsg.MouseMove) return ShieldDecision.Swallow; // the cursor goes back to where the user left it anyway
        return Hold(new RawInput(false, msg, 0, 0, 0, x, y, mouseData), b >= 0 && !down, b, keyboard: false);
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
