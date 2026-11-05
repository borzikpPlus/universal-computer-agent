namespace Uca.Core;

/// <summary>
/// What the R3 confirmation dialog decides, kept out of the window code so it can be tested without a desktop.
/// The dialog never takes focus (the user's typing keeps going to their own window) and only a physical click approves.
/// </summary>
public static class ConfirmGate
{
    /// <summary>A click already on its way when the dialog popped up under the cursor must not approve it.</summary>
    public const int ArmMs = 700;
    /// <summary>The hook's physical press must be the one that produced this button-up, not an old one.</summary>
    public const int FreshMs = 1500;

    public const long ExNoActivate = 0x08000000, ExAppWindow = 0x40000, ExToolWindow = 0x80, ExTopmost = 0x8;
    /// <summary>WM_MOUSEACTIVATE and its "deliver the click, do not activate" answer.</summary>
    public const int WmMouseActivate = 0x21, MaNoActivate = 3;

    /// <summary>
    /// Extended style of the dialog: on top and never activated (shown, clicked or not), yet still a taskbar button to
    /// flash. Topmost comes from the style, not from WinForms' TopMost, whose SetWindowPos would activate the window.
    /// </summary>
    public static long ExStyle(long baseExStyle) => (baseExStyle | ExNoActivate | ExAppWindow | ExTopmost) & ~ExToolWindow;

    /// <summary>
    /// A button-up on "Разрешить" approves only when the low-level hook saw a non-injected press on that button
    /// (pressInsideAllow, from the hook's own coordinates) recently, and pressed after the dialog had been armed.
    /// Injected input never updates the hook's physical press, so it can never satisfy this.
    /// </summary>
    public static bool IsPhysicalApproval(long now, long physicalPressTick, long shownTick, bool pressInsideAllow) =>
        pressInsideAllow && now - physicalPressTick < FreshMs && physicalPressTick - shownTick >= ArmMs;
}
