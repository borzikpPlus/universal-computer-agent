namespace Uca.Core;

/// <summary>
/// Right before a real click, after the cursor moved there and before any button goes down: does the point reach the
/// target? WindowFromPoint alone is a conservative, inexact predictor (it looks through disabled and click-through
/// windows, misses capture and menu modes, races with layout), so a click it approves could still land in another
/// window, the user's own included. Pure: the Windows side supplies the facts.
/// </summary>
public static class HitTest
{
    /// <param name="Root">GA_ROOT of WindowFromPoint at the point (0 = nothing).</param>
    /// <param name="RootEnabled">IsWindowEnabled(Root): a window blocked by a modal dialog ignores the click.</param>
    /// <param name="Cover">The first window above the target (GW_HWNDPREV) whose bounds hold the point and that is not
    /// the target's own (0 = none).</param>
    /// <param name="MenuMode">The target's thread is in menu mode (GUI_INMENUMODE or GUI_POPUPMENUMODE).</param>
    /// <param name="MenuAtPoint">The point is on a menu window (#32768).</param>
    /// <param name="MoveSize">The target's thread is moving or sizing a window (GUI_INMOVESIZE).</param>
    /// <param name="ForeignCapture">The target's thread captured the mouse for a window other than the one at the point.</param>
    public readonly record struct Facts(nint Root, bool RootEnabled, nint Cover, bool MenuMode, bool MenuAtPoint, bool MoveSize,
        bool ForeignCapture);

    /// <summary>Why not to click (code and reason), or null when the click reaches the target.</summary>
    /// <param name="own">The target itself, a window it owns, or a window of its thread (its menus and popups).</param>
    /// <param name="name">How to name a window in the reason ("w12 telegram").</param>
    public static (string Code, string Reason)? Decide(Facts f, Func<nint, bool> own, Func<nint, string> name)
    {
        if (f.Root == 0) return (ErrorCodes.Occluded, "nothing of the target's is under the point");
        if (!own(f.Root)) return (ErrorCodes.Occluded, $"the point is covered by {name(f.Root)}");
        // WindowFromPoint looks through disabled and click-through windows that still sit on top.
        if (f.Cover != 0) return (ErrorCodes.Occluded, $"the point is covered by {name(f.Cover)}");
        if (!f.RootEnabled) return (ErrorCodes.AppBusy, "the window is blocked (a modal dialog of it is open)");
        if (f.MoveSize) return (ErrorCodes.AppBusy, "the app is moving or sizing a window");
        if (f.MenuMode && !f.MenuAtPoint) return (ErrorCodes.AppBusy, "a menu of the app is open; the click would only close it (key Esc first)");
        if (f.ForeignCapture) return (ErrorCodes.AppBusy, "the app holds the mouse for another window (a drag or press in progress)");
        return null;
    }
}
