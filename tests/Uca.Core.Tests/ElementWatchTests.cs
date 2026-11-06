using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>Element WinEvents (P1.T19): which processes are watched, idle TTL, the storm breaker, and the settle clock (P1.T7).</summary>
public class ElementWatchTests
{
    long _now = 1_000_000;
    ElementWatch New() => new(() => _now);

    [Fact]
    public void AtMostSixProcessesTheOneUsedLongestAgoGoesFirst()
    {
        var w = New();
        for (int pid = 1; pid <= ElementWatch.MaxWatched; pid++, _now += 10)
            Assert.Equal((WatchVerdict.Hook, 0), w.Use(pid));
        w.Use(1); // used again: now the freshest
        _now += 10;
        Assert.Equal((WatchVerdict.Hook, 2), w.Use(7)); // 2 is the stalest
        Assert.False(w.Hooked(2));
        Assert.True(w.Hooked(1));
        Assert.Equal((WatchVerdict.None, 0), w.Use(7)); // already hooked
        Assert.Equal((WatchVerdict.None, 0), w.Use(0));
    }

    [Fact]
    public void UnusedForTwoMinutesIsUnhooked()
    {
        var w = New();
        w.Use(10);
        w.Use(20);
        _now += ElementWatch.IdleMs - 1;
        w.Use(20);
        Assert.Empty(w.Tick().Unhook);
        _now += 1;
        var (unhook, hook) = w.Tick();
        Assert.Equal([10], unhook);
        Assert.Empty(hook);
        Assert.False(w.Hooked(10));
        Assert.Equal((WatchVerdict.Hook, 0), w.Use(10)); // used again: watched again
    }

    [Fact]
    public void EventsAreSignalsOnlyWhileHooked()
    {
        var w = New();
        Assert.Equal(WatchVerdict.None, w.OnEvent(5)); // not watched: ignored
        Assert.True(w.LastSignal(5) < 0);
        w.Use(5);
        _now += 40;
        w.OnEvent(5);
        Assert.Equal(_now, w.LastSignal(5));
    }

    [Fact]
    public void AFloodOfTwoSecondsPausesTheProcessForAMinute()
    {
        var w = New();
        w.Use(5);
        WatchVerdict last = WatchVerdict.None;
        int sent = 0;
        // 600 events a second (one every ~1.67 ms) until the breaker trips.
        for (int i = 0; i < 3000 && last != WatchVerdict.Unhook; i++, sent++)
        {
            _now = 1_000_000 + i * 1000L / 600;
            last = w.OnEvent(5);
        }
        Assert.Equal(WatchVerdict.Unhook, last);
        Assert.InRange(_now - 1_000_000, ElementWatch.StormMs, ElementWatch.StormMs + 1000);
        Assert.False(w.Hooked(5));
        Assert.Equal(WatchVerdict.None, w.OnEvent(5)); // paused: not a signal
        Assert.Equal((WatchVerdict.None, 0), w.Use(5)); // nor hooked again while paused

        _now += ElementWatch.PauseMs - 1;
        Assert.Empty(w.Tick().Hook);
        _now += 1;
        Assert.Equal([5], w.Tick().Hook); // still in use: back on
        Assert.True(w.Hooked(5));
    }

    [Fact]
    public void BusyButBelowTheRateIsNoStorm()
    {
        var w = New();
        w.Use(5);
        for (int i = 0; i < 400 * 10; i++) // 400 a second for 10 s
        {
            _now = 1_000_000 + i * 1000L / 400;
            Assert.Equal(WatchVerdict.None, w.OnEvent(5));
        }
        Assert.True(w.Hooked(5));
    }

    [Fact]
    public void SettleWithoutSignalsIsTheFixedWait()
    {
        Assert.Equal(150, SettleClock.Remaining(false, actedAt: 1000, now: 1000, lastSignal: 0));
        Assert.Equal(50, SettleClock.Remaining(false, 1000, 1100, 0));
        Assert.Equal(0, SettleClock.Remaining(false, 1000, 1200, 5000)); // signals do not count for a class without them
    }

    [Fact]
    public void SettleNeverEndsBeforeTheFixedWaitAndGoesOnWhileSignalsCome()
    {
        long acted = 10_000;
        // Nothing reacted: the fixed 150 ms.
        Assert.Equal(100, SettleClock.Remaining(true, acted, acted + 50, lastSignal: acted - 500));
        Assert.Equal(0, SettleClock.Remaining(true, acted, acted + 150, acted - 500));
        // A quick reaction at 10 ms still waits the 150 (the content after it may matter).
        Assert.Equal(40, SettleClock.Remaining(true, acted, acted + 110, acted + 10));
        // Signals at 140 ms: on until 100 ms of quiet (240).
        Assert.Equal(60, SettleClock.Remaining(true, acted, acted + 180, acted + 140));
        Assert.Equal(0, SettleClock.Remaining(true, acted, acted + 240, acted + 140));
        // Signals keep coming: capped at 600 ms.
        Assert.Equal(50, SettleClock.Remaining(true, acted, acted + 550, acted + 540));
        Assert.Equal(0, SettleClock.Remaining(true, acted, acted + 600, acted + 595));
    }

    [Fact]
    public void PageSettlesOnItsDomSignals()
    {
        long acted = 10_000;
        // No change reported since the action: the 150 ms floor.
        Assert.Equal(150, SettleClock.PageRemaining(acted, acted, lastSignal: 0));
        Assert.Equal(0, SettleClock.PageRemaining(acted, acted + 150, acted - 1));
        // A page re-rendering signals at most every 150 ms: 140 ms after its last signal it is not quiet yet.
        Assert.Equal(60, SettleClock.PageRemaining(acted, acted + 160, acted + 20));
        Assert.Equal(0, SettleClock.PageRemaining(acted, acted + 220, acted + 20));
        // The next signal (170) keeps it on, until 200 ms after it.
        Assert.Equal(110, SettleClock.PageRemaining(acted, acted + 260, acted + 170));
        // Changing all along: 600 ms at most.
        Assert.Equal(20, SettleClock.PageRemaining(acted, acted + 580, acted + 570));
        Assert.Equal(0, SettleClock.PageRemaining(acted, acted + 600, acted + 590));
    }

    [Fact]
    public void AStreamBeforeTheActionAndOtherWindowsDoNotCount()
    {
        Assert.True(SettleClock.Streaming(signalBefore: 9_950, actStart: 10_000)); // events 50 ms before: a stream
        Assert.False(SettleClock.Streaming(9_800, 10_000));
        var w = New();
        w.Use(5);
        w.OnEvent(5, root: 100); // the chat window streams
        Assert.Equal(_now, w.LastSignalIn(100));
        Assert.True(w.LastSignalIn(200) < 0); // the acted window saw nothing
    }
}
