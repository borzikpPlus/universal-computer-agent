namespace Uca.Core;

/// <summary>
/// Windows hidden to the tray (SW_HIDE: Telegram, Discord, Slack). They keep their wN and are answered honestly
/// ("w5 hidden", not "-w5"); UCA never shows them: ShowWindow would put the window in front of the user.
/// </summary>
public static class TrayWindows
{
    /// <summary>Whether an invisible top-level window is tracked (listed with the Hidden flag).</summary>
    /// <param name="known">It already has a wN that was minted or used while the window was visible.</param>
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

    /// <summary>Whether a wN entry still names the window that now has its handle: Windows reuses handle values and
    /// PIDs, so after an app restart the same pair can name a new window. A start time of 0 is unreadable: not compared.</summary>
    public static bool SameWindow(uint entryPid, long entryStarted, uint pid, long started) =>
        entryPid == pid && (entryStarted == 0 || started == 0 || entryStarted == started);

    /// <summary>A saved window-ids.json row {handle, pid, id[, started[, seen]]}: whether it still names the window
    /// that has its handle now. Rows without the seen field come from builds that minted ids for visible windows only.</summary>
    public static bool Restorable(long[] row, uint pid, long started, out bool seen)
    {
        seen = row.Length < 5 || row[4] != 0;
        return row.Length >= 3 && SameWindow((uint)row[1], row.Length >= 4 ? row[3] : 0, pid, started);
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

    /// <summary>Reads outside observe (act read, wait/exists conditions) follow <see cref="ReadPlan"/> too.</summary>
    public static void RefuseRead(WindowInfo? w)
    {
        if (w is not null && w.Has(WindowFlags.Hidden) && !ReadPlan(w.ClassName, w.App).Read)
            throw new UcaException(ErrorCodes.WindowHidden,
                $"{w.Id} {w.App} is hidden to the tray and not readable until the user opens it");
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
            // Reported hung before: it answers again, the agent may go on with it (P2.T6).
            else if (!w.Has(WindowFlags.Hung) && p?.Has(WindowFlags.Hung) == true) parts.Add($"{w.Id} responding");
        }
        foreach (var (h, p) in prev)
            if (!map.Contains(h)) parts.Add($"-{p.Id}");
        // A window hiding itself can hold the foreground for a moment: not news, it is not on screen.
        if (fg is not null && !fg.Has(WindowFlags.Hidden) && fg.Handle != prevFg) parts.Add($"fg={fg.Id}");
        return parts;
    }
}
