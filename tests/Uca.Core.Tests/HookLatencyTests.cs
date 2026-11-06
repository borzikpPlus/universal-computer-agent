using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class LatencyHistogramTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(9, 0)]
    [InlineData(10, 1)]
    [InlineData(999, 6)]
    [InlineData(1_000, 7)]
    [InlineData(15_999, 9)]
    [InlineData(16_000, 10)]
    [InlineData(49_999, 10)]
    [InlineData(50_000, 11)]
    [InlineData(5_000_000, 11)]
    public void BucketEdgesAreExclusiveUpperBounds(long us, int bucket) => Assert.Equal(bucket, LatencyCounter.Bucket(us));

    [Fact]
    public void ReadsAreCumulativeAndTheMaxStartsOverEachRead()
    {
        var c = new LatencyCounter();
        c.Note(5);
        c.Note(700);
        c.Note(-3); // out-of-order clock: dropped
        var a = c.Read();
        Assert.Equal(2, a.Count);
        Assert.Equal(705, a.TotalUs);
        Assert.Equal(700, a.MaxUs);
        c.Note(30);
        var b = c.Read();
        Assert.Equal(3, b.Count);
        Assert.Equal(30, b.MaxUs); // only this read's samples
        var w = b.Since(a);
        Assert.Equal(1, w.Count);
        Assert.Equal(30, w.TotalUs);
        Assert.Equal(1, w.Counts[LatencyCounter.Bucket(30)]);
        Assert.Equal(1, w.Counts.Sum());
    }

    [Fact]
    public void PercentilesAreTheBucketBoundCappedByTheMax()
    {
        var c = new LatencyCounter();
        for (int i = 0; i < 98; i++) c.Note(20);   // [10, 25)
        c.Note(800);                                // [500, 1000)
        c.Note(1_500);                              // [1000, 2000)
        var r = c.Read();
        Assert.Equal(25, r.PercentileUs(0.5));
        Assert.Equal(1_000, r.PercentileUs(0.99));  // rank 99: the 800 µs sample's bucket, reported at its bound
        Assert.Equal(1_500, r.PercentileUs(1.0));   // capped by the max, not the 2 ms bound
        Assert.Null(LatencyReading.Empty.PercentileUs(0.99));
    }

    [Fact]
    public void TheOpenLastBucketAnswersWithTheMax()
    {
        var c = new LatencyCounter();
        c.Note(120_000);
        Assert.Equal(120_000, c.Read().PercentileUs(0.99));
    }

    [Fact]
    public void P99AboveOneMillisecondIsVisible()
    {
        // The target: p99 <= 1 ms. Two slow samples in a hundred must push p99 over it.
        var c = new LatencyCounter();
        for (int i = 0; i < 98; i++) c.Note(40);
        c.Note(3_000);
        c.Note(3_200);
        Assert.True(c.Read().PercentileUs(0.99) > 1_000);
    }

    [Fact]
    public void WindowsAddUp()
    {
        var c = new LatencyCounter();
        var r0 = c.Read();
        c.Note(15); c.Note(600);
        var r1 = c.Read();
        c.Note(15); c.Note(20_000);
        var r2 = c.Read();
        var w = r1.Since(r0).Plus(r2.Since(r1));
        Assert.Equal(4, w.Count);
        Assert.Equal(20_000, w.MaxUs);
        Assert.Equal(2, w.Counts[LatencyCounter.Bucket(15)]);
        Assert.Equal(20_630, w.TotalUs);
    }
}

