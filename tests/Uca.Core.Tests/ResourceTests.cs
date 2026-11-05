using System.Diagnostics;
using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class ResourceSamplerTests
{
    static long[] Events(params (int Slot, long N)[] xs)
    {
        var a = new long[WinEventKinds.Count];
        foreach (var (slot, n) in xs) a[slot] = n;
        return a;
    }

    static ResourceReading At(long ms, long cpu = 0, long mouse = 0, long kbd = 0, long[]? ev = null, long input = long.MinValue,
        long callEnd = long.MinValue, int inFlight = 0, long priv = 100 << 20, int gen2 = 0) => new()
    {
        Ms = ms, CpuMs = cpu, HookMouse = mouse, HookKeyboard = kbd, WinEvents = ev ?? new long[WinEventKinds.Count],
        LastUserInputMs = input, LastCallEndMs = callEnd, CallsInFlight = inFlight, PrivateBytes = priv, Gen2 = gen2,
    };

    const int M = ResourceSampler.MinuteMs;

    [Fact]
    public void EveryHookedWinEventHasItsOwnSlot()
    {
        uint[] hooked = [0x3, 0x6, 0x7, 0x10, 0x11, 0x16, 0x17, 0x8000, 0x8001, 0x8002, 0x8003, 0x800C, 0x8017, 0x8018];
        var slots = hooked.Select(WinEventKinds.Slot).ToList();
        Assert.Equal(hooked.Length, slots.Distinct().Count());
        Assert.DoesNotContain(WinEventKinds.Count - 1, slots);
        Assert.Equal("other", WinEventKinds.Names[WinEventKinds.Slot(0x8005)]);
        Assert.Equal("foreground", WinEventKinds.Names[WinEventKinds.Slot(0x3)]);
        Assert.Equal("name", WinEventKinds.Names[WinEventKinds.Slot(0x800C)]);
        Assert.Equal(WinEventKinds.Names.Length, WinEventKinds.Names.Distinct().Count());
    }

    [Theory]
    [InlineData(false, false, false, MinuteKind.Idle)]
    [InlineData(true, false, false, MinuteKind.UserActive)]
    [InlineData(false, true, false, MinuteKind.Busy)]
    [InlineData(false, false, true, MinuteKind.Busy)]
    [InlineData(true, true, false, MinuteKind.Busy)] // the user and UCA both active: UCA's cost, not the user's
    public void MinutesAreClassifiedByWhatHappenedInThem(bool typed, bool callEnded, bool inFlight, MinuteKind expected)
    {
        var from = At(M);
        var to = At(2 * M, input: typed ? M + 5 : M - 5, callEnd: callEnded ? M + 10 : M - 10, inFlight: inFlight ? 1 : 0);
        Assert.Equal(expected, ResourceSampler.Classify(from, to));
    }

    [Fact]
    public void AWindowIsJournaledEveryFiveMinutesWithTheFrozenKeys()
    {
        var s = new ResourceSampler(At(0));
        for (int i = 1; i < ResourceSampler.MinutesPerWindow; i++) Assert.Null(s.Tick(At(i * M), 0));
        var e = s.Tick(At(5 * M), 0);
        Assert.NotNull(e);
        Assert.Equal(ResourceSampler.Keys, e!.Keys);
        Assert.Equal("res", e["kind"]);
        Assert.Equal(300L, e["window_s"]);
        // The next window starts over.
        for (int i = 6; i < 10; i++) Assert.Null(s.Tick(At(i * M), 0));
        Assert.NotNull(s.Tick(At(10 * M), 0));
    }

    [Fact]
    public void CpuIsSplitByUserActiveIdleAndBusyMinutes()
    {
        var s = new ResourceSampler(At(0, cpu: 1000));
        s.Tick(At(1 * M, cpu: 1010), 0);                                   // idle: 10
        s.Tick(At(2 * M, cpu: 1040, input: 2 * M - 100), 0);                // user working, UCA idle: 30
        s.Tick(At(3 * M, cpu: 1090, input: 3 * M - 100), 0);                // user: 50
        s.Tick(At(4 * M, cpu: 1490, callEnd: 4 * M - 1000), 0);             // busy: 400
        var e = s.Tick(At(5 * M, cpu: 1495, input: 4 * M - 1, callEnd: 4 * M - 1000), 0)!; // nothing since the minute began: idle 5
        Assert.Equal(495L, e["cpu_ms"]);
        Assert.Equal(80L, e["cpu_ms_user"]);
        Assert.Equal(15L, e["cpu_ms_idle"]);
        Assert.Equal(400L, e["cpu_ms_busy"]);
        Assert.Equal(2, e["min_user"]);
        Assert.Equal(2, e["min_idle"]);
        Assert.Equal(1, e["min_busy"]);
        Assert.Equal((long)e["cpu_ms"]!, (long)e["cpu_ms_user"]! + (long)e["cpu_ms_idle"]! + (long)e["cpu_ms_busy"]!);
    }

    [Fact]
    public void HookAndWinEventRatesHaveAWindowAverageAndTheBusiestMinute()
    {
        var s = new ResourceSampler(At(0));
        s.Tick(At(1 * M, mouse: 6000, kbd: 0, ev: Events((0, 60))), 0);                      // 100/s hooks, 1/s events
        s.Tick(At(2 * M, mouse: 6000, kbd: 600, ev: Events((0, 60), (11, 1200))), 0);        // 10/s, 20/s
        s.Tick(At(3 * M, mouse: 6000, kbd: 600, ev: Events((0, 60), (11, 1200))), 0);
        s.Tick(At(4 * M, mouse: 6000, kbd: 600, ev: Events((0, 60), (11, 1200))), 0);
        var e = s.Tick(At(5 * M, mouse: 6000, kbd: 600, ev: Events((0, 60), (11, 1200))), 0)!;
        Assert.Equal(6000L, e["hook_mouse"]);
        Assert.Equal(600L, e["hook_kbd"]);
        Assert.Equal(22.0, e["hook_ps"]);   // 6600 / 300 s
        Assert.Equal(100.0, e["hook_ps_peak"]);
        Assert.Equal(4.2, e["winevent_ps"]); // 1260 / 300 s
        Assert.Equal(20.0, e["winevent_ps_peak"]);
        var types = Assert.IsType<Dictionary<string, long>>(e["winevents"]);
        Assert.Equal(new Dictionary<string, long> { ["foreground"] = 60, ["name"] = 1200 }, types); // only the types that fired
    }

    [Fact]
    public void MemoryGen2AndGcPausesAreThisWindowsOnly()
    {
        var s = new ResourceSampler(At(0, gen2: 3));
        s.Gc.Begin(0);
        s.Gc.End(3_000);           // 300 µs
        s.Gc.Begin(10_000_000);
        s.Gc.End(10_120_000);      // 12 ms
        for (int i = 1; i < 5; i++) s.Tick(At(i * M, gen2: 3), 0);
        var e = s.Tick(At(5 * M, gen2: 5, priv: 52_428_800 + 104_858), 0)!;
        Assert.Equal(50.1, e["private_mb"]);
        Assert.Equal(2, e["gen2"]);
        Assert.Equal(2, e["gc_pauses"]);
        Assert.Equal(12.3, e["gc_pause_ms"]);
        Assert.Equal(12_000L, e["gc_pause_max_us"]);
        Assert.Equal(new[] { 0, 0, 1, 0, 0, 0, 0, 1, 0 }, (int[])e["gc_hist"]!);

        for (int i = 6; i < 10; i++) s.Tick(At(i * M), 0);
        var next = s.Tick(At(10 * M, priv: -1), 0)!;
        Assert.Equal(0, next["gc_pauses"]);
        Assert.Null(next["private_mb"]); // unreadable: no number rather than a guess
    }

    [Fact]
    public void TheSamplersOwnTimeIsReportedAsAShareOfOneCore()
    {
        var s = new ResourceSampler(At(0));
        for (int i = 1; i < 5; i++) s.Tick(At(i * M), 30_000);
        var e = s.Tick(At(5 * M), 30_000)!;
        Assert.Equal(150_000L, e["sampler_us"]);
        Assert.Equal(0.05, e["sampler_pct"]); // 150 ms of 300 s: exactly the budget
        Assert.Equal(0.0, ResourceSampler.SelfPercent(0, 300_000));
        Assert.Equal(0.00333, ResourceSampler.SelfPercent(10_000, 300_000));
    }

    [Fact]
    public void TheSamplersArithmeticIsFarBelowItsBudget()
    {
        // The budget is 0.05% of a core: 150 ms per 5-minute window. The Core part of a window must be a sliver of it.
        const int windows = 200;
        var s = new ResourceSampler(At(0));
        var sw = Stopwatch.StartNew();
        for (int i = 1; i <= windows * ResourceSampler.MinutesPerWindow; i++)
        {
            s.Gc.Begin(i * 1000L);
            s.Gc.End(i * 1000L + 500);
            s.Tick(At(i * (long)M, cpu: i, mouse: i * 100L, ev: Events((0, i), (11, i * 7L)), input: i % 2 == 0 ? i * (long)M - 1 : 0), 10);
        }
        Assert.True(sw.Elapsed.TotalMilliseconds / windows < 15, $"{sw.Elapsed.TotalMilliseconds / windows:0.###} ms per window");
    }

    [Fact]
    public void EveryValueIsANumberABoolOrACountMap()
    {
        var s = new ResourceSampler(At(0));
        s.Gc.Begin(0);
        s.Gc.End(10_000);
        for (int i = 1; i < 5; i++) s.Tick(At(i * M, ev: Events((3, 4))), 0);
        var e = s.Tick(At(5 * M, ev: Events((3, 4)), input: 5 * M - 1), 7)!;
        foreach (var (k, v) in e)
        {
            if (k == "kind") continue;
            Assert.True(v is null or int or long or double or int[] or Dictionary<string, long>, $"{k} is {v?.GetType().Name}");
            if (v is Dictionary<string, long> d) Assert.All(d.Keys, n => Assert.Contains(n, WinEventKinds.Names));
        }
    }

    [Fact]
    public void AWindowSerializesThroughTheJournal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uca-res-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new ResourceSampler(At(0));
            for (int i = 1; i < 5; i++) s.Tick(At(i * M), 0);
            var e = s.Tick(At(5 * M, ev: Events((7, 12)), priv: -1), 0)!;
            using (var j = new Journal(dir)) j.Write(e);
            var line = File.ReadAllLines(Directory.GetFiles(dir).Single()).Single();
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            Assert.Equal("res", r.GetProperty("kind").GetString());
            Assert.Equal(300, r.GetProperty("window_s").GetInt32());
            Assert.True(!r.TryGetProperty("private_mb", out var pm) || pm.ValueKind == JsonValueKind.Null); // unreadable: no number
            Assert.Equal(12, r.GetProperty("winevents").GetProperty("create").GetInt32());
            Assert.Equal(PauseHistogram.BoundsUs.Length + 1, r.GetProperty("gc_hist").GetArrayLength());
            Assert.Equal(0.0, r.GetProperty("sampler_pct").GetDouble());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}

