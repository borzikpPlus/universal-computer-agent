using Uca.Core;

namespace Uca.Core.Tests;

public class ReuseSafeCacheTests
{
    [Fact]
    public void HwndReusedByAnotherProcessIsAMiss()
    {
        var c = new ReuseSafeCache<nint, WalkPlan>();
        c.Set(0x1234, 100, WalkPlan.Visible);
        Assert.True(c.TryGet(0x1234, 100, out var p));
        Assert.Equal(WalkPlan.Visible, p);
        // Same handle value, now owned by PID 200: the old plan must not apply.
        Assert.False(c.TryGet(0x1234, 200, out _));
        c.Set(0x1234, 200, WalkPlan.Full);
        Assert.False(c.TryGet(0x1234, 100, out _));
        Assert.True(c.TryGet(0x1234, 200, out p));
        Assert.Equal(WalkPlan.Full, p);
        Assert.Equal(1, c.Count); // the stale generation was replaced, not kept beside
    }

    [Fact]
    public void PidReusedByANewProcessIsAMiss()
    {
        var c = new ReuseSafeCache<uint, (string Name, bool Elevated)>();
        c.Set(4242, 133_000_000_000L, ("notepad", false));
        Assert.True(c.TryGet(4242, 133_000_000_000L, out var v));
        Assert.Equal("notepad", v.Name);
        // PID 4242 now belongs to an elevated process started later: neither its name nor elevation may be inherited.
        Assert.False(c.TryGet(4242, 133_000_000_999L, out _));
    }

    [Fact]
    public void ForgetDropsEveryGeneration()
    {
        var c = new ReuseSafeCache<nint, int>();
        c.Set(7, 1, 500);
        c.Forget(7);
        Assert.False(c.TryGet(7, 1, out _));
        c.Forget(8); // unknown id: no-op
        Assert.Equal(0, c.Count);
    }

    [Fact]
    public void PrunesDeadIdsPastTheBound()
    {
        var c = new ReuseSafeCache<nint, int>(pruneAbove: 3);
        var alive = new HashSet<nint> { 1, 3 };
        c.Set(1, 1, 1, alive.Contains);
        c.Set(2, 1, 2, alive.Contains);
        c.Set(3, 1, 3, alive.Contains);
        c.Set(4, 1, 4, alive.Contains);
        Assert.False(c.TryGet(2, 1, out _));
        Assert.True(c.TryGet(1, 1, out _));
        Assert.True(c.TryGet(4, 1, out _));
        Assert.Equal(3, c.Count);
    }

    [Fact]
    public void WithoutLivenessCheckStartsOverPastTheBound()
    {
        var c = new ReuseSafeCache<uint, int>(pruneAbove: 2);
        c.Set(1, 1, 1);
        c.Set(2, 1, 2);
        c.Set(2, 1, 22); // update in place: no reset
        Assert.Equal(2, c.Count);
        c.Set(3, 1, 3);
        Assert.Equal(1, c.Count);
        Assert.True(c.TryGet(3, 1, out _));
    }
}

public class SnapshotPolicyTests
{
    [Theory]
    [InlineData(150, 5000, WalkPlan.Full)]  // fast: stay on full reads
    [InlineData(900, 800, WalkPlan.Full)]   // small: stay on full reads
    [InlineData(900, 5000, WalkPlan.Probe)] // big and slow: try the visible walk next time, not now
    public void FirstReadIsReturnedAndOnlyPlansTheNext(long ms, int nodes, WalkPlan expected) =>
        Assert.Equal(expected, SnapshotPolicy.AfterFirstRead(ms, nodes));

    [Theory]
    [InlineData(1000, 500, WalkPlan.Visible)]
    [InlineData(1000, 700, WalkPlan.Full)]
    [InlineData(1000, 900, WalkPlan.Full)]
    public void ProbeKeepsTheVisibleWalkOnlyWhenClearlyFaster(long full, long vis, WalkPlan expected) =>
        Assert.Equal(expected, SnapshotPolicy.AfterProbe(full, vis));

    [Theory]
    [InlineData(10, true)]
    [InlineData(59, true)]
    [InlineData(60, false)]
    public void UnknownWindowSettlesAtSixtyNodes(int nodes, bool needs) =>
        Assert.Equal(needs, SnapshotPolicy.NeedsSettle(null, nodes));

