namespace Uca.Core;

/// <summary>
/// What a latency sample measures. KBDLLHOOKSTRUCT.time is a tick count with 15.6 ms steps, far too coarse for the
/// hook's 1 ms p99 target, so every meter uses the performance counter (QPC, Stopwatch.GetTimestamp).
/// </summary>
public enum LatencyMeter : byte
{
    /// <summary>Hook callback entry to exit, CallNextHookEx included: what Windows waits for. The hooks installed before
    /// UCA's (other software's) run inside that call, synchronously.</summary>
    Callback,
    /// <summary>A message posted to the hook thread to when its pump handles it. Also catches what the callback cannot
    /// see: a thread held at the native-to-managed transition (a GC pause) delays the callback before it starts.</summary>
    Pump,
    /// <summary>SendInput of a QPC-stamped test event to its arrival in the hook (fixture mode only).</summary>
    EndToEnd,
    /// <summary>UCA's own part of <see cref="Callback"/>: entry until CallNextHookEx (or the hold/swallow return).</summary>
    Own,
}

/// <summary>
/// Microsecond latencies in fixed buckets, cumulative and written by one thread (the hook thread) without locks or
/// allocation; another thread reads it and takes differences, like the hook call counters.
/// </summary>
public sealed class LatencyCounter
{
    /// <summary>Upper bounds (exclusive) of every bucket but the last, in µs; the last bucket is "50 ms or more".
    /// 16 ms is one frame at 60 Hz: a pause past it is one the user can see the cursor stall for.</summary>
    public static readonly long[] BoundsUs = [10, 25, 50, 100, 250, 500, 1_000, 2_000, 5_000, 16_000, 50_000];

    readonly long[] _counts = new long[BoundsUs.Length + 1];
    long _count, _totalUs, _maxUs;

    public static int Bucket(long us)
    {
        int i = 0;
        while (i < BoundsUs.Length && us >= BoundsUs[i]) i++;
        return i;
    }

    /// <summary>One sample (writer thread only). Negative values (a clock read out of order) are dropped.</summary>
    public void Note(long us)
    {
        if (us < 0) return;
        _counts[Bucket(us)]++;
        _totalUs += us;
        if (us > Volatile.Read(ref _maxUs)) Volatile.Write(ref _maxUs, us);
        Volatile.Write(ref _count, _count + 1);
    }

    /// <summary>The cumulative counts, and the largest sample since the previous read (the max starts over). A sample
    /// written during the read may show in one field and not yet in another: off by one in a window of thousands.</summary>
    public LatencyReading Read()
    {
        long n = Volatile.Read(ref _count);
        var c = new long[_counts.Length];
        for (int i = 0; i < c.Length; i++) c[i] = Volatile.Read(ref _counts[i]);
        return new LatencyReading(c, n, Volatile.Read(ref _totalUs), Interlocked.Exchange(ref _maxUs, 0));
    }
}

/// <summary>One read of a <see cref="LatencyCounter"/>, or the difference of two (one window's samples).</summary>
public readonly record struct LatencyReading(long[] Counts, long Count, long TotalUs, long MaxUs)
{
    public static LatencyReading Empty => new(new long[LatencyCounter.BoundsUs.Length + 1], 0, 0, 0);

    /// <summary>The samples after <paramref name="earlier"/> up to this one; the max is this read's own (it was reset).</summary>
    public LatencyReading Since(LatencyReading earlier)
    {
        var c = new long[Counts.Length];
        for (int i = 0; i < c.Length; i++) c[i] = Math.Max(0, Counts[i] - (i < earlier.Counts.Length ? earlier.Counts[i] : 0));
        return new LatencyReading(c, Math.Max(0, Count - earlier.Count), Math.Max(0, TotalUs - earlier.TotalUs), MaxUs);
    }

    /// <summary>Two consecutive windows as one: counts add up, the max is the larger.</summary>
    public LatencyReading Plus(LatencyReading other)
    {
        var c = new long[Counts.Length];
        for (int i = 0; i < c.Length; i++) c[i] = Counts[i] + (i < other.Counts.Length ? other.Counts[i] : 0);
        return new LatencyReading(c, Count + other.Count, TotalUs + other.TotalUs, Math.Max(MaxUs, other.MaxUs));
    }

    /// <summary>
    /// The p-quantile as the upper bound of the bucket it falls in (never optimistic), capped by the max seen; the
    /// open last bucket answers with the max. Null without samples.
    /// </summary>
    public long? PercentileUs(double p)
    {
        long n = 0;
        foreach (var v in Counts) n += v;
        if (n == 0) return null;
        long rank = Math.Max(1, (long)Math.Ceiling(Math.Clamp(p, 0, 1) * n)), seen = 0;
        for (int i = 0; i < Counts.Length; i++)
        {
            seen += Counts[i];
            if (seen < rank) continue;
            if (i == LatencyCounter.BoundsUs.Length) return MaxUs;
            return MaxUs > 0 ? Math.Min(LatencyCounter.BoundsUs[i], MaxUs) : LatencyCounter.BoundsUs[i];
        }
        return MaxUs;
    }
}

