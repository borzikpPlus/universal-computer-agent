using Uca.Core;

namespace Uca.Core.Tests;

public class HookWatchTests
{
    long _now = 10_000, _sys = 9_000, _hooks;
    readonly HookWatch _w = new();

    string? Tick(bool input, bool hooksSee, bool blind = false, bool cursorMoved = true)
    {
        _now += 1000;
        if (input) _sys = _now - 10;
        if (input && hooksSee) _hooks += 5;
        return _w.Sample(_now, _sys, _hooks, blind, input && cursorMoved);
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
    public void TouchpadScrollingIsNotSuspect()
    {
        // Two-finger scrolling: the system takes input, no hook sees it, and the cursor stays where it is.
        Tick(input: true, hooksSee: true);
        for (int i = 0; i < 15; i++) Assert.Null(Tick(input: true, hooksSee: false, cursorMoved: false));
        Assert.False(_w.Suspect);
        // A real gap shows once the cursor moves without a hook event.
        Assert.Null(Tick(input: true, hooksSee: false));
        Assert.Null(Tick(input: true, hooksSee: false));
        Assert.Equal("suspect", Tick(input: true, hooksSee: false));
    }

    [Fact]
    public void IdleIsNotSuspect()
    {
        for (int i = 0; i < 10; i++) Assert.Null(Tick(input: false, hooksSee: false));
    }
}
