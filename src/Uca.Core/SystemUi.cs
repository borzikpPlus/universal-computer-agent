using System.Text;

namespace Uca.Core;

/// <summary>
/// P3.T11: observe {target:"system"}: what the taskbar shows, read-only. An allowlist measured on build 26200: the app
/// buttons (running and pinned apps) and the tray icons on show (network, sound, battery, input language, clock,
/// apps' notification icons). Icons hidden behind the "^" overflow are not read: that window exists only once it is
/// opened, and this never opens anything. Lines carry no refs, so nothing here can be clicked through them. Names come
/// from apps (any app sets its tray tooltip): the caller fences them as untrusted.
/// </summary>
public static class SystemUi
{
    public readonly record struct Item(string ClassName, string AutomationId, string Name);

    const string AppButton = "Taskbar.TaskListButtonAutomationPeer";

    /// <summary>The kind of an allowed item, null for anything else (the Start and show-desktop buttons, the overflow
    /// chevron, panes, images).</summary>
    public static string? Kind(Item i) =>
        i.ClassName == AppButton ? "app"
        : i.ClassName.StartsWith("SystemTray.", StringComparison.Ordinal) && i.AutomationId is "SystemTrayIcon" or "NotifyItemIcon"
          && i.ClassName is not "SystemTray.ShowDesktopButton" && !IsOverflowChevron(i) ? "tray"
        : null;

    /// <summary>The "^" that opens the hidden icons: a SystemTrayIcon button too, told apart by having no state of its own.</summary>
    static bool IsOverflowChevron(Item i) => i.ClassName == "SystemTray.NormalButton" && i.AutomationId == "SystemTrayIcon"
        && i.Name is "Показать скрытые значки" or "Show hidden icons";

    public static string Render(IEnumerable<Item> items, int taskbars)
    {
        var apps = new List<string>();
        var tray = new List<string>();
        var seen = new HashSet<string>();
        foreach (var i in items)
        {
            var name = Format.Clip(i.Name, 120);
            if (name.Length == 0 || Kind(i) is not { } kind || !seen.Add(kind + name)) continue; // a second taskbar repeats the apps
            (kind == "app" ? apps : tray).Add(name);
        }
        var sb = new StringBuilder();
        sb.Append("system: taskbar").Append(taskbars > 1 ? $" ({taskbars} monitors)" : "").Append(", read-only\n");
        if (taskbars == 0) return sb.Append("(no taskbar found: Explorer is not running, or the taskbar is hidden)\n").ToString();
        sb.Append("apps:\n");
        foreach (var a in apps) sb.Append("- ").Append(a).Append('\n');
        if (apps.Count == 0) sb.Append("(none)\n");
        sb.Append("tray:\n");
        foreach (var t in tray) sb.Append("- ").Append(t).Append('\n');
        if (tray.Count == 0) sb.Append("(none)\n");
        sb.Append("(icons behind the hidden-icons arrow are not read: that would open it)\n");
        return sb.ToString();
    }
}