public class LatencyMeterTests
{
    [Fact]
    public void StampsBecomeMicrosecondsAndSlowOnesKeepTheirSpan()
    {
        var m = new LatencyMeters(10_000_000); // 10 MHz: 10 stamps per µs
        m.Note(LatencyMeter.Callback, 1_000, 1_500);          // 50 µs
        m.Note(LatencyMeter.Pump, 2_000_000, 2_030_000);      // 3 ms: slow
        m.Note(LatencyMeter.Callback, 5_000, 4_000);          // backwards: dropped
        var r = m.Read();
        Assert.Equal(1, r[(int)LatencyMeter.Callback].Count);
        Assert.Equal(50, r[(int)LatencyMeter.Callback].MaxUs);
        Assert.Equal(3_000, r[(int)LatencyMeter.Pump].MaxUs);
        var (slow, lost) = m.Slow.Drain();
        Assert.Equal(0, lost);
        Assert.Equal(new SlowSample(LatencyMeter.Pump, 200_000, 203_000), Assert.Single(slow));
    }

    [Fact]
    public void EveryMeterHasItsOwnCounter()
    {
        // UCA's own part of a callback and the whole callback (other software's hooks inside CallNextHookEx) apart.
        var m = new LatencyMeters(10_000_000);
        m.Note(LatencyMeter.Own, 0, 2_000);       // 200 µs
        m.Note(LatencyMeter.Callback, 0, 40_000); // 4 ms: the hooks after UCA's took the rest
        var r = m.Read();
        Assert.Equal(Enum.GetValues<LatencyMeter>().Length, r.Length);
        Assert.Equal(200, r[(int)LatencyMeter.Own].MaxUs);
        Assert.Equal(4_000, r[(int)LatencyMeter.Callback].MaxUs);
        Assert.Equal(LatencyMeter.Callback, Assert.Single(m.Slow.Drain().Items).Meter); // only the 4 ms one is slow
    }

    [Fact]
    public void LargeStampsConvertWithoutOverflow()
    {
        var m = new LatencyMeters(10_000_000);
        long stamp = 30L * 24 * 3600 * 10_000_000 + 7; // a month of uptime: stamp × 10⁶ would overflow
        Assert.Equal(30L * 24 * 3600 * 1_000_000, m.ToUs(stamp));
        var odd = new LatencyMeters(3_579_545); // the old ACPI PM timer rate
        Assert.Equal(1_000_000, odd.ToUs(3_579_545));
        Assert.Equal(30L * 24 * 3600 * 1_000_000, odd.ToUs(30L * 24 * 3600 * 3_579_545));
    }

    [Fact]
    public void TheRingCountsWhatItOverwrote()
    {
        var ring = new SlowSampleRing();
        for (int i = 0; i < SlowSampleRing.Capacity + 10; i++) ring.Add(new SlowSample(LatencyMeter.Callback, i, i + 1));
        var (items, lost) = ring.Drain();
        Assert.Equal(10, lost);
        Assert.Equal(SlowSampleRing.Capacity, items.Count);
        Assert.Equal(10, items[0].StartUs);
        Assert.Empty(ring.Drain().Items);
        ring.Add(new SlowSample(LatencyMeter.EndToEnd, 1, 2));
        Assert.Equal(LatencyMeter.EndToEnd, Assert.Single(ring.Drain().Items).Meter);
    }
}

public class TestMarkerTests
{
    const long UcaInputMarker = 0x55434121; // Uca.Windows.Native.UcaInputMarker

    [Fact]
    public void TheStampRoundTripsAcrossTheWrap()
    {
        long stamp = (1L << 48) - 5; // just before the low 48 bits wrap
        long extra = TestMarker.Encode(stamp);
        Assert.True(TestMarker.IsTest(extra));
        Assert.Equal(12, TestMarker.Elapsed(extra, stamp + 12));
        Assert.Equal(300, TestMarker.Elapsed(TestMarker.Encode(123_456_789), 123_457_089));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(UcaInputMarker)]
    [InlineData(0xFF515700L)]          // pen/touch promoted to mouse (MI_WP_SIGNATURE)
    [InlineData(-1L)]
    [InlineData(0x7E56FFFFFFFFFFFFL)]  // one below the tag
    public void OtherMarkersAreNotTestInput(long extra) => Assert.False(TestMarker.IsTest(extra));

    [Fact]
    public void TheUcaMarkerIsOutsideTheTestRange() => Assert.NotEqual(TestMarker.Tag, UcaInputMarker & ~((1L << 48) - 1));

