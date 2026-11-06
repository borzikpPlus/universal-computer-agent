namespace Uca.Core;

/// <summary>What one sampler minute was: idle cost measured only while the user is idle misses the costs that grow with
/// their activity (the mouse hook runs on every move, global WinEvents fire for every process).</summary>
public enum MinuteKind : byte
{
    /// <summary>No physical input and no UCA call.</summary>
    Idle,
    /// <summary>The user worked and UCA had no call: UCA's pure background cost while the PC is in use.</summary>
    UserActive,
    /// <summary>A UCA call ran (whatever the user did).</summary>
    Busy,
}

/// <summary>The WinEvent types UCA hooks, as stable journal names (callbacks per type).</summary>
public static class WinEventKinds
{
    public static readonly string[] Names =
    [
        "foreground", "popup_start", "popup_end", "dialog_start", "dialog_end", "min_start", "min_end",
        "create", "destroy", "show", "hide", "name", "cloaked", "uncloaked", "other",
        "element", // element events of watched Chromium/Firefox processes (P1.T19), counted by their own callback
    ];

    /// <summary>The slot of element events (their ids overlap the window events', so they never go through Slot).</summary>
    public const int Element = 15;

    public static int Count => Names.Length;

    /// <summary>Counter slot of an event id; cheap enough for the hook callback itself.</summary>
    public static int Slot(uint ev) => ev switch
    {
        0x3 => 0, 0x6 => 1, 0x7 => 2, 0x10 => 3, 0x11 => 4, 0x16 => 5, 0x17 => 6,
        0x8000 => 7, 0x8001 => 8, 0x8002 => 9, 0x8003 => 10, 0x800C => 11, 0x8017 => 12, 0x8018 => 13,
        _ => 14,
    };
}

/// <summary>Pause lengths in fixed microsecond buckets: counts only, so a window's histograms add up and compare.</summary>
public sealed class PauseHistogram
{
    /// <summary>Upper bounds (exclusive) of every bucket but the last, in µs; the last bucket is "50 ms or more".</summary>
    public static readonly long[] BoundsUs = [100, 250, 500, 1_000, 2_000, 5_000, 10_000, 50_000];

    readonly int[] _counts = new int[BoundsUs.Length + 1];
    public int Count { get; private set; }
    public long TotalUs { get; private set; }
    public long MaxUs { get; private set; }

    public void Note(long us)
    {
        if (us < 0) return;
        int i = 0;
        while (i < BoundsUs.Length && us >= BoundsUs[i]) i++;
        _counts[i]++;
        Count++;
        TotalUs += us;
        if (us > MaxUs) MaxUs = us;
    }

    public int[] Counts => (int[])_counts.Clone();
}

/// <summary>
/// Pairs the runtime's GCSuspendEEBegin and GCRestartEEEnd into pause lengths (the time managed threads stood still).
/// Fed by an EventListener on the runtime's dispatch thread and read by the sampler: thread-safe.
/// </summary>
public sealed class GcPauseTracker
{
    readonly Lock _lock = new();
    PauseHistogram _hist = new();
    List<PauseSpan> _spans = [];
    long _begin = -1;
    long _offset = long.MaxValue;

    /// <summary>Spans kept for the hook latency ledger between two takes; past it newer ones are dropped (a minute
    /// with that many pauses has bigger problems than which one a slow hook call overlapped).</summary>
    public const int MaxSpans = 1024;

    /// <param name="ticks">Event timestamp in <see cref="TimeSpan"/> ticks (100 ns).</param>
    /// <param name="receivedTicks">When the listener got the event, on the timeline the spans are wanted on (same unit).</param>
    public void Begin(long ticks, long? receivedTicks = null)
    {
        lock (_lock)
        {
            Received(ticks, receivedTicks);
            _begin = ticks;
        }
    }

    /// <summary>The pause ended; an end without its begin (listener started mid-pause) is ignored.</summary>
    public void End(long ticks, long? receivedTicks = null)
    {
        lock (_lock)
        {
            Received(ticks, receivedTicks);
            if (_begin < 0) return;
            long d = ticks - _begin;
            _begin = -1;
            if (d < 0) return;
            _hist.Note(d / 10);
            if (_spans.Count < MaxSpans) _spans.Add(new PauseSpan((ticks - d) / 10, ticks / 10));
        }
    }

