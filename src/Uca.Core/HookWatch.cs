namespace Uca.Core;

/// <summary>
/// Are the low-level hooks still installed? Windows removes a hook silently (its callback missed LowLevelHooksTimeout,
/// a security tool unhooked it), one hook at a time, and then there is no idle gate, no shield and no physical-click
/// approval. Without a keyboard sink of its own (Raw Input looks like a keylogger to AV heuristics) UCA compares what
/// the system saw (GetLastInputInfo) with what each hook saw, per hook:
/// - the mouse hook: system input while the cursor moved, and no mouse event;
/// - the keyboard hook: system input while a key is down (GetAsyncKeyState), and no keyboard event.
/// Input that moves no cursor and holds no key proves nothing: precision-touchpad scrolling never reaches the mouse
/// hook (it goes to the app through DirectManipulation; live 2026-11-07, 183 false suspects in a day). Input the hooks
/// cannot see anyway (an elevated window in front, the secure desktop) does not count either. Pen and touch input were
/// not checked live.
/// </summary>
public sealed class HookWatch
{
    /// <summary>Samples (1 Hz) with evidence against one hook, and no event of it in between, before it is suspect.</summary>
    public const int SuspectSamples = 3;

    long _sysInput = long.MinValue, _mouse = -1, _kbd = -1;
    int _mouseEvidence, _kbdEvidence;

    public bool MouseSuspect { get; private set; }
    public bool KeyboardSuspect { get; private set; }
    public bool Suspect => MouseSuspect || KeyboardSuspect;
    /// <summary>The hooks under suspicion, for the log ("mouse", "keyboard", "mouse+keyboard"), or null.</summary>
    public string? Which => (MouseSuspect, KeyboardSuspect) switch
    {
        (true, true) => "mouse+keyboard", (true, false) => "mouse", (false, true) => "keyboard", _ => null,
    };

    /// <param name="sysLastInput">GetLastInputInfo on the TickCount64 timeline (long.MinValue if unknown).</param>
    /// <param name="mouseEvents">Mouse hook callbacks so far (every origin: UCA's own input counts too).</param>
    /// <param name="kbdEvents">Keyboard hook callbacks so far.</param>
    /// <param name="blind">An elevated window is in front or the input desktop is not the user's.</param>
    /// <param name="cursorMoved">The cursor is elsewhere than at the previous sample.</param>
    /// <param name="keyDown">A key is down now (GetAsyncKeyState).</param>
    /// <returns>"suspect" or "recovered" when <see cref="Suspect"/> changes, else null.</returns>
    public string? Sample(long sysLastInput, long mouseEvents, long kbdEvents, bool blind, bool cursorMoved, bool keyDown)
    {
        bool first = _mouse < 0;
        bool newInput = !first && sysLastInput > _sysInput && !blind;
        bool mouseSaw = !first && mouseEvents > _mouse, kbdSaw = !first && kbdEvents > _kbd;
        _sysInput = sysLastInput;
        (_mouse, _kbd) = (mouseEvents, kbdEvents);
        bool before = Suspect;
        MouseSuspect = Track(ref _mouseEvidence, MouseSuspect, mouseSaw, newInput && cursorMoved);
        KeyboardSuspect = Track(ref _kbdEvidence, KeyboardSuspect, kbdSaw, newInput && keyDown);
        return Suspect == before ? null : Suspect ? "suspect" : "recovered";
    }

    /// <summary>
    /// One hook: an event of it clears everything; a sample with evidence adds to it; any other sample (the user paused,
    /// scrolled, typed without the mouse) leaves the count as it is.
    /// </summary>
    static bool Track(ref int evidence, bool suspect, bool saw, bool evidenceNow)
    {
        if (saw) { evidence = 0; return false; }
        if (evidenceNow && evidence < SuspectSamples) evidence++;
        return suspect || evidence >= SuspectSamples;
    }
}
