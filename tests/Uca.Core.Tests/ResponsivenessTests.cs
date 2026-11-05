using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// P2.T2b: hung (OS verdict) fails fast with APP_HUNG; a 50 ms WM_NULL that times out is only busy and backs off inside
/// the caller's budget before APP_BUSY; a ping that times out while our own call runs in the app is not busy. The fake
/// clock advances 50 ms per unanswered ping and by every sleep, like the real probe.
/// </summary>
public class ResponsivenessTests
{
    sealed class FakeApp(params AppState[] script)
    {
        int _i;
        public long Now;
        public readonly List<int> Sleeps = [];
        public int Probes => _i;

        public AppState Probe()
        {
            var s = script[Math.Min(_i++, script.Length - 1)];
            if (s == AppState.Busy) Now += 50; // the ping waited out its timeout
            return s;
        }

        public long Admit(TimeSpan budget) => Responsiveness.Admit("snapshot", Probe, budget, ms => { Sleeps.Add(ms); Now += ms; }, () => Now);
    }

    static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(true, Ping.Answered, false, AppState.Hung)]
    [InlineData(true, Ping.TimedOut, true, AppState.Hung)] // the OS verdict wins even while we run
    [InlineData(false, Ping.Answered, false, AppState.Healthy)]
    [InlineData(false, Ping.Answered, true, AppState.Healthy)]
    [InlineData(false, Ping.TimedOut, false, AppState.Busy)]
    [InlineData(false, Ping.TimedOut, true, AppState.Healthy)] // busy answering our own UIA call
    [InlineData(false, Ping.Gone, false, AppState.Gone)]
    public void ClassifiesHungBusyHealthyAndGone(bool osHung, Ping ping, bool ours, AppState expected) =>
        Assert.Equal(expected, Responsiveness.Classify(osHung, ping, ours));

    [Fact]
    public void PingTimeoutIs50Ms() => Assert.Equal(50, Responsiveness.PingTimeout.TotalMilliseconds);

    [Fact]
    public void AHealthyAppIsAdmittedAtOnce()
    {
        var app = new FakeApp(AppState.Healthy);
        Assert.Equal(0, app.Admit(Budget));
        Assert.Empty(app.Sleeps);
        Assert.Equal(1, app.Probes);
    }

    [Fact]
    public void AGoneWindowProceedsAndFailsInTheReadItself()
    {
        var app = new FakeApp(AppState.Gone);
        Assert.Equal(0, app.Admit(Budget));
        Assert.Empty(app.Sleeps);
    }

    [Fact]
    public void AHungAppFailsFastWithAppHungWithoutWaiting()
    {
        var app = new FakeApp(AppState.Hung);
        var ex = Assert.Throws<UcaException>(() => app.Admit(Budget));
        Assert.Equal(ErrorCodes.AppHung, ex.Code);
        Assert.True(ex.Retryable);
        Assert.Empty(app.Sleeps);
        Assert.Equal(0, app.Now);
    }

    [Fact]
    public void ABusyAppBacksOffUntilItAnswers()
    {
        var app = new FakeApp(AppState.Busy, AppState.Busy, AppState.Busy, AppState.Healthy);
        long spent = app.Admit(Budget);
        Assert.Equal([50, 100, 200], app.Sleeps); // doubling back-off
        Assert.Equal(3 * 50 + 350, spent); // three unanswered pings plus the sleeps: the caller's deadline shrinks by it
        Assert.Equal(app.Now, spent);
    }

    [Fact]
    public void AnAppBusyPastTheBudgetFailsWithAppBusyInsideTheBudget()
    {
        var app = new FakeApp(AppState.Busy);
        var ex = Assert.Throws<UcaException>(() => app.Admit(Budget));
        Assert.Equal(ErrorCodes.AppBusy, ex.Code);
        Assert.True(ex.Retryable);
        Assert.True(app.Sleeps.Sum() + 50 * (app.Probes - 1) <= Budget.TotalMilliseconds, "slept past the budget");
        Assert.InRange(app.Now, (long)Budget.TotalMilliseconds, (long)Budget.TotalMilliseconds + 50); // + the last ping
        Assert.All(app.Sleeps, ms => Assert.InRange(ms, 1, 800)); // capped back-off
    }

    [Fact]
    public void ABusyAppThatTurnsHungFailsWithAppHung()
    {
        var app = new FakeApp(AppState.Busy, AppState.Busy, AppState.Hung);
        Assert.Equal(ErrorCodes.AppHung, Assert.Throws<UcaException>(() => app.Admit(Budget)).Code);
        Assert.Equal([50, 100], app.Sleeps);
    }

    [Fact]
    public void AZeroBudgetNeverSleeps()
    {
        var app = new FakeApp(AppState.Busy);
        Assert.Equal(ErrorCodes.AppBusy, Assert.Throws<UcaException>(() => app.Admit(TimeSpan.Zero)).Code);
        Assert.Empty(app.Sleeps);
    }

    [Fact]
    public async Task ExecutorReportsOurRunningCallsAndQuarantinePerProcess()
    {
        var ex = new KeyedExecutor(2, 4, "t");
        var gate = new ManualResetEventSlim();
        var started = new ManualResetEventSlim();
        try
        {
            Assert.False(ex.OnWorker);
            var running = ex.RunAsync(new ExecKey(1, 9), "snapshot", TimeSpan.FromSeconds(10), () =>
            {
                started.Set();
                gate.Wait();
                return ex.OnWorker;
            });
            Assert.True(started.Wait(5000));
            Assert.Equal((1, false), ex.Load(9));
            Assert.Equal((0, false), ex.Load(8)); // other processes see no load of ours
            gate.Set();
            Assert.True(await running);
        }
        finally { gate.Set(); }

        var hang = new ManualResetEventSlim();
        try
        {
            Assert.Throws<UcaException>(() => ex.Run(new ExecKey(2, 7), "find", TimeSpan.FromMilliseconds(150), () => { hang.Wait(); return 0; }));
            Assert.Equal((0, true), ex.Load(7)); // abandoned: no longer running in a lane, but quarantined
        }
        finally { hang.Set(); }
    }
}
