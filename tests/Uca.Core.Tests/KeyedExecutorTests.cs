using System.Collections.Concurrent;
using System.Diagnostics;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// P2.T2a: UIA reads run on a few dedicated threads, FIFO per window, under deadlines; a hung provider costs one
/// abandoned thread and quarantines its process instead of piling up threads. The fake work blocks on gates (or,
/// in the cap test, forever) the way a hung provider does.
/// </summary>
public class KeyedExecutorTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(10), Short = TimeSpan.FromMilliseconds(150);
    static ExecKey Win(long hwnd, long pid) => new(hwnd, pid);

    /// <summary>Polls until <paramref name="cond"/> holds (worker bookkeeping finishes just after a call returns).</summary>
    static void Eventually(Func<bool> cond)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            Assert.True(sw.ElapsedMilliseconds < 5000, "condition not reached in 5 s");
            Thread.Sleep(10);
        }
    }

    static UcaException Fails(Action a) => Assert.Throws<UcaException>(a);

    [Fact]
    public void WindowsQueueByHandleButQtWindowsShareTheirProcessQueue()
    {
        Assert.Equal(new ExecKey(100, 7), ExecKey.ForWindow(100, 7, "Notepad"));
        var a = ExecKey.ForWindow(100, 7, "Qt51517QWindowIcon");
        var b = ExecKey.ForWindow(200, 7, "Qt51517QWindowToolSaveBits");
        Assert.Equal(a, b); // one UI thread answers both
        Assert.Equal(7, a.Process);
        Assert.NotEqual(ExecKey.ForWindow(7, 9, "Notepad").Queue, a.Queue); // never meets a window handle
        Assert.NotEqual(ExecKey.ForWindow(100, 0, "x").Process, ExecKey.ForWindow(200, 0, "x").Process); // gone windows
    }

    [Fact]
    public void RunsOnANamedDedicatedThreadAndReturnsTheResult()
    {
        var ex = new KeyedExecutor(2, 4, "uia-test");
        var (name, pool) = ex.Run(Win(1, 1), "read", Long, () => (Thread.CurrentThread.Name, Thread.CurrentThread.IsThreadPoolThread));
        Assert.StartsWith("uia-test-", name);
        Assert.False(pool);
        Assert.Equal(new ExecutorStats(2, 0, 2, 0, 0), ex.Stats);
    }

    [Fact]
    public void ErrorsOfTheWorkReachTheCallerUnchanged()
    {
        var ex = new KeyedExecutor(1, 4, "t");
        var err = Assert.Throws<InvalidOperationException>(() => ex.Run<int>(Win(1, 1), "read", Long, () => throw new InvalidOperationException("boom")));
        Assert.Equal("boom", err.Message);
        Assert.Equal(5, ex.Run(Win(1, 1), "read", Long, () => 5)); // the worker survived
    }

    [Fact]
    public async Task OneKeyRunsOneCallAtATimeInArrivalOrder()
    {
        var ex = new KeyedExecutor(4, 4, "t");
        var order = new ConcurrentQueue<int>();
        int inside = 0, maxInside = 0;
        var gate = new ManualResetEventSlim();
        var first = ex.RunAsync(Win(1, 1), "read 0", Long, () => { gate.Wait(); order.Enqueue(0); return 0; });
        var rest = Enumerable.Range(1, 20).Select(i => ex.RunAsync(Win(1, 1), $"read {i}", Long, () =>
        {
            int now = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxInside, now);
            Thread.Sleep(1);
            order.Enqueue(i);
            Interlocked.Decrement(ref inside);
            return i;
        })).ToList();
        gate.Set();
        await Task.WhenAll([first, .. rest]);
        Assert.Equal(Enumerable.Range(0, 21), order);
        Assert.Equal(1, maxInside);
    }

    static void InterlockedMax(ref int target, int value)
    {
        int cur;
        while ((cur = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, cur) != cur) { }
    }

    [Fact]
    public void ASlowWindowDoesNotDelayAnotherWindow()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        try
        {
            var slow = ex.RunAsync(Win(1, 1), "telegram walk", Long, () => { gate.Wait(); return 1; });
            var sw = Stopwatch.StartNew();
            Assert.Equal(2, ex.Run(Win(2, 2), "notepad", Long, () => 2));
            Assert.True(sw.ElapsedMilliseconds < 2000);
            Assert.False(slow.IsCompleted);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void ANestedCallFromInsideAWorkerRunsInlineInsteadOfDeadlocking()
    {
        var ex = new KeyedExecutor(1, 4, "t"); // one worker: queueing the inner call would wait for itself
        int v = ex.Run(Win(1, 1), "snapshot", Long, () =>
        {
            var outer = Thread.CurrentThread;
            return ex.Run(Win(1, 1), "resolve", Short, () => Thread.CurrentThread == outer ? 7 : -1);
        });
        Assert.Equal(7, v);
    }

    [Fact]
    public void AQueuedCallPastItsDeadlineFailsBusyAndNamesTheCallAhead()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        try
        {
            _ = ex.RunAsync(Win(1, 1), "slow snapshot", Long, () => { gate.Wait(); return 0; });
            var err = Fails(() => ex.Run(Win(1, 1), "find", Short, () => 1));
            Assert.Equal(ErrorCodes.AppBusy, err.Code); // not TIMEOUT: plan conditions read that as "condition false"
            Assert.True(err.Retryable);
            Assert.Contains("call #1 slow snapshot", err.Message);
            Assert.Equal(0, ex.Stats.Stuck); // nothing ran, so no thread was given up
            Assert.Equal(0, ex.Stats.Quarantined);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void ARunningCallPastItsDeadlineIsAbandonedAndItsThreadReplaced()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        try
        {
            var sw = Stopwatch.StartNew();
            var err = Fails(() => ex.Run(Win(1, 1), "snapshot", Short, () => { gate.Wait(); return 0; }));
            Assert.Equal(ErrorCodes.AppHung, err.Code);
            Assert.True(err.Retryable);
            Assert.Contains("call #1 snapshot", err.Message);
            Assert.True(sw.ElapsedMilliseconds < 3000);
            Assert.Equal(new ExecutorStats(2, 1, 3, 0, 1), ex.Stats);
            Assert.Equal(3, ex.Run(Win(2, 2), "other app", Long, () => 3));
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void AQuarantinedProcessFailsFastUntilTheHungCallReturns()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        Fails(() => ex.Run(Win(1, 9), "snapshot", Short, () => { gate.Wait(); return 0; }));

        var sw = Stopwatch.StartNew();
        var err = Fails(() => ex.Run(Win(2, 9), "find in its other window", Long, () => 1)); // same process
        Assert.Equal(ErrorCodes.AppHung, err.Code);
        Assert.Contains("call #1 snapshot", err.Message);
        Assert.True(sw.ElapsedMilliseconds < 1000); // no wait for the 10 s deadline

        gate.Set(); // the app answers again
        Eventually(() => ex.Stats.Quarantined == 0);
        Assert.Equal(1, ex.Run(Win(2, 9), "find", Long, () => 1));
        Eventually(() => ex.Stats == new ExecutorStats(2, 0, 2, 0, 0)); // the extra thread left the pool
    }

    [Fact]
    public void CallsQueuedForAProcessFailAtOnceWhenItHangs()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        try
        {
            var hung = ex.RunAsync(Win(1, 9), "snapshot", Short, () => { gate.Wait(); return 0; });
            var queued = ex.RunAsync(Win(1, 9), "resolve", Long, () => 1);
            var sw = Stopwatch.StartNew();
            var err = Assert.Throws<UcaException>(() => queued.GetAwaiter().GetResult());
            Assert.Equal(ErrorCodes.AppHung, err.Code);
            Assert.True(sw.ElapsedMilliseconds < 3000);
            Assert.Equal(0, ex.Stats.Queued);
            Assert.Equal(ErrorCodes.AppHung, Assert.Throws<UcaException>(() => hung.GetAwaiter().GetResult()).Code);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void AHungAppHoldsOneThreadHoweverOftenItIsRetried()
    {
        // The provider never returns, although the app's UI thread would answer a ping: retries must not drain the pool.
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        try
        {
            Fails(() => ex.Run(Win(1, 9), "snapshot", Short, () => { gate.Wait(); return 0; }));
            for (int i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                var err = Fails(() => ex.Run(Win(1 + i % 3, 9), "find", Short, () => { gate.Wait(); return 0; }));
                Assert.Equal(ErrorCodes.AppHung, err.Code);
                Assert.True(sw.ElapsedMilliseconds < 1000); // refused up front, never queued
            }
            Assert.Equal(new ExecutorStats(2, 1, 3, 0, 1), ex.Stats);
            for (int pid = 10; pid < 15; pid++) Assert.Equal(pid, ex.Run(Win(pid, pid), "other app", Long, () => pid));
        }
        finally { gate.Set(); }
        Eventually(() => ex.Stats == new ExecutorStats(2, 0, 2, 0, 0));
    }

    [Fact]
    public void TheQuarantineLastsUntilEveryHungCallOfTheProcessReturns()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var g1 = new ManualResetEventSlim();
        var g2 = new ManualResetEventSlim();
        try
        {
            var a = ex.RunAsync(Win(1, 9), "snapshot", Short, () => { g1.Wait(); return 0; });
            var b = ex.RunAsync(Win(2, 9), "snapshot", Short, () => { g2.Wait(); return 0; }); // its other window
            Assert.Equal(ErrorCodes.AppHung, Assert.Throws<UcaException>(() => a.GetAwaiter().GetResult()).Code);
            Assert.Equal(ErrorCodes.AppHung, Assert.Throws<UcaException>(() => b.GetAwaiter().GetResult()).Code);
            Assert.Equal((2, 1), (ex.Stats.Stuck, ex.Stats.Quarantined));

            g1.Set();
            Eventually(() => ex.Stats.Stuck == 1);
            Assert.Equal(1, ex.Stats.Quarantined); // window 2's call is still stuck in the app
            Assert.Equal(ErrorCodes.AppHung, Fails(() => ex.Run(Win(1, 9), "find", Long, () => 1)).Code);

            g2.Set();
            Eventually(() => ex.Stats.Quarantined == 0);
            Assert.Equal(1, ex.Run(Win(1, 9), "find", Long, () => 1));
        }
        finally { g1.Set(); g2.Set(); }
    }

    [Fact]
    public void WorkThatNeverReturnsCannotGrowThePoolPastTheCap()
    {
        const int workers = 2, cap = 4;
        var ex = new KeyedExecutor(workers, cap, "t");
        // Every app hangs forever, like a deadlocked provider: nothing ever releases these threads.
        for (int pid = 1; pid <= 20; pid++)
        {
            var err = Fails(() => ex.Run(Win(pid, pid), "snapshot", TimeSpan.FromMilliseconds(60), () => { Thread.Sleep(Timeout.Infinite); return 0; }));
            Assert.Equal(ErrorCodes.AppHung, err.Code);
            Assert.True(ex.Stats.Threads <= workers + cap, $"{ex.Stats.Threads} threads after app {pid}");
        }
        var s = ex.Stats;
        Assert.Equal(new ExecutorStats(0, workers + cap, workers + cap, 0, workers + cap), s);

        // No live worker left: a new call fails at once instead of waiting for its deadline.
        var sw = Stopwatch.StartNew();
        var last = Fails(() => ex.Run(Win(99, 99), "notepad", Long, () => 1));
        Assert.Equal(ErrorCodes.AppHung, last.Code);
        Assert.Contains("stuck", last.Message);
        Assert.True(sw.ElapsedMilliseconds < 1000);
        Assert.Equal(workers + cap, ex.Stats.Threads);
    }

    [Fact]
    public void ALongWalkSeesItsDeadlinePassAndCanStopEarly()
    {
        var ex = new KeyedExecutor(1, 4, "t");
        Assert.False(KeyedExecutor.CurrentExpired); // not on a worker
        var stopped = new ManualResetEventSlim();
        var err = Fails(() => ex.Run(Win(1, 1), "bfs", Short, () =>
        {
            int trips = 0;
            while (!KeyedExecutor.CurrentExpired) { Thread.Sleep(5); trips++; } // one provider round trip per loop
            stopped.Set();
            return trips;
        }));
        Assert.Equal(ErrorCodes.AppHung, err.Code);
        Assert.True(stopped.Wait(5000));
        Eventually(() => ex.Stats == new ExecutorStats(1, 0, 1, 0, 0)); // the walk ended, so its thread rejoined
    }

    [Fact]
    public async Task AnAsyncCallerDoesNotHoldAThreadWhileTheReadRuns()
    {
        var ex = new KeyedExecutor(1, 4, "t");
        var gate = new ManualResetEventSlim();
        var task = ex.RunAsync(Win(1, 1), "wait check", Long, () => { gate.Wait(); return 42; });
        Assert.False(task.IsCompleted); // returned before the work finished
        gate.Set();
        Assert.Equal(42, await task);
    }

    [Fact]
    public async Task AnExpiredQueuedCallLeavesTheLaneUsable()
    {
        var ex = new KeyedExecutor(1, 4, "t");
        var gate = new ManualResetEventSlim();
        var slow = ex.RunAsync(Win(1, 1), "slow", Long, () => { gate.Wait(); return 1; });
        Assert.Equal(ErrorCodes.AppBusy, Fails(() => ex.Run(Win(1, 1), "a", Short, () => 2)).Code);
        Assert.Equal(ErrorCodes.AppBusy, Fails(() => ex.Run(Win(2, 2), "b", Short, () => 3)).Code); // the only worker is busy
        gate.Set();
        Assert.Equal(1, await slow);
        Assert.Equal(4, ex.Run(Win(1, 1), "again", Long, () => 4));
        Assert.Equal(5, ex.Run(Win(2, 2), "again", Long, () => 5));
        Assert.Equal(0, ex.Stats.Queued);
    }
}
