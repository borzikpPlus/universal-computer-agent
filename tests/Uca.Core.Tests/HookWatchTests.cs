using Uca.Core;

namespace Uca.Core.Tests;

public class HookWatchTests
{
    long _now = 10_000, _sys = 9_000, _hooks;
    readonly HookWatch _w = new();

    string? Tick(bool input, bool hooksSee, bool blind = false)
    {
        _now += 1000;
        if (input) _sys = _now - 10;
        if (input && hooksSee) _hooks += 5;
        return _w.Sample(_now, _sys, _hooks, blind);
    }

    [Fact]
    public void NormalTrafficStaysHealthy()
    {
        for (int i = 0; i < 20; i++) Assert.Null(Tick(input: i % 3 != 0, hooksSee: true));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void ARemovedHookIsSuspectAfterUnseenInputGoesOn()
    {
        Tick(input: true, hooksSee: true);
        Assert.Null(Tick(input: true, hooksSee: false)); // one second of unseen input: could be a race
        Assert.Null(Tick(input: true, hooksSee: false));
        Assert.Equal("suspect", Tick(input: true, hooksSee: false));
        Assert.Null(Tick(input: true, hooksSee: false)); // reported once
        Assert.Equal("recovered", Tick(input: true, hooksSee: true));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void ABreakInTheInputStartsTheEvidenceOver()
    {
        Tick(input: true, hooksSee: true);
        Tick(input: true, hooksSee: false);
        Tick(input: false, hooksSee: false); // the user stopped: nothing to compare
        Tick(input: true, hooksSee: false);
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void InputTheHooksCannotSeeDoesNotCount()
    {
        Tick(input: true, hooksSee: true);
        for (int i = 0; i < 10; i++) Assert.Null(Tick(input: true, hooksSee: false, blind: true)); // elevated window, lock screen
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void IdleIsNotSuspect()
    {
        for (int i = 0; i < 10; i++) Assert.Null(Tick(input: false, hooksSee: false));
    }
}
