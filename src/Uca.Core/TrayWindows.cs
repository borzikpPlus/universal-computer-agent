namespace Uca.Core;

/// <summary>
/// Windows hidden to the tray (SW_HIDE: Telegram, Discord, Slack). They keep their wN and are answered honestly
/// ("w5 hidden", not "-w5"); UCA never shows them: ShowWindow would put the window in front of the user.
/// </summary>
public static class TrayWindows
{
    /// <summary>Whether an invisible top-level window is tracked (listed with the Hidden flag).</summary>
    /// <param name="known">It already has a wN (it was seen while visible, or listed by observe all:true).</param>
    /// <param name="all">observe all:true: also app windows never seen visible (an app started straight to the tray).</param>
    /// <param name="appStyle">Caption, minimize box or WS_EX_APPWINDOW: a main window, not a hidden helper window.</param>
    /// <remarks>Only unowned, titled, non-tool windows: menus, popups and tooltips that apps hide instead of destroying
    /// stay reported as gone, as before.</remarks>
    public static bool Tracked(bool known, bool all, bool owned, bool titled, bool toolWindow, bool appStyle, string className)
    {
        if (owned || !titled || toolWindow || className is "#32768" or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;
        return known || (all && appStyle);
    }

    static bool IsQt(string cls) => cls.StartsWith("Qt", StringComparison.Ordinal) && cls.Contains("QWindow", StringComparison.Ordinal);
    static bool IsChromium(string cls) => cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal);

    /// <summary>Whether observe reads a hidden window's tree, and UCA's note about it (outside the untrusted block).</summary>
    public static (bool Read, string Note) ReadPlan(string className, string app)
    {
        // Qt's hide() marks every child invisible: the tree is empty and the open chat is closed (C3).
        if (IsQt(className))
            return (false, app == "telegram"
                ? "(hidden to tray: not readable; Telegram setting \"close to taskbar\" keeps it readable)\n"
                : "(hidden to tray: not readable until the user opens it)\n");
        // Electron/Chromium: whether a hidden renderer still answers truthfully is not verified yet (spike S16).
        if (IsChromium(className)) return (false, "(hidden to tray: not read until the user opens it)\n");
        return (true, "(hidden to tray: read-only; UCA never shows it)\n");
    }

    /// <summary>Every act needs the window on screen and showing it would interrupt the user: refused.</summary>
    public static void RefuseAct(WindowInfo? w)
    {
        if (w is not null && w.Has(WindowFlags.Hidden))
            throw new UcaException(ErrorCodes.WindowHidden,
                $"{w.Id} {w.App} is hidden to the tray; UCA never shows it. Ask the user to open it, or read it with observe");
    }
}

/// <summary>Window-level news between two listings of one session (the Δ line).</summary>
public static class WindowDelta
{
    /// <param name="prev">The session's previous listing by handle (hidden windows included).</param>
    /// <param name="now">The listing now, z-order, hidden windows included.</param>
    public static List<string> Parts(IReadOnlyDictionary<long, WindowInfo> prev, IReadOnlyList<WindowInfo> now, long prevFg, WindowInfo? fg)
    {
        var parts = new List<string>();
        var map = new HashSet<long>(now.Count);
        foreach (var w in now)
        {
            map.Add(w.Handle);
            bool hidden = w.Has(WindowFlags.Hidden);
            if (!prev.TryGetValue(w.Handle, out var p))
                parts.Add($"+{w.Id} {w.Kind} \"{Format.Clip(w.Title, 50)}\" {w.App}" + (hidden ? " hidden" : ""));
            else
            {
                // A window hidden to the tray keeps its ref: it is not gone.
                if (hidden && !p.Has(WindowFlags.Hidden)) parts.Add($"{w.Id} hidden");
                else if (!hidden && p.Has(WindowFlags.Hidden)) parts.Add($"{w.Id} shown");
                if (p.Title != w.Title) parts.Add($"~{w.Id} \"{Format.Clip(w.Title, 50)}\"");
            }
            if (w.Has(WindowFlags.Hung) && !(p?.Has(WindowFlags.Hung) ?? false)) parts.Add($"!{w.Id} HUNG");
        }
        foreach (var (h, p) in prev)
            if (!map.Contains(h)) parts.Add($"-{p.Id}");
        if (fg is not null && fg.Handle != prevFg) parts.Add($"fg={fg.Id}");
        return parts;
    }
}
