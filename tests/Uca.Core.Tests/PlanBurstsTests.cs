using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// P2.T19 with a fake executor: it drives <see cref="PlanBursts{T}"/> the way the host does (BeforeStep for every plan
/// step; for one that needs a burst: join, or open; run the body; keep for the next step or close) and counts the
/// bursts opened and wrapped up, i.e. the focus flips of a plan.
/// </summary>
public class PlanBurstsTests
{
    sealed class Burst(int id) { public int Id = id; public bool Pinned, MouseHeld; }

    sealed class FakeHost
    {
        public readonly List<int> Closed = [];
        public int Opened, Joined, Escalated;
        public long Now = 1000, ShieldLeft = 4000;
        public bool UserChose, Stop, PinFails;
        public readonly PlanBursts<Burst> Plan;
        public FakeHost(bool planning = true)
        {
            Plan = new(b => Closed.Add(b.Id)) { Planning = planning };
        }

        PlanBursts<Burst>.Facts Facts() => new(Now, Plan.Current is null ? 0 : ShieldLeft, UserChose, Stop,
            Plan.Current?.Pinned ?? false, Plan.Current?.MouseHeld ?? true);

        /// <summary>One input step that needs a burst; keepNext: the plan's next step may join (PlanSteps.KeepsFor).</summary>
        public void Step(int pid, bool keyboard = true, bool mergeable = true, bool fail = false, int ms = 100, bool keepNext = true)
        {
            Plan.BeforeStep(closes: false, Facts());
            var join = Plan.TryJoin(pid, mergeable, keyboard, Facts());
            if (join != PlanBursts<Burst>.Join.No)
            {
                Joined++;
                if (join == PlanBursts<Burst>.Join.WithMouse)
                {
                    Escalated++;
                    (Plan.Current!.Pinned, Plan.Current.MouseHeld) = (false, true);
                }
                Now += ms;
                if (fail || !keepNext) Plan.Close();
                return;
            }
            var b = new Burst(++Opened) { Pinned = keyboard && !PinFails, MouseHeld = !keyboard };
            long openedAt = Now;
            Now += ms;
            if (fail || !keepNext || !Plan.Keep(b, pid, mergeable, openedAt)) Closed.Add(b.Id);
        }

        /// <summary>Any step that may not join: a read, wait, sleep, branch, launch, window op, tab action.</summary>
        public void Other(int ms = 50)
        {
            Plan.BeforeStep(closes: true, Facts());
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
        h.Step(7);
        Assert.Empty(h.Closed); // nothing given back between the steps
        h.End();
        Assert.Equal((1, 2), (h.Opened, h.Joined));
        Assert.Equal([1], h.Closed);
    }

    [Fact]
    public void TheLastStepThatJoinsClosesItRightAfterItself()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Step(7, keepNext: false); // the plan's next step is not one that may join
        Assert.Equal([1], h.Closed);
        Assert.Null(h.Plan.Current);
    }

    [Fact]
    public void NotKeptWhenTheNextStepMayNotJoin()
    {
        var h = new FakeHost();
        h.Step(7, keepNext: false);
        Assert.Equal([1], h.Closed);
        Assert.Null(h.Plan.Current);
    }

    [Fact]
    public void AnyOtherStepClosesItFirst()
    {
        var h = new FakeHost();
        h.Step(7);
        h.Other(); // the user's input is never held while UCA reads, waits, sleeps or navigates
        Assert.Equal([1], h.Closed);
        h.Step(7);
        Assert.Equal(2, h.Opened);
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
        h.Step(7);
        Assert.Equal((2, 0), (h.Opened, h.Joined));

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
        h.Step(7, keyboard: false); // the mouse is held now: a plain join
        Assert.Equal((2, 1), (h.Joined, h.Escalated));
    }

    /// <summary>A keyboard burst with nothing pinned (the user's window topmost, or none) still leaves their cursor live.</summary>
    [Fact]
    public void AMouseStepInAnUnpinnedKeyboardBurstEscalatesToo()
    {
        var h = new FakeHost { PinFails = true };
        h.Step(7, keyboard: true);
        h.Step(7, keyboard: false);
        Assert.Equal(1, h.Escalated);
    }