    /// <summary>
    /// The correction <see cref="TakeSpans"/> adds to event timestamps, in µs; null before the first event with a receipt
    /// time. Event stamps are converted with a calibration that may be off by a clock tick (~15.6 ms: the runtime may
    /// take its UTC sync time from the coarse system clock). An event is never received before it happened, so the
    /// smallest receipt-minus-stamp seen is that error plus the fastest delivery: corrected stamps are late by at most
    /// that delivery time, whatever the calibration was.
    /// </summary>
    public long? OffsetUs { get { lock (_lock) return _offset == long.MaxValue ? null : _offset / 10; } }

    void Received(long ticks, long? receivedTicks)
    {
        if (receivedTicks is long r) _offset = Math.Min(_offset, r - ticks);
    }

    /// <summary>
    /// The pauses' spans in µs since the last call (the same 100 ns clock the events were given in, / 10), corrected by
    /// <see cref="OffsetUs"/> as estimated now.
    /// </summary>
    public List<PauseSpan> TakeSpans()
    {
        lock (_lock)
        {
            var s = _spans;
            _spans = [];
            if (_offset != long.MaxValue)
            {
                long o = _offset / 10;
                for (int i = 0; i < s.Count; i++) s[i] = new PauseSpan(s[i].BeginUs + o, s[i].EndUs + o);
            }
            return s;
        }
    }

    /// <summary>The pauses since the last call; a pause still open stays pending for the next window.</summary>
    public PauseHistogram Take()
    {
        lock (_lock)
        {
            var h = _hist;
            _hist = new PauseHistogram();
            return h;
        }
    }
}

/// <summary>Cumulative counters read once per sampler tick; the sampler turns them into per-window differences.</summary>
public sealed record ResourceReading
{
    /// <summary>Monotonic clock (Environment.TickCount64).</summary>
    public long Ms { get; init; }
    /// <summary>UCA's own CPU time, user + kernel.</summary>
    public long CpuMs { get; init; }
    /// <summary>Private bytes now (not a difference); negative when unreadable.</summary>
    public long PrivateBytes { get; init; } = -1;
    public int Gen2 { get; init; }
    public long HookMouse { get; init; }
    public long HookKeyboard { get; init; }
    /// <summary>WinEvent callbacks per <see cref="WinEventKinds"/> slot.</summary>
    public long[] WinEvents { get; init; } = new long[WinEventKinds.Count];
    /// <summary>The user's last physical input (same clock as <see cref="Ms"/>).</summary>
    public long LastUserInputMs { get; init; } = long.MinValue;
    /// <summary>When UCA's last call ended (same clock).</summary>
    public long LastCallEndMs { get; init; } = long.MinValue;
    public int CallsInFlight { get; init; }
}

/// <summary>
/// UCA's own resource cost, one journal entry per <see cref="MinutesPerWindow"/> minutes: CPU split by what the user and
/// UCA were doing each minute, private bytes, gen2 collections, GC pauses, hook and WinEvent callbacks. Numbers only.
/// </summary>
public sealed class ResourceSampler
{
    public const int MinuteMs = 60_000, MinutesPerWindow = 5;

    /// <summary>Every key <see cref="Tick"/> writes, in order: the journal schema, kept stable for the report.</summary>
    public static readonly string[] Keys =
    [
        "kind", "window_s", "cpu_ms", "cpu_ms_user", "cpu_ms_idle", "cpu_ms_busy", "min_user", "min_idle", "min_busy",
        "private_mb", "gen2", "gc_pauses", "gc_pause_ms", "gc_pause_max_us", "gc_hist",
        "hook_mouse", "hook_kbd", "hook_ps", "hook_ps_peak", "winevents", "winevent_ps", "winevent_ps_peak",
        "sampler_us", "sampler_pct",
    ];

    public GcPauseTracker Gc { get; } = new();

    ResourceReading _prev, _start;
    int _minutes;
    readonly long[] _cpu = new long[3];
    readonly int[] _mins = new int[3];
    double _hookPeak, _winEventPeak;
    long _selfUs;

