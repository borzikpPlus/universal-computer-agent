namespace Uca.Core;

/// <summary>Whose activity one hook event is, for "is the user active" (not for the shield, which holds physical input only).</summary>
public enum InputActivity : byte
{
    /// <summary>UCA's own marked input, its replay of held input included: never the user.</summary>
    None,
    /// <summary>The user: physical input, or injected input nobody marked (on-screen keyboard, voice typing, remote tools).</summary>
    User,
    /// <summary>Unmarked injected input while UCA's own pattern call runs: in-process UIA/MSAA proxies inject it themselves.</summary>
    Unattributed,
}

/// <summary>Whether a burst may start now.</summary>
public enum Admission : byte { Admit, Wait, Refuse }

/// <param name="Reason">Why not (Wait/Refuse): phrased to follow "but ...".</param>
public readonly record struct PresenceVerdict(Admission Admission, string? Code, string Reason)
{
    public static readonly PresenceVerdict Admitted = new(Admission.Admit, null, "");
}

/// <summary>What the Windows side sees right before a burst.</summary>
/// <param name="IdleMs">Since the user's last activity (<see cref="InputActivity.User"/>).</param>
/// <param name="Held">A key or button the user still holds (from <see cref="HeldInputs.FirstHeld"/>), or null.</param>
/// <param name="ElevatedForeground">An administrator window is in front: the hooks cannot see the input going to it.</param>
/// <param name="OnInputDesktop">The default desktop takes input (false: locked, UAC prompt, Ctrl+Alt+Del screen).</param>
/// <param name="InputHelper">A visible on-screen keyboard, touch keyboard, voice typing or IME candidate window, or null.</param>
/// <param name="Notification">SHQueryUserNotificationState: a full-screen game, video or presentation, a screen saver.</param>
public readonly record struct PresenceFacts(long IdleMs, string? Held, bool ElevatedForeground, bool OnInputDesktop, string? InputHelper,
    UserNotification Notification = UserNotification.AcceptsNotifications);

/// <summary>QUERY_USER_NOTIFICATION_STATE values.</summary>
public enum UserNotification
{
    Unknown = 0,
    /// <summary>A screen saver runs, the session is locked or switched away.</summary>
    NotPresent = 1,
    /// <summary>A full-screen app is in front (a borderless game, a video, a browser in F11).</summary>
    Busy = 2,
    /// <summary>A Direct3D exclusive full-screen app (a game): it minimizes when it loses the focus.</summary>
    D3DFullScreen = 3,
    /// <summary>Presentation Settings are on (a slideshow).</summary>
    Presentation = 4,
    AcceptsNotifications = 5,
    QuietTime = 6,
    App = 7,
}

/// <summary>
/// Burst admission without trusting the hooks blindly. The hooks miss input to elevated windows and to the secure
/// desktop, they cannot tell an on-screen keyboard's keys from anyone else's, and a key whose release they missed
/// would look held forever. So each doubt has its own answer: wait while the evidence says the user is (or may be)
/// active, refuse while they type through a helper UCA's input would collide with.
/// </summary>
public static class Presence
{
    public const int IdleBeforeBurstMs = 1000;

    /// <summary>How long after UCA's own injection the system's last-input time is still taken for UCA's.</summary>
    public const int OwnInputSlackMs = 250;

    /// <summary>
    /// The user's last input: what the hooks judged as theirs, or newer input the system took (GetLastInputInfo) while
    /// the hooks saw nothing at all and UCA injected nothing. The hooks miss some of the user's input: precision-touchpad
    /// scrolling reaches the app through DirectManipulation, never through the low-level mouse hook (live 2026-11-07:
    /// 11 s of two-finger scrolling, not one hook event), so the user looked idle while scrolling. Everything the hooks
    /// did see (UCA's own input, proxies' injections, sensor jitter they filter) keeps its own judgement: the system's
    /// time counts only past <see cref="OwnInputSlackMs"/> after the hooks' last event and UCA's last injection (input
    /// reaches the system a moment after the hook chain).
    /// </summary>
    /// <param name="hooksLast">The hooks' last user activity (<see cref="InputActivity.User"/>).</param>
    /// <param name="systemLast">GetLastInputInfo on the same timeline (any input, any origin); long.MinValue if unknown.</param>
    /// <param name="seenLast">The hooks' last event of any kind and origin.</param>
    /// <param name="ownLast">When UCA last injected anything.</param>
    public static long UserLastInput(long hooksLast, long systemLast, long seenLast, long ownLast) =>
        systemLast > hooksLast && systemLast > Math.Max(seenLast, ownLast) + OwnInputSlackMs ? systemLast : hooksLast;

