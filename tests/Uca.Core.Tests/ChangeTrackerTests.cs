using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P2.T6: window changes between the snapshots Δ compares; versions, the ring, exactly-once transients.</summary>
public class ChangeTrackerTests
{
    [Fact]
    public void VersionsCountAWindowsChangesUntilItIsDestroyed()
    {
        var t = new ChangeTracker();
        Assert.Equal(0, t.Version(5));
        t.Record(ChangeKind.Shown, 5, 10, 1);
        t.Record(ChangeKind.Name, 5, 10, 2);
        t.Record(ChangeKind.Shown, 6, 10, 3);
        Assert.Equal(2, t.Version(5));
        Assert.Equal(1, t.Version(6));
        t.Record(ChangeKind.Destroyed, 5, 0, 4);
        Assert.Equal(0, t.Version(5)); // a reused handle starts over
        Assert.Equal(3, t.Seq); // the title change bumped the version only
    }

    [Fact]
    public void SinceReturnsWhatCameAfterTheCursorAndSurvivesTheRing()
    {
        var t = new ChangeTracker();
        for (int i = 0; i < 10; i++) t.Record(ChangeKind.Shown, i, 1, i);
        Assert.Equal([8L, 9L], t.Since(8).Select(c => c.Hwnd)); // seq starts at 1: window i is change i+1
        Assert.Empty(t.Since(t.Seq));
        for (int i = 0; i < ChangeTracker.Capacity; i++) t.Record(ChangeKind.Hidden, 100, 1, i);
        var all = t.Since(0); // the oldest were overwritten: only the last Capacity are left
        Assert.Equal(ChangeTracker.Capacity, all.Count);
        Assert.All(all, c => Assert.Equal(100, c.Hwnd));
    }

    [Fact]
    public void AQuietCallCountsWhatChangedOnTheScreen()
    {
        var t = new ChangeTracker();
        t.Record(ChangeKind.Foreground, 1, 1, 1000);
        t.Record(ChangeKind.ShownTopmost, 2, 1, 1001);
        t.Record(ChangeKind.Shown, 3, 1, 1002);
        t.Record(ChangeKind.Foreground, 4, 1, 1003);
        t.Record(ChangeKind.Foreground, 5, 2, 1004); // another app (not worked on by the call)
        var during = t.Since(0);
        HashSet<int> touched = [1];
        var quiet = CallProbe.Of(during, startTick: 10_000, lastPhysicalInput: 1000, (5, 5), (9, 9), touched);
        Assert.Equal(new CallProbe.Summary(true, 2, 1, true), quiet);
        // The user touched something within 3 s before (or during) the call: nothing is attributed.
        Assert.Equal(new CallProbe.Summary(false, 0, 0, false), CallProbe.Of(during, 10_000, 8000, (5, 5), (9, 9), touched));
        Assert.Equal(0, CallProbe.Of(during, 10_000, 0, (5, 5), (5, 5), new HashSet<int>()).Foreground); // worked on no window
    }

    [Fact]
    public void TitleChangesBumpVersionsButStayOutOfTheRing()
    {
        var t = new ChangeTracker();
        for (int i = 0; i < 10; i++) t.Record(ChangeKind.Name, 7, 1, i);
        Assert.Equal(10, t.Version(7));
        Assert.Equal(0, t.Seq);
        t.Record(ChangeKind.Shown, 7, 1, 11);
        Assert.False(t.Lost(0));
        for (int i = 0; i < ChangeTracker.Capacity; i++) t.Record(ChangeKind.Hidden, 8, 1, i);
        Assert.True(t.Lost(0)); // a cursor this old missed some
    }

    [Fact]
    public void ADialogInNeitherSnapshotIsTransientOnce()
    {
        var t = new ChangeTracker();
        t.Record(ChangeKind.DialogStart, 50, 7, 1); // opened and closed between the calls
        t.Record(ChangeKind.DialogEnd, 50, 7, 2);
        t.Record(ChangeKind.DialogStart, 50, 7, 3); // again: still one part
        t.Record(ChangeKind.DialogStart, 60, 8, 4); // still open: the snapshot shows it
        t.Record(ChangeKind.DialogStart, 65, 8, 5); // still open, but the list skipped it: not "closed" without a close
        t.Record(ChangeKind.Shown, 70, 9, 6); // a plain window: not a dialog
        var since = t.Since(0);
        var transient = ChangeTracker.Transient(since, inPrev: _ => false, inNow: h => h == 60);
        Assert.Equal([(50L, 7)], transient);
        // The next call's cursor is past them: nothing twice.
        Assert.Empty(ChangeTracker.Transient(t.Since(t.Seq), _ => false, _ => false));
    }
}