public class GcPauseTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(99, 0)]
    [InlineData(100, 1)]
    [InlineData(999, 3)]
    [InlineData(1_000, 4)]
    [InlineData(49_999, 7)]
    [InlineData(50_000, 8)]
    [InlineData(5_000_000, 8)]
    public void PausesFallIntoFixedBuckets(long us, int bucket)
    {
        var h = new PauseHistogram();
        h.Note(us);
        Assert.Equal(1, h.Counts[bucket]);
        Assert.Equal(1, h.Counts.Sum());
    }

    [Fact]
    public void NegativeDurationsAreIgnored()
    {
        var h = new PauseHistogram();
        h.Note(-1);
        Assert.Equal(0, h.Count);
    }

    [Fact]
    public void BeginAndEndPairIntoMicroseconds()
    {
        var t = new GcPauseTracker();
        t.End(500);                 // listener started mid-pause: no begin, ignored
        t.Begin(1_000);
        t.End(1_000 + 25_000);      // 2.5 ms in 100 ns ticks
        t.End(90_000);              // a second end without a begin
        var h = t.Take();
        Assert.Equal(1, h.Count);
        Assert.Equal(2_500, h.MaxUs);
        Assert.Equal(0, t.Take().Count); // taken: the next window starts empty
    }

    [Fact]
    public void APauseOpenAcrossAWindowBoundaryCountsInTheNextWindow()
    {
        var t = new GcPauseTracker();
        t.Begin(0);
        Assert.Equal(0, t.Take().Count);
        t.End(20_000);
        var h = t.Take();
        Assert.Equal(1, h.Count);
        Assert.Equal(2_000, h.TotalUs);
    }

    [Fact]
    public async Task ParallelFeedAndTakeLoseNothing()
    {
        var t = new GcPauseTracker();
        int taken = 0;
        var feed = Task.Run(() =>
        {
            for (int i = 0; i < 20_000; i++) { t.Begin(i * 100L); t.End(i * 100L + 50); }
        });
        while (!feed.IsCompleted) taken += t.Take().Count;
        await feed;
        taken += t.Take().Count;
        Assert.Equal(20_000, taken);
    }
}