    [Theory]
    [InlineData(false, true)]   // outside fixture mode: just someone else's injected input
    [InlineData(true, false)]   // not injected: the user's own hardware input, whatever its extra info
    [InlineData(false, false)]
    public void TestInputIsAProbeOnlyInFixtureModeAndOnlyWhenInjected(bool fixture, bool injected) =>
        Assert.False(TestMarker.IsProbe(fixture, injected, TestMarker.Encode(42)));

    [Fact]
    public void InFixtureModeTheTaggedInjectedEventIsTheProbe()
    {
        Assert.True(TestMarker.IsProbe(true, true, TestMarker.Encode(42)));
        Assert.False(TestMarker.IsProbe(true, true, UcaInputMarker)); // UCA's own input stays UCA's
        Assert.False(TestMarker.IsProbe(true, true, 0));
    }
}

public class HookLatencyLedgerTests
{
    const long S = 1_000_000, M = 60 * S;

    static LatencyReading[] Zero() => [.. Enum.GetValues<LatencyMeter>().Select(_ => LatencyReading.Empty)];

    [Fact]
    public void KeysAreFrozenAndInOrder()
    {
        Assert.Equal(new[]
        {
            "kind", "window_s", "fixture", "slow_us",
            "cb_n", "cb_p50_us", "cb_p99_us", "cb_max_us", "cb_hist", "cb_slow", "cb_slow_gc",
            "pump_n", "pump_p50_us", "pump_p99_us", "pump_max_us", "pump_hist", "pump_slow", "pump_slow_gc",
            "e2e_n", "e2e_p50_us", "e2e_p99_us", "e2e_max_us", "e2e_hist", "e2e_slow", "e2e_slow_gc",
            "own_n", "own_p50_us", "own_p99_us", "own_max_us", "own_hist", "own_slow", "own_slow_gc",
            "slow_lost", "gc_spans", "gc_offset_us",
        }, HookLatencyLedger.Keys);
        var l = new HookLatencyLedger(Zero(), 0, false);
        Dictionary<string, object?>? e = null;
        for (int i = 1; i <= ResourceSampler.MinutesPerWindow; i++) e = l.Tick(Zero(), [], 0, [], i * M);
        Assert.Equal(HookLatencyLedger.Keys, e!.Keys);
    }

    [Fact]
    public void TheOffsetIsJournaled()
    {
        var l = new HookLatencyLedger(Zero(), 0, false);
        Dictionary<string, object?>? e = null;
        for (int i = 1; i <= ResourceSampler.MinutesPerWindow; i++) e = l.Tick(Zero(), [], 0, [], i * M, 12_300);
        Assert.Equal(12_300L, e!["gc_offset_us"]);
    }

    [Fact]
    public void OneEntryPerWindowWithThatWindowsSamplesOnly()
    {
        var m = new LatencyMeters(1_000_000); // 1 stamp = 1 µs
        var l = new HookLatencyLedger(m.Read(), 0, false);
        for (int i = 1; i <= 5; i++)
        {
            for (int k = 0; k < 100; k++) m.Note(LatencyMeter.Callback, 0, 20);
            m.Note(LatencyMeter.Pump, 0, i * 100);
            var e = l.Tick(m.Read(), [], 0, [], i * M);
            if (i < 5) Assert.Null(e);
            else
            {
                Assert.Equal("hook_lat", e!["kind"]);
                Assert.Equal(300L, e["window_s"]);
                Assert.Equal(500L, e["cb_n"]);
                Assert.Equal(20L, e["cb_max_us"]);
                Assert.Equal(20L, e["cb_p99_us"]);
                Assert.Equal(5L, e["pump_n"]);
                Assert.Equal(500L, e["pump_max_us"]); // the largest of the five minute-maxes
                Assert.Equal(0L, e["e2e_n"]);
                Assert.Null(e["e2e_p99_us"]);
                Assert.False((bool)e["fixture"]!);
            }
        }
        for (int i = 6; i < 10; i++) l.Tick(m.Read(), [], 0, [], i * M);
        var next = l.Tick(m.Read(), [], 0, [], 10 * M)!;
        Assert.Equal(0L, next["cb_n"]);
        Assert.Equal(0L, next["pump_max_us"]);
    }