    public ResourceSampler(ResourceReading first) => _prev = _start = first;

    /// <summary>What a minute was, from the readings at its start and end.</summary>
    public static MinuteKind Classify(ResourceReading from, ResourceReading to) =>
        // A call that ended within the minute (however short) or is still running makes it busy.
        to.CallsInFlight > 0 || to.LastCallEndMs > from.Ms ? MinuteKind.Busy
        : to.LastUserInputMs > from.Ms ? MinuteKind.UserActive
        : MinuteKind.Idle;

    /// <summary>
    /// One minute tick. <paramref name="selfUs"/> is the time the sampler itself spent since the previous tick (reading
    /// counters, app probes, journaling). Returns the window's journal entry every <see cref="MinutesPerWindow"/> ticks.
    /// </summary>
    public Dictionary<string, object?>? Tick(ResourceReading r, long selfUs)
    {
        var kind = Classify(_prev, r);
        long elapsed = Math.Max(1, r.Ms - _prev.Ms);
        _cpu[(int)kind] += Math.Max(0, r.CpuMs - _prev.CpuMs);
        _mins[(int)kind]++;
        _hookPeak = Math.Max(_hookPeak, PerSecond(r.HookMouse + r.HookKeyboard - _prev.HookMouse - _prev.HookKeyboard, elapsed));
        _winEventPeak = Math.Max(_winEventPeak, PerSecond(Sum(r.WinEvents) - Sum(_prev.WinEvents), elapsed));
        _selfUs += Math.Max(0, selfUs);
        _prev = r;
        if (++_minutes < MinutesPerWindow) return null;

        var e = Entry(_start, r, Gc.Take());
        _start = r;
        _minutes = 0;
        Array.Clear(_cpu);
        Array.Clear(_mins);
        _hookPeak = _winEventPeak = 0;
        _selfUs = 0;
        return e;
    }

    Dictionary<string, object?> Entry(ResourceReading a, ResourceReading b, PauseHistogram gc)
    {
        long ms = Math.Max(1, b.Ms - a.Ms);
        long hookMouse = b.HookMouse - a.HookMouse, hookKbd = b.HookKeyboard - a.HookKeyboard;
        var types = new Dictionary<string, long>();
        long events = 0;
        for (int i = 0; i < WinEventKinds.Count; i++)
        {
            long n = At(b.WinEvents, i) - At(a.WinEvents, i);
            events += n;
            if (n != 0) types[WinEventKinds.Names[i]] = n;
        }
        return new()
        {
            ["kind"] = "res",
            ["window_s"] = (ms + 500) / 1000,
            ["cpu_ms"] = Math.Max(0, b.CpuMs - a.CpuMs),
            ["cpu_ms_user"] = _cpu[(int)MinuteKind.UserActive],
            ["cpu_ms_idle"] = _cpu[(int)MinuteKind.Idle],
            ["cpu_ms_busy"] = _cpu[(int)MinuteKind.Busy],
            ["min_user"] = _mins[(int)MinuteKind.UserActive],
            ["min_idle"] = _mins[(int)MinuteKind.Idle],
            ["min_busy"] = _mins[(int)MinuteKind.Busy],
            ["private_mb"] = b.PrivateBytes < 0 ? null : Mb(b.PrivateBytes),
            ["gen2"] = b.Gen2 - a.Gen2,
            ["gc_pauses"] = gc.Count,
            ["gc_pause_ms"] = Math.Round(gc.TotalUs / 1000.0, 1),
            ["gc_pause_max_us"] = gc.MaxUs,
            ["gc_hist"] = gc.Counts,
            ["hook_mouse"] = hookMouse,
            ["hook_kbd"] = hookKbd,
            ["hook_ps"] = Math.Round(PerSecond(hookMouse + hookKbd, ms), 2),
            ["hook_ps_peak"] = Math.Round(_hookPeak, 2),
            ["winevents"] = types,
            ["winevent_ps"] = Math.Round(PerSecond(events, ms), 2),
            ["winevent_ps_peak"] = Math.Round(_winEventPeak, 2),
            ["sampler_us"] = _selfUs,
            ["sampler_pct"] = SelfPercent(_selfUs, ms),
        };
    }