/// <summary>A sample at or above <see cref="HookLatencyLedger.SlowUs"/>, kept with its span to match against GC pauses.</summary>
public readonly record struct SlowSample(LatencyMeter Meter, long StartUs, long EndUs);

/// <summary>A GC pause (managed threads suspended) on the same µs timeline as the latency samples.</summary>
public readonly record struct PauseSpan(long BeginUs, long EndUs);

/// <summary>Slow samples from the hook thread: single writer, no locks, fixed size; overwritten ones are counted as lost.</summary>
public sealed class SlowSampleRing
{
    public const int Capacity = 256;
    readonly SlowSample[] _a = new SlowSample[Capacity];
    long _written, _read;

    public void Add(SlowSample s)
    {
        long w = _written;
        _a[w % Capacity] = s;
        Volatile.Write(ref _written, w + 1);
    }

    /// <summary>Everything added since the previous drain (reader thread only), and how many were overwritten unread.</summary>
    public (List<SlowSample> Items, long Lost) Drain()
    {
        long w = Volatile.Read(ref _written);
        long from = Math.Max(_read, w - Capacity), lost = from - _read;
        var items = new List<SlowSample>((int)(w - from));
        for (long i = from; i < w; i++) items.Add(_a[i % Capacity]);
        _read = w;
        return (items, lost);
    }
}

/// <summary>The hook thread's meters: QPC stamps in, µs samples out, slow ones also kept with their span.</summary>
public sealed class LatencyMeters(long frequency)
{
    readonly LatencyCounter[] _counters = [new(), new(), new(), new()];
    public SlowSampleRing Slow { get; } = new();
    public long Frequency { get; } = frequency;

    public LatencyCounter this[LatencyMeter m] => _counters[(int)m];

    /// <summary>A sample from two QPC stamps (writer thread only).</summary>
    public void Note(LatencyMeter m, long startStamp, long endStamp)
    {
        long d = endStamp - startStamp;
        if (d < 0) return;
        long us = d * 1_000_000 / Frequency;
        _counters[(int)m].Note(us);
        if (us >= HookLatencyLedger.SlowUs) Slow.Add(new SlowSample(m, ToUs(startStamp), ToUs(endStamp)));
    }

    /// <summary>A QPC stamp in µs without overflow (stamp × 10⁶ would overflow after about 11 days at 10 MHz).</summary>
    public long ToUs(long stamp) => stamp / Frequency * 1_000_000 + stamp % Frequency * 1_000_000 / Frequency;

    public LatencyReading[] Read() => [.. _counters.Select(c => c.Read())];
}

/// <summary>
/// dwExtraInfo of the fixture-only end-to-end probe: a tag in the top 16 bits, the low 48 bits of the QPC stamp taken
/// just before SendInput. The tag never equals UCA's own marker, so outside fixture mode such input is simply
/// someone else's injected input: never UCA's, never the user's.
/// </summary>
public static class TestMarker
{
    public const long Tag = 0x7E57L << 48;
    const long Mask = (1L << 48) - 1;

    public static long Encode(long stamp) => Tag | (stamp & Mask);

    public static bool IsTest(long extraInfo) => (extraInfo & ~Mask) == Tag;

    /// <summary>QPC ticks from the stamp to <paramref name="nowStamp"/>, modulo 2^48 (the stamp's low bits wrap).</summary>
    public static long Elapsed(long extraInfo, long nowStamp) => ((nowStamp & Mask) - (extraInfo & Mask)) & Mask;

    /// <summary>
    /// Whether the hook measures and swallows this event as a probe. Only in fixture mode, only injected input, only
    /// the test tag: the user's own input (never injected) and UCA's marked input never qualify.
    /// </summary>
    public static bool IsProbe(bool fixtureMode, bool injected, long extraInfo) => fixtureMode && injected && IsTest(extraInfo);
}

/// <summary>
/// Hook latency, one journal entry (kind "hook_lat") per <see cref="ResourceSampler.MinutesPerWindow"/> minute ticks:
/// a histogram per meter with p50, p99 and max, and how many slow samples overlapped a GC pause. Numbers only.
/// </summary>
public sealed class HookLatencyLedger
{
    /// <summary>The hook's p99 target: samples at or above it are slow and matched against GC pauses.</summary>
    public const long SlowUs = 1_000;
    /// <summary>A slow sample waits this long before it is judged: GC events reach the listener late.</summary>
    public const long SettleUs = 5_000_000;
    /// <summary>
    /// Clock slack when matching spans. GC event timestamps are converted onto the QPC timeline and corrected by the
    /// receipt offset (<see cref="GcPauseTracker.OffsetUs"/>, journaled as gc_offset_us): what remains is the fastest
    /// delivery, by which pauses look late. Confirm on the fixture run before slow_gc decides anything.
    /// </summary>
    public const long SlackUs = 1_000;
    /// <summary>Slow samples waiting to be judged; past it the oldest are judged without waiting.</summary>
    public const int MaxPending = 1024;

