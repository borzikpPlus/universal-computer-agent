namespace Uca.Core;

/// <summary>One display. Number is its m-label: m1 = primary, the others left to right, then top to bottom.</summary>
public sealed record MonitorInfo(int Number, Rect Bounds, Rect WorkArea, int Dpi, bool Primary);

/// <summary>A monitor as the OS reports it, before numbering.</summary>
public readonly record struct RawMonitor(Rect Bounds, Rect WorkArea, int Dpi, bool Primary);

/// <summary>
/// The display configuration and its version. Captures are stamped with the version they were taken under: their
/// image-to-screen mapping holds only while monitors (bounds, scaling, primary) stay as they were. Work areas are not
/// part of it: a taskbar or appbar moving does not move any screen pixel.
/// </summary>
public sealed class Displays(Func<IReadOnlyList<RawMonitor>> enumerate)
{
    readonly Lock _lock = new();
    IReadOnlyList<MonitorInfo>? _monitors;
    int _version;

    /// <summary>
    /// Re-reads the monitors (cheap) and bumps the version when anything differs, so a change is caught even when no
    /// display message reached UCA.
    /// </summary>
    public (IReadOnlyList<MonitorInfo> Monitors, int Version) Current()
    {
        var fresh = Number(enumerate());
        lock (_lock)
        {
            if (_monitors is not null && !Same(_monitors, fresh)) _version++;
            _monitors = fresh;
            return (fresh, _version);
        }
    }

    static bool Same(IReadOnlyList<MonitorInfo> a, IReadOnlyList<MonitorInfo> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Bounds == p.Second.Bounds && p.First.Dpi == p.Second.Dpi && p.First.Primary == p.Second.Primary);

    /// <summary>WM_DISPLAYCHANGE and the like: a change and its undo between two reads must still stale old captures.</summary>
    public void Invalidate()
    {
        lock (_lock) _version++;
    }

    /// <summary>Refuses a capture-derived point taken under another display configuration.</summary>
    public void Check(int stamped, string what)
    {
        if (Current().Version != stamped)
            throw new UcaException(ErrorCodes.StaleRef,
                $"{what} is from before the displays changed (monitor, resolution or scaling); re-read the window or capture again");
    }

    /// <summary>
    /// A point relative to a window, recomputed from the window's live rect right before real input: it follows a moved
    /// window. A window closed or minimized (now = null), resized or rescaled (DPI) since is refused: its content may sit
    /// elsewhere, and the click would land on something the risk check never judged.
    /// </summary>
    public static (int X, int Y) Follow((int X, int Y) p, Rect then, Rect? now, string what)
    {
        if (now is not { IsEmpty: false } r)
            throw new UcaException(ErrorCodes.StaleRef, $"{what}: its window was closed or minimized since; re-read the window");
        if (r.W != then.W || r.H != then.H)
            throw new UcaException(ErrorCodes.StaleRef,
                $"{what}: its window was resized since ({then.W}x{then.H} -> {r.W}x{r.H}); re-read the window or capture again");
        return (p.X + r.X - then.X, p.Y + r.Y - then.Y);
    }

    public static List<MonitorInfo> Number(IEnumerable<RawMonitor> raw)
    {
        var ordered = raw.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y).ToList();
        return [.. ordered.Select((m, i) => new MonitorInfo(i + 1, m.Bounds, m.WorkArea, m.Dpi, m.Primary))];
    }

    /// <summary>The monitor showing most of the rect; the nearest one when it is on none (MONITOR_DEFAULTTONEAREST).</summary>
    public static MonitorInfo? MonitorOf(IReadOnlyList<MonitorInfo> monitors, Rect r)
    {
        MonitorInfo? best = null;
        long bestArea = 0;
        foreach (var m in monitors)
        {
            var i = m.Bounds.Intersect(r);
            long area = i.IsEmpty ? 0 : (long)i.W * i.H;
            if (area > bestArea) (best, bestArea) = (m, area);
        }
        if (best is not null) return best;
        var (cx, cy) = r.Center;
        return monitors.OrderBy(m => Distance(m.Bounds, cx, cy)).FirstOrDefault();
    }

    static long Distance(Rect b, int x, int y)
    {
        long dx = x < b.X ? b.X - x : x >= b.Right ? x - b.Right + 1 : 0;
        long dy = y < b.Y ? b.Y - y : y >= b.Bottom ? y - b.Bottom + 1 : 0;
        return dx * dx + dy * dy;
    }

    /// <summary>
    /// What a plain screen capture shows: the monitor of the first window given (the one the session works with, then
    /// the foreground one), else the primary. A whole multi-monitor desktop downscaled into one image is unreadable.
    /// </summary>
    public static MonitorInfo? CaptureMonitor(IReadOnlyList<MonitorInfo> monitors, params Rect?[] windows)
    {
        foreach (var w in windows)
            if (w is { IsEmpty: false } r && MonitorOf(monitors, r) is { } m) return m;
        return monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
    }
}
