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

    /// <summary>The settle loop of UiaService.SnapshotSettled, replayed against scripted read results.</summary>
    static int Reads(ReuseSafeCache<nint, int> settled, nint hwnd, long pid, params int[] reads)
    {
        int? known = settled.TryGet(hwnd, pid, out var n) ? n : null;
        int i = 0, count = reads[0];
        while (i < 4 && i + 1 < reads.Length && SnapshotPolicy.NeedsSettle(known, count)) count = reads[++i];
        settled.Set(hwnd, pid, count);
        return i; // re-reads, each after a 250 ms sleep
    }

    [Fact]
    public void SettleLoopRunsOnFirstContactAndCollapseOnly()
    {
        var settled = new ReuseSafeCache<nint, int>();
        Assert.Equal(2, Reads(settled, 5, 10, 12, 40, 900)); // first contact: tree still being built
        Assert.Equal(0, Reads(settled, 5, 10, 880));          // re-observe: no sleeps
        Assert.Equal(0, Reads(settled, 5, 10, 600));
        Assert.Equal(1, Reads(settled, 5, 10, 20, 700));      // collapsed below a quarter of 600: rebuilt
        Assert.Equal(1, Reads(settled, 5, 20, 20, 700));      // handle reused by another process: first contact again
    }

    [Fact]
    public void PersistentlySmallTreeSleepsOnce()
    {
        var settled = new ReuseSafeCache<nint, int>();
        Assert.Equal(4, Reads(settled, 9, 1, 30, 30, 30, 30, 30));
        Assert.Equal(0, Reads(settled, 9, 1, 30));
    }
}
