namespace Uca.Core;

/// <summary>
/// P2.T17: the last actions UCA performed, for the tray menu. Memory only (never written anywhere), and no typed
/// text: an entry holds the action name, the app, the window (or tab) title and the outcome.
/// </summary>
public sealed class RecentActions(int capacity = 50)
{
    public readonly record struct Entry(DateTime At, string Action, string? App, string? Title, bool Ok, string? Code = null);

    readonly Lock _lock = new();
    readonly Queue<Entry> _q = new();

    public void Add(Entry e)
    {
        lock (_lock)
        {
            _q.Enqueue(e);
            while (_q.Count > capacity) _q.Dequeue();
        }
    }

    /// <summary>Newest first.</summary>
    public Entry[] Snapshot()
    {
        lock (_lock)
        {
            var a = _q.ToArray();
            Array.Reverse(a);
            return a;
        }
    }
}

/// <summary>P2.T17: the tray's texts.</summary>
public static class TrayText
{
    /// <summary>NotifyIcon.Text's limit on the oldest runtimes; longer text throws there.</summary>
    public const int TooltipMax = 63;

    public static string Tooltip(bool disabled, bool busy, string? current) =>
        disabled ? "UCA: управление отключено"
        : !busy ? "UCA: готов"
        : Format.Clip("UCA: " + (current ?? "агент работает"), TooltipMax);

    /// <summary>What the tooltip names while an action runs: the action and the app it is on.</summary>
    public static string Current(string action, string? app) => string.IsNullOrEmpty(app) ? action : $"{action} · {app}";

    /// <summary>One menu line: time, action, app, title, and the error code of a failed one. "&amp;" is doubled (menu mnemonics).</summary>
    public static string MenuLine(RecentActions.Entry e)
    {
        var line = $"{e.At:HH:mm:ss}  {e.Action}";
        if (!string.IsNullOrEmpty(e.App)) line += "  " + Format.Clip(e.App, 40);
        if (!string.IsNullOrEmpty(e.Title)) line += "  — " + Format.Clip(e.Title, 60);
        if (!e.Ok) line += "  ✗ " + (e.Code ?? "ошибка");
        return line.Replace("&", "&&");
    }
}