    [Theory]
    [InlineData(100, 200, 150, 160, true)]     // pause inside the sample
    [InlineData(100, 200, 50, 120, true)]      // overlaps the start
    [InlineData(100, 200, 1_150, 1_300, true)] // just past the end, within the 1 ms slack
    [InlineData(5_000, 6_000, 1_000, 3_999, false)]
    [InlineData(5_000, 6_000, 7_001, 9_000, false)]
    public void OverlapUsesTheSlack(long s, long e, long b, long f, bool overlaps) =>
        Assert.Equal(overlaps, HookLatencyLedger.Overlaps(new SlowSample(LatencyMeter.Pump, s, e), new PauseSpan(b, f)));

    [Fact]
    public void SlowSamplesAreMatchedToGcPausesThatArriveLater()
    {
        var l = new HookLatencyLedger(Zero(), 0, true);
        var gcSlow = new SlowSample(LatencyMeter.Pump, 59 * S, 59 * S + 4_000);
        var plainSlow = new SlowSample(LatencyMeter.Callback, 30 * S, 30 * S + 2_000);
        // Minute 1: both samples drained, the GC event for the first one has not reached the listener yet.
        Assert.Null(l.Tick(Zero(), [gcSlow, plainSlow], 0, [], 1 * M));
        // Minute 2: the pause arrives; the waiting sample is judged against it.
        Assert.Null(l.Tick(Zero(), [], 0, [new PauseSpan(59 * S + 500, 59 * S + 3_800)], 2 * M));
        for (int i = 3; i < 5; i++) l.Tick(Zero(), [], 0, [], i * M);
        var e = l.Tick(Zero(), [], 3, [], 5 * M)!;
        Assert.Equal(1L, e["pump_slow"]);
        Assert.Equal(1L, e["pump_slow_gc"]);
        Assert.Equal(1L, e["cb_slow"]);
        Assert.Equal(0L, e["cb_slow_gc"]);
        Assert.Equal(3L, e["slow_lost"]);
        Assert.Equal(1L, e["gc_spans"]);
        Assert.True((bool)e["fixture"]!);
    }

    [Fact]
    public void ASampleTooRecentWaitsForTheNextTick()
    {
        var l = new HookLatencyLedger(Zero(), 0, false);
        var late = new SlowSample(LatencyMeter.EndToEnd, 5 * M - S, 5 * M - S + 2_000); // ends 1 s before the window closes
        for (int i = 1; i < 5; i++) l.Tick(Zero(), [], 0, [], i * M);
        var e = l.Tick(Zero(), [late], 0, [], 5 * M)!;
        Assert.Equal(0L, e["e2e_slow"]);
        for (int i = 6; i < 10; i++) l.Tick(Zero(), [], 0, [], i * M);
        Assert.Equal(1L, l.Tick(Zero(), [], 0, [], 10 * M)!["e2e_slow"]);
    }

    [Fact]
    public void PendingSamplesAreBounded()
    {
        var l = new HookLatencyLedger(Zero(), 0, false);
        var flood = Enumerable.Range(0, HookLatencyLedger.MaxPending + 50)
            .Select(i => new SlowSample(LatencyMeter.Callback, M - 100 + i, M + i)).ToList(); // all too recent to settle
        l.Tick(Zero(), flood, 0, [], M);
        for (int i = 2; i < 5; i++) l.Tick(Zero(), [], 0, [], i * M);
        Assert.Equal((long)HookLatencyLedger.MaxPending + 50, l.Tick(Zero(), [], 0, [], 5 * M)!["cb_slow"]);
    }

