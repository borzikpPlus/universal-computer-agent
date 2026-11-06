using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P2.T7: a cached read stands only while nothing can have changed the window; any event invalidates.</summary>
public class SnapshotCacheTests
{
    long _now = 100_000;
    SnapshotCache<string> New() => new(() => _now);
    const long NoSignal = long.MinValue / 2;

    [Fact]
    public void FreshAndUnchangedIsAHitWithItsAge()
    {
        var c = New();
        c.Put(5, 10, version: 3, "tree");
        _now += 800;
        Assert.Equal(("tree", 800L), c.Get(5, 10, 3, NoSignal));
    }

    [Fact]
    public void AnyChangeOrTheTtlInvalidates()
    {
        var c = New();
        c.Put(5, 10, 3, "tree");
        Assert.Null(c.Get(5, 10, version: 4, NoSignal)); // a window-level event since
        c.Put(5, 10, 3, "tree");
        _now += 10;
        Assert.Null(c.Get(5, 10, 3, lastSignal: _now)); // an element event in it since
        c.Put(5, 10, 3, "tree");
        Assert.Null(c.Get(5, 11, 3, NoSignal)); // the handle belongs to another process now
        c.Put(5, 10, 3, "tree");
        _now += SnapshotCache<string>.TtlMs + 1;
        Assert.Null(c.Get(5, 10, 3, NoSignal)); // too old
        c.Put(5, 10, 3, "tree");
        c.Drop(5); // UCA acted on it
        Assert.Null(c.Get(5, 10, 3, NoSignal));
    }

    [Fact]
    public void AnInvalidEntryIsGoneForGood()
    {
        var c = New();
        c.Put(5, 10, 3, "tree");
        Assert.Null(c.Get(5, 10, 4, NoSignal));
        Assert.Null(c.Get(5, 10, 3, NoSignal)); // not back once the version matches again
    }
}