    static readonly string[] Prefix = ["cb", "pump", "e2e", "own"];

    /// <summary>Every key <see cref="Tick"/> writes, in order: the journal schema, kept stable for the report.</summary>
    public static readonly string[] Keys = BuildKeys();

    static string[] BuildKeys()
    {
        var k = new List<string> { "kind", "window_s", "fixture", "slow_us" };
        foreach (var p in Prefix)
            foreach (var s in new[] { "n", "p50_us", "p99_us", "max_us", "hist", "slow", "slow_gc" }) k.Add($"{p}_{s}");
        k.AddRange(["slow_lost", "gc_spans", "gc_offset_us"]);
        return [.. k];
    }

    readonly bool _fixture;
    LatencyReading[] _prev;
    readonly LatencyReading[] _window = [.. Prefix.Select(_ => LatencyReading.Empty)];
    readonly long[] _slow = new long[Prefix.Length], _slowGc = new long[Prefix.Length];
    readonly List<SlowSample> _pending = [];
    readonly List<PauseSpan> _pauses = [];
    long _startUs, _lost, _spans;
    long? _gcOffsetUs;
    int _minutes;

    public HookLatencyLedger(LatencyReading[] first, long nowUs, bool fixture)
    {
        _prev = first;
        _startUs = nowUs;
        _fixture = fixture;
    }

    /// <summary>
    /// One minute tick: the meters' cumulative reads, the slow samples and GC pauses since the previous tick, and now on
    /// the same µs timeline. Returns the window's entry every <see cref="ResourceSampler.MinutesPerWindow"/> ticks.
    /// <paramref name="gcOffsetUs"/> is the correction the pauses carry (<see cref="GcPauseTracker.OffsetUs"/>).
    /// </summary>
    public Dictionary<string, object?>? Tick(LatencyReading[] now, IEnumerable<SlowSample> slow, long lost, IEnumerable<PauseSpan> pauses, long nowUs, long? gcOffsetUs = null)
    {
        _gcOffsetUs = gcOffsetUs;
        for (int i = 0; i < _window.Length; i++) _window[i] = _window[i].Plus(now[i].Since(_prev[i]));
        _prev = now;
        _lost += Math.Max(0, lost);
        foreach (var p in pauses) { _pauses.Add(p); _spans++; }
        _pending.AddRange(slow);
        Judge(nowUs);
        if (++_minutes < ResourceSampler.MinutesPerWindow) return null;

        var e = Entry(nowUs);
        _startUs = nowUs;
        _minutes = 0;
        for (int i = 0; i < _window.Length; i++) _window[i] = LatencyReading.Empty;
        Array.Clear(_slow);
        Array.Clear(_slowGc);
        _lost = _spans = 0;
        return e;
    }

    /// <summary>Whether a slow sample overlapped a GC pause (with <see cref="SlackUs"/> on both sides).</summary>
    public static bool Overlaps(SlowSample s, PauseSpan p) => s.StartUs <= p.EndUs + SlackUs && p.BeginUs - SlackUs <= s.EndUs;

    void Judge(long nowUs)
    {
        // Settled samples, plus the oldest ones when too many wait (bounded memory beats a late GC event).
        int force = Math.Max(0, _pending.Count - MaxPending);
        _pending.Sort((a, b) => a.EndUs.CompareTo(b.EndUs));
        int judged = 0;
        while (judged < _pending.Count && (judged < force || _pending[judged].EndUs <= nowUs - SettleUs))
        {
            var s = _pending[judged++];
            _slow[(int)s.Meter]++;
            foreach (var p in _pauses)
                if (Overlaps(s, p)) { _slowGc[(int)s.Meter]++; break; }
        }
        _pending.RemoveRange(0, judged);
        // A pause can only still matter to a pending sample or to one not yet drained (ends within the settle time).
        long keepFrom = nowUs - SettleUs;
        foreach (var s in _pending) keepFrom = Math.Min(keepFrom, s.StartUs);
        keepFrom -= SlackUs;
        _pauses.RemoveAll(p => p.EndUs < keepFrom);
    }

    Dictionary<string, object?> Entry(long nowUs)
    {
        var e = new Dictionary<string, object?>
        {
            ["kind"] = "hook_lat",
            ["window_s"] = (Math.Max(0, nowUs - _startUs) + 500_000) / 1_000_000,
            ["fixture"] = _fixture,
            ["slow_us"] = SlowUs,
        };
        for (int i = 0; i < Prefix.Length; i++)
        {
            var w = _window[i];
            string p = Prefix[i];
            e[p + "_n"] = w.Count;
            e[p + "_p50_us"] = w.PercentileUs(0.5);
            e[p + "_p99_us"] = w.PercentileUs(0.99);
            e[p + "_max_us"] = w.MaxUs;
            e[p + "_hist"] = w.Counts;
            e[p + "_slow"] = _slow[i];
            e[p + "_slow_gc"] = _slowGc[i];
        }
        e["slow_lost"] = _lost;
        e["gc_spans"] = _spans;
        e["gc_offset_us"] = _gcOffsetUs;
        return e;
    }
}