    [Fact]
    public void KeyboardStepsInAMouseBurstJustJoin()
    {
        var h = new FakeHost();
        h.Step(7, keyboard: false);
        h.Step(7, keyboard: true);
        Assert.Equal((1, 0), (h.Joined, h.Escalated));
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

    // ---- which plan steps may join ----

    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData("""{"action":"click","target":"w5.e3"}""")]
    [InlineData("""{"action":"right_click","target":"w5.e3"}""")]
    [InlineData("""{"action":"type","text":"hi"}""")]
    [InlineData("""{"action":"key","keys":"Down Enter","target":"w5"}""")]
    [InlineData("""{"action":"click","target":"w5","at":[10,20]}""")]
    [InlineData("""{"action":"click","target":"w5.e3","expect":{"exists":{"role":"menu"}}}""")] // it may join; it only keeps nothing open after
    public void InputActsOnAWindowMayJoin(string step) => Assert.True(PlanSteps.MayJoin(J(step)));

    [Theory]
    [InlineData("""{"action":"click","target":"t3.e5"}""")]  // a tab: its DOM path can take seconds
    [InlineData("""{"action":"click","window":{"process":"notepad"},"query":{"role":"menuitem","name":"Файл"}}""")] // a search
    [InlineData("""{"action":"click","query":{"role":"button","name":"Send"}}""")]
    [InlineData("""{"action":"click","target":"c7","at":[10,20]}""")]   // a capture: OCR is checked first
    [InlineData("""{"action":"click","target":"c7.o3"}""")]
    [InlineData("""{"action":"click","target":"w3.e5","sleepMs":5000}""")] // the runner sleeps first
    [InlineData("""{"action":"click","target":"w3.e5","wait":{"exists":{"role":"menu"}}}""")]
    [InlineData("""{"action":"type","target":" t3","text":"x"}""")]
    [InlineData("""{"action":"launch","app":"notepad"}""")]
    [InlineData("""{"action":"window","target":"w5","op":"minimize"}""")]
    [InlineData("""{"action":"focus","target":"w5.e3"}""")]
    [InlineData("""{"action":"navigate","target":"w5","url":"x"}""")]
    [InlineData("""{"action":"eval","target":"t3","text":"1"}""")]
    [InlineData("""{"action":"${what}","target":"w5.e3"}""")]
    [InlineData("""{"action":"click","target":"${ref}"}""")]
    [InlineData("""{"read":{"target":"w5.e3"},"as":"v"}""")]
    [InlineData("""{"wait":{"exists":{"role":"menu"}},"timeoutMs":500}""")]
    [InlineData("""{"sleepMs":200}""")]
    [InlineData("""{"if":{"exists":{"role":"menu"}},"then":[]}""")]
    [InlineData("""{"retry":2,"steps":[{"action":"click","target":"w5.e3"}]}""")]
    [InlineData("""{"set":{"a":"b"}}""")]
    public void EverythingElseMayNot(string step) => Assert.False(PlanSteps.MayJoin(J(step)));

    [Theory]
    [InlineData("""{"action":"click","target":"w5.e3"}""", "w5")]
    [InlineData("""{"action":"key","target":"w12","keys":"Enter"}""", "w12")]
    [InlineData("""{"action":"type","text":"x"}""", null)]
    public void WindowOfTheNextStep(string step, string? win) => Assert.Equal(win, PlanSteps.WindowOf(J(step)));

    [Fact]
    public void KeepsOnlyForAJoiningNextStepAndWithoutAnExpect()
    {
        var click = J("""{"action":"click","target":"w5.e3"}""");
        var read = J("""{"read":{"target":"w5.e3"},"as":"v"}""");
        Assert.True(PlanSteps.KeepsFor(click, click));
        Assert.False(PlanSteps.KeepsFor(click, read));
        Assert.False(PlanSteps.KeepsFor(click, null)); // the last step of its list
        Assert.False(PlanSteps.KeepsFor(J("""{"action":"click","target":"w5.e3","expect":{"exists":{"role":"menu"}}}"""), click));
    }
}
