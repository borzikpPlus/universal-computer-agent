using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// P2.T19 with a fake executor: it drives <see cref="PlanBursts{T}"/> the way the host's ForegroundAsync does (join, or
/// open; run the body; keep or close) and counts the bursts opened and wrapped up, i.e. the focus flips of a plan.
/// </summary>
public class PlanBurstsTests
{
    sealed class Burst(int id) { public int Id = id; public bool Pinned; }

    sealed class FakeHost
    {
        public readonly List<int> Closed = [];
        public int Opened, Joined, Escalated;
        public long Now = 1000, ShieldLeft = 4000;
        public bool UserChose, Stop;
        public readonly PlanBursts<Burst> Plan;
        public FakeHost(bool planning = true)
        {
            Plan = new(b => Closed.Add(b.Id)) { Planning = planning };
        }

        PlanBursts<Burst>.Facts Facts() => new(Now, Plan.Current is null ? 0 : ShieldLeft, UserChose, Stop, Plan.Current?.Pinned ?? false);

        /// <summary>One step that needs a burst; ms is how long its body takes.</summary>
        public void Step(int pid, bool keyboard = true, bool mergeable = true, bool fail = false, int ms = 100)
        {
            Plan.BeforeStep(sleeps: false, Facts());
            var join = Plan.TryJoin(pid, mergeable, keyboard, Facts());
            if (join != PlanBursts<Burst>.Join.No)
            {
                Joined++;
                if (join == PlanBursts<Burst>.Join.WithMouse) { Escalated++; Plan.Current!.Pinned = false; }
                Now += ms;
                if (fail) Plan.Close();
                return;
            }
            var b = new Burst(++Opened) { Pinned = keyboard };
            long openedAt = Now;
            Now += ms;
            if (fail || !Plan.Keep(b, pid, mergeable, openedAt)) Closed.Add(b.Id);
        }

        public void Sleep(int ms)
        {
            Plan.BeforeStep(sleeps: true, Facts());
            Now += ms;
        }

        public void Read(int ms = 50)
        {
            Plan.BeforeStep(sleeps: false, Facts());
            Now += ms;
        }

        public void End() => Plan.Close();
    }

    [Fact]
    public void StepsInOneAppShareOneBurst()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Step(7);
        h.Read();
        h.Step(7);
        Assert.Empty(h.Closed); // nothing given back between the steps
        h.End();
        Assert.Equal((1, 2), (h.Opened, h.Joined));
        Assert.Equal([1], h.Closed);
    }

    [Fact]
    public void AnotherAppClosesTheBurstFirst()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Step(8);
        Assert.Equal([1], h.Closed);
        h.Step(8);
        h.End();
        Assert.Equal((2, 1), (h.Opened, h.Joined));
        Assert.Equal([1, 2], h.Closed);
    }

    [Fact]
    public void AStepThatDoesNotMergeClosesItAndRunsAlone()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Step(7, mergeable: false); // launch, window op, browser tab action
        Assert.Equal([1, 2], h.Closed);
        Assert.Null(h.Plan.Current);
    }

    [Fact]
    public void BrowserTabStepsHaveNoAppAndNeverJoin()
    {
        var h = new FakeHost();
        h.Step(0);
        h.Step(0);
        Assert.Equal((2, 0), (h.Opened, h.Joined));
        Assert.Equal([1, 2], h.Closed);
    }

    [Fact]
    public void TheHoldIsCappedAtTwoSeconds()
    {
        var h = new FakeHost();
        h.Step(7, ms: 700);  // opened at 1000
        h.Step(7, ms: 700);  // 1700: joins
        h.Step(7, ms: 700);  // 2400: joins (1400 ms old)
        h.Step(7, ms: 100);  // 3100: 2100 ms old -> closed before the step, a new burst
        Assert.Equal((2, 2), (h.Opened, h.Joined));
        Assert.Equal([1], h.Closed);
    }

    [Fact]
    public void ReadsDoNotStretchTheHoldPastTheCap()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Read(1200);
        h.Read(1200); // the burst is 1300 ms old before this read: still open
        Assert.Empty(h.Closed);
        h.Read(); // 2500 ms old: closed before this read
        Assert.Equal([1], h.Closed);
    }

    [Fact]
    public void ASleepClosesIt()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Sleep(300);
        Assert.Equal([1], h.Closed);
        h.Step(7);
        Assert.Equal(2, h.Opened);
    }

    [Fact]
    public void AFailedStepEndsTheBurst()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Step(7, fail: true); // joined, then failed (a stale ref, a precondition)
        Assert.Equal([1], h.Closed);
        h.Step(7);
        Assert.Equal(2, h.Opened); // the next step starts from a fresh burst
    }

    [Fact]
    public void AFailedFirstStepKeepsNothingOpen()
    {
        var h = new FakeHost();
        h.Step(7, fail: true);
        Assert.Equal([1], h.Closed);
        Assert.Null(h.Plan.Current);
    }

    [Theory]
    [InlineData(1999)] // not enough left for the wrap-up
    [InlineData(0)]    // expired, or Esc ended it
    [InlineData(long.MaxValue)] // no shield open any more
    public void AShieldThatCannotCoverTheWrapUpCloses(long left)
    {
        var h = new FakeHost();
        h.Step(7);
        h.ShieldLeft = left;
        h.Step(7);
        Assert.Equal((2, 0), (h.Opened, h.Joined));
    }

    [Fact]
    public void TheUsersOwnPickOrAStopCloses()
    {
        var h = new FakeHost();
        h.Step(7);
        h.UserChose = true;
        h.Read();
        Assert.Equal([1], h.Closed);

        var g = new FakeHost();
        g.Step(7);
        g.Stop = true; // Esc, control off, an approval to re-check
        g.Step(7);
        Assert.Equal((2, 0), (g.Opened, g.Joined));
    }

    [Fact]
    public void AMouseStepInAPinnedBurstJoinsWithEscalation()
    {
        var h = new FakeHost();
        h.Step(7, keyboard: true);
        h.Step(7, keyboard: false);
        Assert.Equal((1, 1, 1), (h.Opened, h.Joined, h.Escalated));
        h.Step(7, keyboard: false); // no longer pinned: a plain join
        Assert.Equal((2, 1), (h.Joined, h.Escalated));
    }

    [Fact]
    public void OutsideAPlanEveryBurstClosesAtOnce()
    {
        var h = new FakeHost(planning: false);
        h.Step(7);
        h.Step(7);
        Assert.Equal([1, 2], h.Closed);
        Assert.Equal(0, h.Joined);
    }

    [Fact]
    public void CloseWrapsUpOnceEvenWhenTheWrapUpThrows()
    {
        int calls = 0;
        var p = new PlanBursts<Burst>(_ => { calls++; throw new InvalidOperationException(); }) { Planning = true };
        Assert.True(p.Keep(new Burst(1), 7, mergeable: true, openedAt: 0));
        Assert.Throws<InvalidOperationException>(p.Close);
        p.Close();
        Assert.Equal(1, calls);
        Assert.Null(p.Current);
    }

    [Fact]
    public void KeepingAnotherBurstWrapsTheOlderOneUpFirst()
    {
        var closed = new List<int>();
        var p = new PlanBursts<Burst>(b => closed.Add(b.Id)) { Planning = true };
        p.Keep(new Burst(1), 7, true, 0);
        p.Keep(new Burst(2), 7, true, 10);
        Assert.Equal([1], closed);
        Assert.Equal(2, p.Current!.Id);
    }
}
