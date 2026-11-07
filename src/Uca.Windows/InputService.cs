using System.Runtime.InteropServices;
using Uca.Core;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>Tracks real (non-injected) user input seen by the low-level hooks.</summary>
public sealed class PhysicalInputMonitor
{
    long _last = -1_000_000, _lastClick = -1_000_000, _lastTakeover = -1_000_000, _lastKey = -1_000_000, _lastSeen = -1_000_000;

    public long LastInputTick => Volatile.Read(ref _last);
    /// <summary>
    /// The hooks' last event of any kind and origin, also the ones they filter (sensor jitter) or hold: input the system
    /// counted up to a moment after it reached the hooks (<see cref="Presence.UserLastInput"/>).
    /// </summary>
    public long LastSeenTick => Volatile.Read(ref _lastSeen);
    internal void MarkSeen() => Volatile.Write(ref _lastSeen, Environment.TickCount64);
    public long LastClickTick => Volatile.Read(ref _lastClick);
    /// <summary>The user's last key press: polls leave the app in front alone while they type (PollPlan).</summary>
    public long LastKeyTick => Volatile.Read(ref _lastKey);
    public bool ActiveWithin(int ms) => Environment.TickCount64 - LastInputTick < ms;
    /// <summary>The user took over since tick (input that aborts a running action; their live cursor does not).</summary>
    public bool Since(long tick) => Volatile.Read(ref _lastTakeover) > tick;

    internal void MarkInput()
    {
        MarkPresence();
        Volatile.Write(ref _lastTakeover, Environment.TickCount64);
    }
    /// <summary>The user is around (counts for idle), without aborting the action under way.</summary>
    internal void MarkPresence() => Volatile.Write(ref _last, Environment.TickCount64);
    internal void MarkClick() { MarkInput(); Volatile.Write(ref _lastClick, Environment.TickCount64); }
    internal void MarkKey() { MarkInput(); Volatile.Write(ref _lastKey, Environment.TickCount64); }
}

/// <summary>SendInput wrapper: layout-independent text, VK hotkeys, absolute mouse in physical pixels.</summary>
public sealed class InputService(PhysicalInputMonitor monitor)
{
    static readonly int InputSize = Marshal.SizeOf<INPUT>();
    long _actionStart = long.MaxValue;

    /// <summary>Marks the start of an action; physical input after this point aborts it.</summary>
    public void BeginAction() => _actionStart = Environment.TickCount64;
    public void EndAction() => _actionStart = long.MaxValue;

    /// <summary>
    /// The burst's shield heartbeat (set by the host): extends the shield while the burst makes progress and returns
    /// the ms it has left (long.MaxValue without a shield).
    /// </summary>
    public Func<long>? Heartbeat { get; set; }

    /// <summary>How errors name a window ("w12 telegram"; set by the host).</summary>
    public Func<nint, string> NameWindow { get; set; } = h => $"window 0x{h:X}";

    /// <summary>Progress without input (a launch waiting for its window, a paste being read): keeps the shield up.</summary>
    public long Beat() => Heartbeat?.Invoke() ?? long.MaxValue;

    public void CheckUser()
    {
        if (monitor.Since(_actionStart))
            throw new UcaException(ErrorCodes.PausedByUser, "user touched mouse/keyboard; action aborted. Wait for the user or ask them.");
        // Sent now, our input could land after the shield expired, interleaved with the user's own going through live.
        if (Beat() < ShieldState.AbortBelowMs)
            throw new UcaException(ErrorCodes.ShieldExpired,
                $"this step held the user's keyboard/mouse too long (a wait without progress, or the {ShieldState.HardCapMs / 1000}s maximum) and was stopped part way; check what it did, then do the rest in shorter steps");
    }

    static void Send(INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        if (SendInput((uint)inputs.Length, inputs, InputSize) == 0)
            throw new UcaException(ErrorCodes.ActionFailed, $"SendInput failed (err {Marshal.GetLastWin32Error()}); secure desktop or UIPI?");
        Volatile.Write(ref _lastSend, Environment.TickCount64);
        NoteOwn();
    }

    static long _lastSend, _lastOwn;

    /// <summary>
    /// When UCA last injected anything (actions, replays, cursor restores, latency probes): the system's last-input time
    /// up to a moment after it is UCA's, not the user's (<see cref="Presence.UserLastInput"/>).
    /// </summary>
    public static long LastOwnInputTick => Volatile.Read(ref _lastOwn);