    public static InputActivity Attribute(InputOrigin origin, bool inPatternCall) => origin switch
    {
        InputOrigin.Physical => InputActivity.User,
        InputOrigin.UcaMarked => InputActivity.None,
        _ => inPatternCall ? InputActivity.Unattributed : InputActivity.User,
    };

    public static PresenceVerdict Decide(in PresenceFacts f, int idleNeededMs = IdleBeforeBurstMs)
    {
        // Locked or on a secure desktop: SendInput cannot reach anything, and the user may be typing a password there.
        if (!f.OnInputDesktop) return Wait("the screen was locked or on a secure desktop (UAC, Ctrl+Alt+Del)");
        // Injected input would end the screen saver: the user is away, nothing to collide with, but nothing to show them.
        if (f.Notification == UserNotification.NotPresent) return Wait("the screen saver was on or the session was away");
        // Taking the focus would pull a game out of full screen or stop a slideshow; background actions still work.
        if (f.Notification is UserNotification.Busy or UserNotification.D3DFullScreen or UserNotification.Presentation)
            return new(Admission.Refuse, ErrorCodes.UserBusy,
                $"the user is in a full-screen {(f.Notification == UserNotification.Presentation ? "presentation" : "app (a game or video)")}: this step needs the real keyboard/mouse and would pull it out. Background (pattern) actions still work; retry later or ask them");
        if (f.InputHelper is { } h)
            return new(Admission.Refuse, ErrorCodes.UserBusy,
                $"the user is typing through the {h}: UCA's keys would mix with theirs. Wait until it is closed or ask them");
        // Their input to it is invisible to the hooks, so "idle" proves nothing while it is in front.
        if (f.ElevatedForeground) return Wait("an administrator window stayed in front (UCA cannot see the user's input to it)");
        if (f.Held is { } k) return Wait($"the user kept {k} held down");
        if (f.IdleMs < idleNeededMs) return Wait("the user kept typing/moving");
        return PresenceVerdict.Admitted;
    }

    static PresenceVerdict Wait(string reason) => new(Admission.Wait, ErrorCodes.UserActive, reason);

    /// <summary>
    /// Names a window through which the user is entering text right now (it has to be visible and uncloaked: the
    /// Windows side checks that), or null. Class names as the shells and IMEs register them.
    /// </summary>
    public static string? InputHelperName(string className, string app)
    {
        if (app == "osk" || className == "OSKMainClass") return "on-screen keyboard";
        if (className == "IPTip_Main_Window") return "touch keyboard";
        // Windows 11 hosts the touch keyboard, voice typing and the emoji panel here; its window is cloaked while unused.
        if (app == "textinputhost") return "touch keyboard or voice typing";
        if (app == "voiceaccess") return "voice access";
        // Candidate lists of the Chinese/Japanese/Korean IMEs (TSF and the newer Microsoft IMEs).
        if (className.Contains("Candidate", StringComparison.OrdinalIgnoreCase)
            && (className.Contains("IME", StringComparison.Ordinal) || app is "ctfmon" or "imebroker"))
            return "IME candidate window";
        return null;
    }
}

/// <summary>
/// What the user holds down, from the hooks, without trusting them to see every release: Ctrl+Alt+Del, a lock or an
/// elevated window swallows releases, and a key would then look held forever and block every burst. A held entry
/// expires after <see cref="ExpireMs"/> without any input event (a held key auto-repeats; the user's other keys and
/// mouse moves keep a held modifier or button alive). OnKey/OnButton/OnEvent run inside the hooks: no allocation.
/// </summary>
public sealed class HeldInputs(Func<long>? clock = null)
{
    public const int ExpireMs = 5000;

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    // Tick of the latest event while down; 0 = up. Keys by VK, buttons by ShieldState's slots (L, R, M, X1, X2).
    readonly long[] _keys = new long[256];
    readonly long[] _buttons = new long[ShieldState.Buttons];
    int _count;

