namespace Uca.Core;

/// <summary>
/// Which ways to bring a window to the front, in order, before the last resort (AttachThreadInput). Pure: the Windows
/// side knows whose input the system saw last and which modifiers are physically down.
/// </summary>
public static class ActivationPlan
{
    /// <param name="ownsLastInput">UCA's own (marked) input is newer than the user's last: a plain SetForegroundWindow is
    /// allowed. Otherwise it is refused and flashes the taskbar button, for nothing.</param>
    /// <param name="modifierDown">Shift, Ctrl, Alt or Win is physically down: an injected Alt would join it (Alt+Shift
    /// switches the keyboard layout, Ctrl/Win+Alt is someone's hotkey, and with Alt held the user's own press is in
    /// effect anyway).</param>
    public static (bool Plain, bool Alt) Choose(bool ownsLastInput, bool modifierDown) => (ownsLastInput, !modifierDown);
}