    [Theory]
    [InlineData(800, 800, false)] // re-observe of a settled window: no sleep
    [InlineData(800, 300, false)] // ordinary shrink (navigation, closed panel)
    [InlineData(800, 200, false)] // exactly a quarter is not a collapse
    [InlineData(800, 199, true)]  // below a quarter: AutoDisableAccessibility collapsed the tree
    [InlineData(800, 3, true)]
    [InlineData(30, 30, false)]   // a small Electron window that never reached 60 nodes no longer sleeps
    public void SettledWindowReSettlesOnlyOnCollapse(int settled, int nodes, bool needs) =>
        Assert.Equal(needs, SnapshotPolicy.NeedsSettle(settled, nodes));

    static SettleRead Full(int n) => new(n, false);
    static SettleRead Vis(int n) => new(n, true);

    /// <summary>Runs the production settle loop against scripted reads; re-reads are full reads, as in UiaService.</summary>
    static (int Pauses, SettleRead Used, SettleRead? Remember) Settle(SettleRead? settled, SettleRead first, params int[] rereads)
    {
        int pauses = 0, next = 0;
        var (tree, remember) = SnapshotPolicy.Settle(settled, first, r => r, () => Full(rereads[next++]), () => pauses++);
        return (pauses, tree, remember);
    }

    [Fact]
    public void FirstContactSettlesWhileTheTreeIsBuilt()
    {
        var (pauses, used, remember) = Settle(null, Full(10), 12, 40, 900);
        Assert.Equal(3, pauses);
        Assert.Equal(Full(900), used);
        Assert.Equal(Full(900), remember);
    }

    [Fact]
    public void ReObserveOfASettledWindowDoesNotSleep()
    {
        Assert.Equal((0, Full(880), (SettleRead?)Full(880)), Settle(Full(900), Full(880)));
        Assert.Equal(0, Settle(Full(900), Full(600)).Pauses);
    }

    [Fact]
    public void VisibleWalkIsNotComparedWithAFullReadBaseline()
    {
        // Settled at 5000 by a full read; the visible walk of the same big window sees 600: not a collapse.
        var (pauses, _, remember) = Settle(Full(5000), Vis(600));
        Assert.Equal(0, pauses);
        Assert.Equal(Vis(600), remember);
        // The next visible walk is compared with that one.
        Assert.Equal(0, Settle(remember, Vis(580)).Pauses);
        Assert.Equal(1, Settle(remember, Vis(20), 700).Pauses);
    }

    [Fact]
    public void CollapseIsRebuilt()
    {
        var (pauses, used, remember) = Settle(Full(600), Full(20), 700);
        Assert.Equal(1, pauses);
        Assert.Equal(Full(700), used);
        Assert.Equal(Full(700), remember);
    }

    [Fact]
    public void FailedRecoveryKeepsTheBaseline()
    {
        var baseline = Full(800);
        var (pauses, used, remember) = Settle(baseline, Full(5), 5, 5, 5, 5);
        Assert.Equal(SnapshotPolicy.MaxSettleRereads, pauses);
        Assert.Equal(Full(5), used);
        Assert.Null(remember); // the collapsed count must not become the new baseline
        Assert.Equal(SnapshotPolicy.MaxSettleRereads, Settle(baseline, Full(5), 5, 5, 5, 900).Pauses); // so the next observe tries again
    }

    [Fact]
    public void StableSmallerTreeStopsAfterOneSleep()
    {
        // Heavy page to a light one: 3000 to 400 looks like a collapse, but the re-read returns 400 again.
        var (pauses, _, remember) = Settle(Full(3000), Full(400), 400, 400, 400, 400);
        Assert.Equal(1, pauses);
        Assert.Equal(Full(400), remember);
    }

    [Fact]
    public void PersistentlySmallTreeSleepsOnce()
    {
        var (pauses, _, remember) = Settle(null, Full(30), 30, 30, 30, 30);
        Assert.Equal(4, pauses);
        Assert.Equal(Full(30), remember); // a never-settled window remembers what it has
        Assert.Equal(0, Settle(remember, Full(30)).Pauses);
    }
}
