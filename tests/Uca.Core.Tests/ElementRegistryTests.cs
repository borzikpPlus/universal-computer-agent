using Uca.Core;

namespace Uca.Core.Tests;

public class ElementRegistryTests
{
    static ElementNode Node(string name = "") => new() { Name = name, Role = "button" };

    [Fact]
    public void NewKeysGetIncreasingIdsFromOne()
    {
        var r = new ElementRegistry<string>();
        Assert.Equal(1, r.Register("1.2.3", "a", Node()).Node.Id);
        Assert.Equal(2, r.Register("1.2.4", "b", Node()).Node.Id);
        Assert.Equal(3, r.Register("1.2.5", "c", Node()).Node.Id);
        Assert.Equal(3, r.Count);
    }

    [Fact]
    public void SameRuntimeIdKeepsItsIdAcrossSnapshots()
    {
        var r = new ElementRegistry<string>();
        r.Register("k1", "a", Node());
        int id = r.Register("k2", "b", Node()).Node.Id;
        var node = Node();
        var again = r.Register("k2", "b-fresh", node);
        Assert.Equal(id, node.Id);
        Assert.Same(again, r.Get(id));
        Assert.Equal("b-fresh", r.Get(id)!.El);
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public void ReleasedHandlesKeepIdsAndComeBackWithTheNextSnapshot()
    {
        var r = new ElementRegistry<string>();
        int a = r.Register("k1", "a", Node("Send")).Node.Id;
        r.Register("k2", "b", Node());
        Assert.Equal(2, r.Release());
        Assert.Null(r.Get(a)!.El);                 // the caller looks it up again by RuntimeId
        Assert.Equal("Send", r.Get(a)!.Node.Name); // what it was stays known
        Assert.Equal(0, r.Release());
        var n = Node("Send");
        r.Commit([new("k1", "a-fresh", n)], trim: true);
        Assert.Equal(a, n.Id);                     // same RuntimeId, same ref
        Assert.Equal("a-fresh", r.Get(a)!.El);
    }

    [Fact]
    public void RegisterStampsTheNode()
    {
        var r = new ElementRegistry<string>();
        var n = Node();
        var e = r.Register("k", "a", n);
        Assert.Same(n, e.Node);
        Assert.Equal(1, n.Id);
        Assert.Equal("k", e.RuntimeKey);
        Assert.False(e.Rebound);
    }

    [Fact]
    public void UnknownIdIsNull()
    {
        var r = new ElementRegistry<string>();
        Assert.Null(r.Get(1));
        r.Register("k", "a", Node());
        Assert.Null(r.Get(2));
    }

    [Fact]
    public void RebindMovesTheLookAlikeToTheOldId()
    {
        var r = new ElementRegistry<string>();
        r.Register("old", "dead", Node("Save"));
        var hit = r.Register("new", "alive", Node("Save"));
        Assert.Equal(2, hit.Node.Id);

        var e = r.Rebind(1, 2);
        Assert.Same(hit, e);
        Assert.True(e.Rebound);
        Assert.Equal(1, e.Node.Id);
        Assert.Same(e, r.Get(1));
        Assert.Null(r.Get(2));
        // The next snapshot sees the new element under the agent's old ref, not under a fresh one.
        var n = Node("Save");
        r.Register("new", "alive2", n);
        Assert.Equal(1, n.Id);
        Assert.Null(r.Get(2));
    }

    [Fact]
    public void RebindOntoItselfWhenTheRuntimeIdCameBack()
    {
        var r = new ElementRegistry<string>();
        r.Register("k", "dead", Node());
        r.Register("k", "alive", Node()); // the provider re-created it with the same RuntimeId
        var e = r.Rebind(1, 1);
        Assert.Equal("alive", e.El);
        Assert.Equal(1, e.Node.Id);
        Assert.Same(e, r.Get(1));
        Assert.Equal(1, r.Count);
    }

    [Fact]
    public void RebindOfAnUnknownHitThrows()
    {
        var r = new ElementRegistry<string>();
        r.Register("k", "a", Node());
        Assert.Equal(ErrorCodes.StaleRef, Assert.Throws<UcaException>(() => r.Rebind(1, 7)).Code);
        Assert.NotNull(r.Get(1));
    }

    [Fact]
    public void TrimKeepsEverythingUpToTheCap()
    {
        var r = new ElementRegistry<string>();
        for (int i = 0; i < ElementRegistry<string>.MaxEntries; i++) r.Register("k" + i, "e", Node());
        r.Commit([], trim: true);
        Assert.Equal(ElementRegistry<string>.MaxEntries, r.Count);
        Assert.NotNull(r.Get(1));
    }

    [Fact]
    public void TrimAboveTheCapDropsEntriesButKeepsIds()
    {
        var r = new ElementRegistry<string>();
        for (int i = 0; i <= ElementRegistry<string>.MaxEntries; i++) r.Register("k" + i, "e", Node());
        r.Commit([], trim: true);
        Assert.Equal(0, r.Count);
        Assert.Null(r.Get(1));
        // Seen again: the same id. New: a fresh id, never one handed out before.
        var seen = Node();
        r.Register("k5", "e", seen);
        Assert.Equal(6, seen.Id);
        var fresh = Node();
        r.Register("brand-new", "e", fresh);
        Assert.Equal(ElementRegistry<string>.MaxEntries + 2, fresh.Id);
    }

    [Fact]
    public void ConcurrentRegistrationGivesOneIdPerKey()
    {
        var r = new ElementRegistry<string>();
        var ids = new int[8][];
        Parallel.For(0, 8, t =>
        {
            ids[t] = new int[2000];
            for (int i = 0; i < 2000; i++) ids[t][i] = r.Register("k" + i, "t" + t, Node()).Node.Id;
        });
        for (int t = 1; t < 8; t++) Assert.Equal(ids[0], ids[t]);
        Assert.Equal(2000, ids[0].Distinct().Count());
        Assert.Equal(2000, r.Count);
        Assert.Equal(2000, ids[0].Max());
    }
}