public class AppProbeTests
{
    [Fact]
    public void EachProcessIsProbedOnce()
    {
        var p = new AppProbes();
        Assert.True(p.FirstContact(42));
        Assert.False(p.FirstContact(42));
        p.Done();
        Assert.False(p.FirstContact(42));
        Assert.False(p.FirstContact(0));
        Assert.False(p.FirstContact(-1));
    }

    [Fact]
    public void PendingProbesAreBounded()
    {
        var p = new AppProbes();
        for (int i = 1; i <= AppProbes.MaxPending; i++) Assert.True(p.FirstContact(i));
        Assert.False(p.FirstContact(1000));     // all slots busy: not probed (and not marked seen)
        p.Done();
        Assert.True(p.FirstContact(1000));
    }

    [Fact]
    public void TheSeenSetStartsOverWhenFull()
    {
        var p = new AppProbes();
        for (int i = 1; i <= AppProbes.MaxSeen; i++) { Assert.True(p.FirstContact(i)); p.Done(); }
        Assert.True(p.FirstContact(AppProbes.MaxSeen + 1));
        p.Done();
        Assert.True(p.FirstContact(1)); // forgotten: probed again rather than growing forever
    }

    [Fact]
    public void TheEntryComparesTheMinuteAfterWithTheLifetimeBefore()
    {
        var before = new ProcSample(Ms: 1_000, CpuMs: 36_000, PrivateBytes: 200L << 20, AgeMs: 3_600_000); // 1% over an hour
        var after = new ProcSample(Ms: 61_000, CpuMs: 42_000, PrivateBytes: 260L << 20, AgeMs: 3_660_000); // 6 s in 60 s: 10%
        var e = AppProbes.Entry("chrome", AppClass.Chromium, before, after);
        Assert.Equal("app_probe", e["kind"]);
        Assert.Equal("chrome", e["app"]);
        Assert.Equal("chromium", e["class"]);
        Assert.Equal(60L, e["after_s"]);
        Assert.Equal(6_000L, e["cpu_ms"]);
        Assert.Equal(1.0, e["cpu_pct_before"]);
        Assert.Equal(10.0, e["cpu_pct_after"]);
        Assert.Equal(200.0, e["private_mb_before"]);
        Assert.Equal(260.0, e["private_mb_after"]);
        Assert.Equal(60.0, e["private_mb_delta"]);
        Assert.All(e.Keys, k => Assert.Contains(k, AppProbes.Keys));
        Assert.False(e.ContainsKey("gone"));
    }