    internal static void NoteOwn() => Volatile.Write(ref _lastOwn, Environment.TickCount64);

    /// <summary>
    /// UCA's own input is newer than the user's last: the foreground right is UCA's, so a plain SetForegroundWindow
    /// works (otherwise it is refused and flashes the taskbar).
    /// </summary>
    public bool OwnsLastInput => Volatile.Read(ref _lastSend) is var t && t != 0 && t > UserLastInputTick();

    /// <summary>The user's last input, with what the hooks never see (touchpad scrolling): <see cref="Presence.UserLastInput"/>.</summary>
    public long UserLastInputTick() =>
        Presence.UserLastInput(monitor.LastInputTick, WindowService.LastInputTick(), monitor.LastSeenTick, LastOwnInputTick);

    /// <summary>A key (not a mouse button) is down now, as GetAsyncKeyState sees it (the user's integrity level only).</summary>
    public static bool AnyKeyDown()
    {
        for (int vk = 0x08; vk <= 0xFE; vk++)
            if (IsDown((ushort)vk)) return true;
        return false;
    }

    static INPUT Key(ushort vk, bool up, bool extended = false) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKeyW(vk, 0),
                dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = UcaInputMarker,
            },
        },
    };

    static INPUT Unicode(char ch, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0), dwExtraInfo = UcaInputMarker },
        },
    };

    static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags, dwExtraInfo = UcaInputMarker } },
    };

    /// <summary>The burst-in-progress record: a key or button held between two SendInput calls is noted there.</summary>
    public BurstRecord? Burst { get; set; }

    public const ushort VkLeftButton = 0x01;

    public void KeyDownUp(ushort vk, bool down)
    {
        // Noted before the press and cleared only after the release went through: a crash in between is then undone.
        if (down) Burst?.KeyDown(vk);
        Send([Key(vk, !down, IsExtended(vk))]);
        if (!down) Burst?.KeyUp(vk);
    }

    public static bool IsDown(ushort vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>A marked mouse move by 0 px: nothing moves, but UCA's input is the last one (spike S18's fast path).</summary>
    public void ZeroMove() => Send([Mouse(MOUSEEVENTF_MOVE)]);

    /// <summary>Releases a key or the left button that a burst left down (crash recovery).</summary>
    public void Release(ushort vk)
    {
        if (vk == VkLeftButton) { Send([Mouse(MOUSEEVENTF_LEFTUP)]); Burst?.KeyUp(vk); }
        else if (vk is 0x12 or 0xA4 or 0xA5)
        {
            // A lone Alt-up opens the focused app's menu bar: a key in between (0xFF, mapped to nothing) prevents it.
            Send([Key(0xFF, up: false), Key(0xFF, up: true), Key(vk, up: true, IsExtended(vk))]);
            Burst?.KeyUp(vk);
        }
        else KeyDownUp(vk, down: false);
    }

    public void Keys(IReadOnlyList<KeyChord> chords)
    {
        foreach (var c in chords)
        {
            var mods = c.Modifiers.Select(m => VkFor(m)).ToList();
            var vk = VkFor(c.Key);
            for (int r = 0; r < c.Repeat; r++)
            {
                CheckUser();
                var seq = new List<INPUT>();
                foreach (var m in mods) seq.Add(Key(m, false, IsExtended(m)));
                seq.Add(Key(vk, false, IsExtended(vk)));
                seq.Add(Key(vk, true, IsExtended(vk)));
                for (int i = mods.Count - 1; i >= 0; i--) seq.Add(Key(mods[i], true, IsExtended(mods[i])));
                Send([.. seq]);
                if (c.Repeat > 1 || chords.Count > 1) Thread.Sleep(15);
            }
        }
    }

    /// <summary>
    /// Types Unicode text independent of the active keyboard layout. \n → Enter, \t → Tab.
    /// chunk = characters per SendInput call, delayMs = pause between calls.
    /// </summary>
    public void Text(string text, int chunk = 40, int delayMs = 2, int wordPauseMs = 0)
    {
        var batch = new List<INPUT>(128);
        int n = 0;
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n') { batch.Add(Key(0x0D, false)); batch.Add(Key(0x0D, true)); }
            else if (ch == '\t') { batch.Add(Key(0x09, false)); batch.Add(Key(0x09, true)); }
            else if (ch == ' ') { batch.Add(Key(0x20, false)); batch.Add(Key(0x20, true)); }
            else { batch.Add(Unicode(ch, false)); batch.Add(Unicode(ch, true)); }
            if (wordPauseMs > 0 && ch is ' ' or '\n' or '\t')
            {
                // Editors with autocorrect rewrite the finished word asynchronously; typing on would interleave.
                CheckUser();
                Send([.. batch]);
                batch.Clear();
                Thread.Sleep(wordPauseMs);
                continue;
            }
            if (++n % Math.Max(1, chunk) == 0 && !char.IsHighSurrogate(ch)) // never split an emoji between two SendInput calls
            {
                CheckUser();
                Send([.. batch]);
                batch.Clear();
                Thread.Sleep(delayMs);
            }
        }
        CheckUser();
        Send([.. batch]);
    }

    static (int X, int Y) Absolute(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return ((int)Math.Round((x - vx) * 65535.0 / (vw - 1)), (int)Math.Round((y - vy) * 65535.0 / (vh - 1)));
    }

    public void Move(int x, int y)
    {
        var (ax, ay) = Absolute(x, y);
        Send([Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, ax, ay)]);
    }

    /// <param name="target">The window the click is meant for: checked right before the button goes down
    /// (<see cref="WindowService.HitCheck"/>), so a window that came over the point (the user's own, a toast) never gets
    /// it. 0 = unchecked.</param>
    public void Click(int x, int y, string button = "left", int count = 1, nint target = 0)
    {
        CheckUser();
        Move(x, y);
        Thread.Sleep(20); // let hover state settle; some apps ignore clicks without a preceding move
        if (target != 0 && WindowService.HitCheck(target, x, y, NameWindow) is var (code, reason))
            throw new UcaException(code, $"click not sent: {reason}", retryable: true);
        var (down, up) = button switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        var seq = new List<INPUT>();
        for (int i = 0; i < count; i++) { seq.Add(Mouse(down)); seq.Add(Mouse(up)); }
        Send([.. seq]);
    }

    public static (int X, int Y) Cursor()
    {
        GetCursorPos(out var p);
        return (p.X, p.Y);
    }

    /// <summary>
    /// Puts the cursor back with a marked absolute move: SetCursorPos reaches the hooks as unmarked injected input,
    /// which now counts as someone else's activity (an on-screen keyboard, a remote tool). Best effort, never throws:
    /// it runs in a burst's cleanup, before the user's held input is replayed.
    /// </summary>
    public static void SetCursor((int X, int Y) p)
    {
        var (ax, ay) = Absolute(p.X, p.Y);
        SendInput(1, [Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, ax, ay)], InputSize);
        NoteOwn();
    }

    /// <summary>
    /// Re-injects the user's held-back input in its original order (keys go to the restored window). Every event is
    /// marked as UCA's: the replay must never count as the user acting again, nor be held by a later shield.
    /// </summary>
    public void Replay(IReadOnlyList<RawInput> held)
    {
        if (held.Count == 0) return;
        var seq = new List<INPUT>(held.Count * 2);
        foreach (var e in held)
        {
            if (e.Keyboard)
            {
                uint flags = (e.Flags & LLKHF_EXTENDED) != 0 ? KEYEVENTF_EXTENDEDKEY : 0;
                if (e.Msg is WM_KEYUP or WM_SYSKEYUP) flags |= KEYEVENTF_KEYUP;
                seq.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion { ki = new KEYBDINPUT { wVk = (ushort)e.Vk, wScan = (ushort)e.Scan, dwFlags = flags, dwExtraInfo = UcaInputMarker } },
                });
                continue;
            }
            uint button = e.Msg switch
            {
                WM_LBUTTONDOWN => MOUSEEVENTF_LEFTDOWN, WM_LBUTTONUP => MOUSEEVENTF_LEFTUP,
                WM_RBUTTONDOWN => MOUSEEVENTF_RIGHTDOWN, WM_RBUTTONUP => MOUSEEVENTF_RIGHTUP,
                WM_MBUTTONDOWN => MOUSEEVENTF_MIDDLEDOWN, WM_MBUTTONUP => MOUSEEVENTF_MIDDLEUP,
                WM_XBUTTONDOWN => MOUSEEVENTF_XDOWN, WM_XBUTTONUP => MOUSEEVENTF_XUP,
                WM_MOUSEWHEEL => MOUSEEVENTF_WHEEL, WM_MOUSEHWHEEL => MOUSEEVENTF_HWHEEL,
                _ => 0,
            };
            if (button == 0) continue;
            var (ax, ay) = Absolute(e.X, e.Y);
            seq.Add(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, ax, ay));
            // The high word of mouseData: the wheel delta (signed), or which X button (XBUTTON1/XBUTTON2).
            int data = button switch
            {
                MOUSEEVENTF_WHEEL or MOUSEEVENTF_HWHEEL => (short)(e.MouseData >> 16),
                MOUSEEVENTF_XDOWN or MOUSEEVENTF_XUP => (int)(e.MouseData >> 16),
                _ => 0,
            };
            seq.Add(Mouse(button, data: data));
        }
        Send([.. seq]);
    }

    /// <param name="target">The window meant to scroll: the wheel goes to whatever is under the cursor, so it is checked
    /// there first, as for a click (0 = unchecked).</param>
    public void Wheel(int x, int y, int dy, int dx, nint target = 0)
    {
        CheckUser();
        Move(x, y);
        if (target != 0 && WindowService.HitCheck(target, x, y, NameWindow) is var (code, reason))
            throw new UcaException(code, $"wheel not sent: {reason}", retryable: true);
        if (dy != 0) Send([Mouse(MOUSEEVENTF_WHEEL, data: -dy * 120)]);
        if (dx != 0) Send([Mouse(MOUSEEVENTF_HWHEEL, data: dx * 120)]);
    }

    /// <param name="target">Checked at the start point before the button goes down, as for a click (0 = unchecked).</param>
    public void Drag(int x1, int y1, int x2, int y2, nint target = 0)
    {
        CheckUser();
        Move(x1, y1);
        Thread.Sleep(30);
        if (target != 0 && WindowService.HitCheck(target, x1, y1, NameWindow) is var (code, reason))
            throw new UcaException(code, $"drag not started: {reason}", retryable: true);
        Burst?.KeyDown(VkLeftButton);
        Send([Mouse(MOUSEEVENTF_LEFTDOWN)]);
        try
        {
            Thread.Sleep(60);
            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                Move(x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps);
                Thread.Sleep(12);
            }
            Thread.Sleep(40);
        }
        finally
        {
            // Even if a move failed midway (secure desktop, UIPI), the button must not stay down.
            try { Send([Mouse(MOUSEEVENTF_LEFTUP)]); Burst?.KeyUp(VkLeftButton); } catch (UcaException) { }
        }
    }

    static bool IsExtended(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
        or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0x2C or 0xA3 or 0xA5;

    static readonly Dictionary<string, ushort> Vk = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B,
        ["enter"] = 0x0D, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28, ["apps"] = 0x5D, ["capslock"] = 0x14,
        ["printscreen"] = 0x2C, ["pause"] = 0x13, ["numlock"] = 0x90, ["scrolllock"] = 0x91,
        [";"] = 0xBA, ["="] = 0xBB, ["plus"] = 0xBB, [","] = 0xBC, ["-"] = 0xBD, ["minus"] = 0xBD, ["."] = 0xBE,
        ["/"] = 0xBF, ["`"] = 0xC0, ["["] = 0xDB, ["\\"] = 0xDC, ["]"] = 0xDD, ["'"] = 0xDE,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD, ["mute"] = 0xAD,
        ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1, ["stop"] = 0xB2,
        ["browserback"] = 0xA6, ["browserforward"] = 0xA7,
    };

    static ushort VkFor(string key)
    {
        if (Vk.TryGetValue(key, out var v)) return v;
        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (key.Length is 2 or 3 && (key[0] is 'f' or 'F') && int.TryParse(key.AsSpan(1), out var f) && f is >= 1 and <= 24)
            return (ushort)(0x70 + f - 1);
        if (key.StartsWith("num", StringComparison.OrdinalIgnoreCase) && key.Length == 4 && char.IsDigit(key[3]))
            return (ushort)(0x60 + key[3] - '0');
        throw new UcaException(ErrorCodes.BadArgs, $"unknown key '{key}'");
    }
}
