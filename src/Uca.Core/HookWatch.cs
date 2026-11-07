namespace Uca.Core;

/// <summary>
/// Are the low-level hooks still installed? Windows removes a hook silently (its callback missed LowLevelHooksTimeout,
/// a security tool unhooked it), and then there is no idle gate, no shield and no physical-click approval. Without a
/// keyboard sink of its own (Raw Input looks like a keylogger to AV heuristics) UCA compares what the system saw
/// (GetLastInputInfo) with what its hooks saw: input the system took but the hooks did not, sample after sample, is
/// suspect. Input the hooks cannot see anyway (an elevated window in front, the secure desktop) does not count, and
/// neither does input that moved no cursor: precision-touchpad scrolling never reaches the mouse hook (it goes to the
/// app through DirectManipulation; live 2026-11-07, 183 false suspects in a day). A moving cursor always passes the
/// mouse hook, so a hook that is really gone shows at the user's next mouse move; keys alone do not prove it.
/// </summary>
public sealed class HookWatch
{
    /// <summary>Unseen input this long (consecutive samples) before the hooks are suspect.</summary>
    public const int SuspectMs = 1500;

    long _sysInput = long.MinValue, _hookEvents = -1, _silentSince = -1;

    public bool Suspect { get; private set; }

    /// <param name="sysLastInput">GetLastInputInfo on the TickCount64 timeline.</param>
    /// <param name="hookEvents">Hook callbacks so far (mouse + keyboard, every origin: UCA's own input counts too).</param>
    /// <param name="blind">An elevated window is in front or the input desktop is not the user's.</param>
    /// <param name="cursorMoved">The cursor is elsewhere than at the previous sample.</param>
    /// <returns>"suspect" or "recovered" on a change, else null.</returns>
    public string? Sample(long now, long sysLastInput, long hookEvents, bool blind, bool cursorMoved)
    {
        bool first = _hookEvents < 0;
        bool newInput = !first && sysLastInput > _sysInput;
        bool hooksSaw = !first && hookEvents > _hookEvents;
        _sysInput = sysLastInput;
        _hookEvents = hookEvents;
        if (hooksSaw)
        {
            _silentSince = -1;
            if (!Suspect) return null;
            Suspect = false;
            return "recovered";
        }
        // Nothing new, input the hooks could not have seen, or input that moved no cursor: the evidence starts over.
        if (!newInput || blind || !cursorMoved)
        {
            _silentSince = -1;
            return null;
        }
        if (_silentSince < 0) _silentSince = now;
        if (Suspect || now - _silentSince < SuspectMs) return null;
        Suspect = true;
        return "suspect";
    }
}