    public void OnKey(uint vk, bool down) { lock (_lock) Set(_keys, (int)(vk & 0xFF), down); }

    public void OnButton(int button, bool down) { if (button >= 0) lock (_lock) Set(_buttons, button, down); }

    /// <summary>Any other input event (a mouse move): keeps what is still fresh alive.</summary>
    public void OnEvent() { lock (_lock) Refresh(_clock()); }

    void Set(long[] slots, int i, bool down)
    {
        long now = _clock();
        Refresh(now);
        if (down && slots[i] == 0) _count++;
        else if (!down && slots[i] != 0) _count--;
        slots[i] = down ? now : 0;
    }

    // An entry fresh when this event came stays held (and fresh); one that went stale meanwhile is dropped for good.
    void Refresh(long now)
    {
        if (_count == 0) return;
        Refresh(_keys, now);
        Refresh(_buttons, now);
    }

    void Refresh(long[] slots, long now)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] == 0) continue;
            if (now - slots[i] > ExpireMs) { slots[i] = 0; _count--; }
            else slots[i] = now;
        }
    }

    /// <summary>The first key or button still held and fresh, for a reason text ("Ctrl", "the left mouse button"), or null.</summary>
    public string? FirstHeld()
    {
        lock (_lock)
        {
            if (_count == 0) return null;
            long now = _clock();
            for (int b = 0; b < _buttons.Length; b++)
                if (_buttons[b] != 0 && now - _buttons[b] <= ExpireMs) return ButtonNames[b];
            for (int vk = 0; vk < 256; vk++)
                if (_keys[vk] != 0 && now - _keys[vk] <= ExpireMs) return KeyName(vk);
            return null;
        }
    }

    /// <summary>
    /// Drops what the system says is up. Only meaningful when the foreground has UCA's integrity level and the input
    /// desktop is ours (the caller checks): otherwise GetAsyncKeyState does not see the user's keys either.
    /// </summary>
    /// <param name="isDown">GetAsyncKeyState by VK.</param>
    /// <param name="swapped">SM_SWAPBUTTON: GetAsyncKeyState reads physical buttons, the hooks report logical ones.</param>
    public void Reconcile(Func<int, bool> isDown, bool swapped)
    {
        lock (_lock)
        {
            if (_count == 0) return;
            for (int vk = 0; vk < 256; vk++)
                if (_keys[vk] != 0 && !isDown(vk)) { _keys[vk] = 0; _count--; }
            for (int b = 0; b < _buttons.Length; b++)
                if (_buttons[b] != 0 && !isDown(ButtonVk(b, swapped))) { _buttons[b] = 0; _count--; }
        }
    }

    /// <summary>Lock, desktop switch, return from an elevated foreground: what the hooks saw before means nothing now.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_keys);
            Array.Clear(_buttons);
            _count = 0;
        }
    }

    /// <summary>The VK GetAsyncKeyState knows a button slot by (VK_LBUTTON 1, RBUTTON 2, MBUTTON 4, XBUTTON1 5, XBUTTON2 6).</summary>
    public static int ButtonVk(int button, bool swapped) => button switch
    {
        0 => swapped ? 0x02 : 0x01,
        1 => swapped ? 0x01 : 0x02,
        2 => 0x04,
        3 => 0x05,
        _ => 0x06,
    };

    static readonly string[] ButtonNames =
        ["the left mouse button", "the right mouse button", "the middle mouse button", "mouse button X1", "mouse button X2"];

    static string KeyName(int vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => "Shift",
        0x11 or 0xA2 or 0xA3 => "Ctrl",
        0x12 or 0xA4 or 0xA5 => "Alt",
        0x5B or 0x5C => "Win",
        _ => $"key 0x{vk:X2}",
    };
}
