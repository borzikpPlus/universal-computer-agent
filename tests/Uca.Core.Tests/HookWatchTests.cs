using Uca.Core;

namespace Uca.Core.Tests;

public class HookWatchTests
{
    long _now = 10_000, _sys = 9_000, _mouse, _kbd;
    readonly HookWatch _w = new();

    /// <summary>One 1 Hz sample. input: the system took input this second; the rest says what that input was and saw.</summary>
    string? Tick(bool input, bool mouseHookSees = true, bool kbdHookSees = true, bool cursorMoved = false, bool keyDown = false, bool blind = false)
    {
        _now += 1000;
        if (input) _sys = _now - 10;
        if (input && cursorMoved && mouseHookSees) _mouse += 5;
        if (input && keyDown && kbdHookSees) _kbd += 3;
        return _w.Sample(_sys, _mouse, _kbd, blind, input && cursorMoved, input && keyDown);
    }

    [Fact]
    public void NormalTrafficStaysHealthy()
    {
        for (int i = 0; i < 20; i++) Assert.Null(Tick(input: i % 3 != 0, cursorMoved: i % 2 == 0, keyDown: i % 2 == 1));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void AGoneMouseHookIsSuspectAfterThreeMovesItMissed()
    {
        Tick(input: true, cursorMoved: true);
        Assert.Null(Tick(input: true, mouseHookSees: false, cursorMoved: true)); // one sample: could be a race
        Assert.Null(Tick(input: true, mouseHookSees: false, cursorMoved: true));
        Assert.Equal("suspect", Tick(input: true, mouseHookSees: false, cursorMoved: true));
        Assert.Equal("mouse", _w.Which);
        Assert.Null(Tick(input: true, mouseHookSees: false, cursorMoved: true)); // reported once
        Assert.Equal("recovered", Tick(input: true, cursorMoved: true));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void AGoneKeyboardHookIsSeenWhileTheMouseHookStillWorks()
    {
        // Typing with the keyboard hook gone, the mouse moved now and then (its hook sees that): only the keyboard is suspect.
        Tick(input: true, keyDown: true);
        Assert.Null(Tick(input: true, kbdHookSees: false, keyDown: true));
        Assert.Null(Tick(input: true, cursorMoved: true));
        Assert.Null(Tick(input: true, kbdHookSees: false, keyDown: true));
        Assert.Equal("suspect", Tick(input: true, kbdHookSees: false, keyDown: true));
        Assert.Equal("keyboard", _w.Which);
        Assert.True(_w.KeyboardSuspect);
        Assert.False(_w.MouseSuspect);
    }

    [Fact]
    public void TouchpadScrollingIsNotSuspect()
    {
        // Two-finger scrolling: the system takes input, no hook sees it, the cursor stays put and no key is down.
        Tick(input: true, cursorMoved: true);
        for (int i = 0; i < 15; i++) Assert.Null(Tick(input: true, mouseHookSees: false, kbdHookSees: false));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void PausesKeepTheEvidenceButAnEventOfThatHookClearsIt()
    {
        Tick(input: true, cursorMoved: true);
        Tick(input: true, mouseHookSees: false, cursorMoved: true);
        Tick(input: false); // the user paused
        Tick(input: true, mouseHookSees: false); // scrolled: no evidence either way
        Tick(input: true, mouseHookSees: false, cursorMoved: true);
        Assert.Equal("suspect", Tick(input: true, mouseHookSees: false, cursorMoved: true)); // the third missed move
        Assert.Equal("recovered", Tick(input: true, cursorMoved: true));
        // After an event of the hook the count starts over.
        Assert.Null(Tick(input: true, mouseHookSees: false, cursorMoved: true));
        Assert.Null(Tick(input: true, mouseHookSees: false, cursorMoved: true));
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void InputTheHooksCannotSeeDoesNotCount()
    {
        Tick(input: true, cursorMoved: true);
        for (int i = 0; i < 10; i++)
            Assert.Null(Tick(input: true, mouseHookSees: false, kbdHookSees: false, cursorMoved: true, keyDown: true, blind: true)); // elevated, lock screen
        Assert.False(_w.Suspect);
    }

    [Fact]
    public void IdleIsNotSuspect()
    {
        for (int i = 0; i < 10; i++) Assert.Null(Tick(input: false));
    }

    [Fact]
    public void AnUnknownSystemTimeIsNoInput()
    {
        for (int i = 0; i < 6; i++) Assert.Null(_w.Sample(long.MinValue, 0, 0, blind: false, cursorMoved: true, keyDown: true));
        Assert.False(_w.Suspect);
    }
}