    [Fact]
    public void EveryValueIsANumberOrABool()
    {
        var m = new LatencyMeters(1_000_000);
        var l = new HookLatencyLedger(m.Read(), 0, true);
        m.Note(LatencyMeter.EndToEnd, 0, 1_200);
        Dictionary<string, object?>? e = null;
        for (int i = 1; i <= 5; i++) e = l.Tick(m.Read(), m.Slow.Drain().Items, 0, [new PauseSpan(0, 100)], i * M);
        foreach (var (k, v) in e!)
        {
            if (k == "kind") continue;
            Assert.True(v is null or bool or long or long[], $"{k} is {v?.GetType().Name}");
        }
    }

    [Fact]
    public void AWindowSerializesThroughTheJournal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uca-lat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var m = new LatencyMeters(1_000_000);
            var l = new HookLatencyLedger(m.Read(), 0, false);
            m.Note(LatencyMeter.Callback, 0, 12);
            Dictionary<string, object?>? e = null;
            for (int i = 1; i <= 5; i++) e = l.Tick(m.Read(), [], 0, [], i * M);
            using (var j = new Journal(dir)) j.Write(e!);
            using var doc = JsonDocument.Parse(File.ReadAllLines(Directory.GetFiles(dir).Single()).Single());
            var r = doc.RootElement;
            Assert.Equal("hook_lat", r.GetProperty("kind").GetString());
            Assert.Equal(1, r.GetProperty("cb_n").GetInt32());
            Assert.Equal(LatencyCounter.BoundsUs.Length + 1, r.GetProperty("cb_hist").GetArrayLength());
            Assert.True(!r.TryGetProperty("e2e_p99_us", out var p) || p.ValueKind == JsonValueKind.Null);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}

public class GcPauseSpanTests
{
    [Fact]
    public void PausesKeepTheirSpanInMicroseconds()
    {
        var gc = new GcPauseTracker();
        gc.Begin(10_000);
        gc.End(25_000);     // 100 ns ticks: 1000 µs .. 2500 µs
        gc.End(40_000);     // an end without its begin: ignored
        Assert.Equal(new PauseSpan(1_000, 2_500), Assert.Single(gc.TakeSpans()));
        Assert.Empty(gc.TakeSpans());
        Assert.Equal(1, gc.Take().Count); // the histogram is a separate take
    }

    [Fact]
    public void ReceiptTimesCorrectACoarseCalibration()
    {
        // The converted stamps run 12 ms early (a coarse UTC sync time); delivery takes 0.3 ms at best, 40 ms at worst.
        var gc = new GcPauseTracker();
        Assert.Null(gc.OffsetUs);
        const long Early = 120_000, Fast = 3_000, Slow = 400_000; // 100 ns ticks
        gc.Begin(1_000_000 - Early, 1_000_000 + Slow); // a begin is delivered only after the pause
        gc.End(1_005_000 - Early, 1_005_000 + Fast);
        Assert.Equal((Early + Fast) / 10, gc.OffsetUs);
        // Spans are corrected when taken: on the true timeline, late by the fastest delivery only.
        Assert.Equal(new PauseSpan(100_000 + Fast / 10, 100_500 + Fast / 10), Assert.Single(gc.TakeSpans()));
        gc.Begin(2_000_000 - Early, 2_000_000 + Slow);
        gc.End(2_002_000 - Early, 2_002_000 + Slow); // a slower delivery never raises the estimate
        Assert.Equal((Early + Fast) / 10, gc.OffsetUs);
        Assert.Equal(new PauseSpan(200_000 + Fast / 10, 200_200 + Fast / 10), Assert.Single(gc.TakeSpans()));
    }

    [Fact]
    public void SpansAreBounded()
    {
        var gc = new GcPauseTracker();
        for (int i = 0; i < GcPauseTracker.MaxSpans + 5; i++) { gc.Begin(i * 100L); gc.End(i * 100L + 10); }
        Assert.Equal(GcPauseTracker.MaxSpans, gc.TakeSpans().Count);
        Assert.Equal(GcPauseTracker.MaxSpans + 5, gc.Take().Count);
    }
}