    [Fact]
    public void AnExitedOrUnreadableProcessLeavesGapsNotGuesses()
    {
        var before = new ProcSample(0, 100, -1, 0);
        var gone = AppProbes.Entry("telegram", AppClass.Qt, before, null);
        Assert.Equal(true, gone["gone"]);
        Assert.Null(gone["cpu_pct_before"]); // no age: no rate
        Assert.Null(gone["private_mb_before"]);
        Assert.False(gone.ContainsKey("cpu_ms"));

        var e = AppProbes.Entry("telegram", AppClass.Qt, before, new ProcSample(60_000, 50, 10 << 20, 60_000));
        Assert.Equal(0L, e["cpu_ms"]); // a counter that went backwards is not negative work
        Assert.Null(e["private_mb_delta"]);
        Assert.Equal(10.0, e["private_mb_after"]);
    }

    [Fact]
    public void ProbeEntriesHoldNoTextButTheProcessName()
    {
        var e = AppProbes.Entry("notepad", AppClass.Win32, new ProcSample(0, 1, 1, 1), new ProcSample(1, 2, 2, 2));
        foreach (var (k, v) in e)
        {
            if (k is "kind" or "app" or "class") { Assert.IsType<string>(v); continue; }
            Assert.True(v is null or long or double or bool, $"{k} is {v?.GetType().Name}");
        }
    }
}