    /// <summary>The sampler's own share of one core over the window, in percent (the budget is 0.05%).</summary>
    public static double SelfPercent(long selfUs, long windowMs) => Math.Round(selfUs / 10.0 / Math.Max(1, windowMs), 5);

    public static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

    static double PerSecond(long n, long ms) => Math.Max(0, n) * 1000.0 / Math.Max(1, ms);
    static long At(long[] a, int i) => i < a.Length ? a[i] : 0;
    static long Sum(long[] a) { long s = 0; foreach (var v in a) s += v; return s; }
}

/// <summary>A target process's CPU time and private bytes at one moment.</summary>
public readonly record struct ProcSample(long Ms, long CpuMs, long PrivateBytes, long AgeMs);

/// <summary>
/// First contact with an app: UI Automation may wake its accessibility engine (Chromium builds a whole tree), a cost
/// paid by the app, not by UCA. Sampled just before UCA first reads it, then again <see cref="AfterMs"/> later.
/// </summary>
public sealed class AppProbes
{
    public const int AfterMs = 60_000;
    /// <summary>At most this many probes wait for their second sample: bounds the open process handles.</summary>
    public const int MaxPending = 16;
    /// <summary>Pids remembered; when full the set starts over (a re-probe is harmless, unbounded growth is not).</summary>
    public const int MaxSeen = 4096;

    public static readonly string[] Keys =
    [
        "kind", "app", "class", "after_s", "gone", "cpu_ms", "cpu_pct_before", "cpu_pct_after", "private_mb_before", "private_mb_after",
        "private_mb_delta",
    ];

    readonly Lock _lock = new();
    readonly HashSet<long> _seen = [];
    int _pending;

    /// <summary>
    /// True once per process (and claims a pending slot): the caller samples it now and calls <see cref="Done"/> after
    /// the second sample. A pid seen before, or all slots busy, is false. A pid reused by a new process within one
    /// daemon run is not probed again.
    /// </summary>
    public bool FirstContact(long pid)
    {
        if (pid <= 0) return false;
        lock (_lock)
        {
            if (_seen.Contains(pid) || _pending >= MaxPending) return false;
            if (_seen.Count >= MaxSeen) _seen.Clear();
            _seen.Add(pid);
            _pending++;
            return true;
        }
    }

    /// <summary>Releases the slot <see cref="FirstContact"/> claimed.</summary>
    public void Done() { lock (_lock) _pending = Math.Max(0, _pending - 1); }

    /// <summary>The probe's journal entry; <paramref name="after"/> is null when the process exited meanwhile.</summary>
    public static Dictionary<string, object?> Entry(string app, AppClass cls, ProcSample before, ProcSample? after)
    {
        var e = new Dictionary<string, object?>
        {
            ["kind"] = "app_probe",
            ["app"] = app,
            ["class"] = cls.ToString().ToLowerInvariant(),
            // Lifetime average before UCA touched it: the baseline the minute after is compared with.
            ["cpu_pct_before"] = Pct(before.CpuMs, before.AgeMs),
            ["private_mb_before"] = before.PrivateBytes < 0 ? null : ResourceSampler.Mb(before.PrivateBytes),
        };
        if (after is not { } a)
        {
            e["gone"] = true;
            return e;
        }
        long ms = Math.Max(1, a.Ms - before.Ms);
        long cpu = Math.Max(0, a.CpuMs - before.CpuMs);
        e["after_s"] = (ms + 500) / 1000;
        e["cpu_ms"] = cpu;
        e["cpu_pct_after"] = Pct(cpu, ms);
        e["private_mb_after"] = a.PrivateBytes < 0 ? null : ResourceSampler.Mb(a.PrivateBytes);
        e["private_mb_delta"] = a.PrivateBytes < 0 || before.PrivateBytes < 0 ? null : ResourceSampler.Mb(a.PrivateBytes - before.PrivateBytes);
        return e;
    }

    /// <summary>Share of one core, percent; null without a time base.</summary>
    static double? Pct(long cpuMs, long ms) => ms <= 0 ? null : Math.Round(cpuMs * 100.0 / ms, 2);
}
