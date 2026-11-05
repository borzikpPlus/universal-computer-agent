using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// P2.T1: a snapshot reads the app with no lock held, then registers the whole read in one critical section of that
/// window's registry. These pin the registry side (atomic commits, serialized writers) and the walk side (no lock
/// while a provider round trip hangs).
/// </summary>
public class RegistryConcurrencyTests
{
    static ElementNode Node(string name = "") => new() { Name = name, Role = "button" };

    static List<ElementRegistry<string>.Seen> Read(string prefix, int count) =>
        [.. Enumerable.Range(0, count).Select(i => new ElementRegistry<string>.Seen(prefix + i, "el" + i, Node("n" + i)))];

    [Fact]
    public void CommitStampsEveryNodeAndReturnsEntriesInReadOrder()
    {
        var r = new ElementRegistry<string>();
        r.Register("k1", "a", Node());
        var read = Read("k", 4); // k0..k3: k1 is already known
        var entries = r.Commit(read, trim: true);
        Assert.Equal(4, entries.Count);
        for (int i = 0; i < 4; i++)
        {
            Assert.Same(read[i].Node, entries[i].Node);
            Assert.Equal(read[i].RuntimeKey, entries[i].RuntimeKey);
            Assert.Same(entries[i], r.Get(read[i].Node.Id));
        }
        Assert.Equal(new[] { 2, 1, 3, 4 }, read.Select(s => s.Node.Id));
    }

    [Fact]
    public void CommitWithoutTrimKeepsAnOversizedRegistry()
    {
        var r = new ElementRegistry<string>();
        r.Commit(Read("k", ElementRegistry<string>.MaxEntries + 1), trim: false);
        r.Commit(Read("f", 3), trim: false); // a search or a point lookup: not a new snapshot
        Assert.Equal(ElementRegistry<string>.MaxEntries + 4, r.Count);
        Assert.NotNull(r.Get(1));
    }

    [Fact]
    public void TrimmingCommitDropsTheOldEntriesNotItsOwnRead()
    {
        var r = new ElementRegistry<string>();
        r.Commit(Read("k", ElementRegistry<string>.MaxEntries + 1), trim: false);
        var read = Read("k", 5); // seen again: the old ids come back
        r.Commit(read, trim: true);
        Assert.Equal(5, r.Count);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, read.Select(s => s.Node.Id));
        Assert.All(read, s => Assert.NotNull(r.Get(s.Node.Id)));
    }

    [Fact]
    public void ConcurrentCommitsGiveOneIdPerKeyAndStampEveryNode()
    {
        var r = new ElementRegistry<string>();
        var reads = new List<ElementRegistry<string>.Seen>[8][];
        Parallel.For(0, 8, t =>
        {
            reads[t] = new List<ElementRegistry<string>.Seen>[40];
            for (int b = 0; b < 40; b++)
            {
                // Overlapping reads of one window: every thread sees the same 300 elements, in its own slices.
                var read = Enumerable.Range(0, 50).Select(i => (b * 7 + i * 3 + t) % 300)
                    .Select(k => new ElementRegistry<string>.Seen("k" + k, "t" + t, Node("k" + k))).ToList();
                r.Commit(read, trim: true);
                reads[t][b] = read;
            }
        });
        var idOf = new Dictionary<string, int>();
        foreach (var s in reads.SelectMany(x => x).SelectMany(x => x))
        {
            Assert.NotEqual(0, s.Node.Id);
            if (idOf.TryGetValue(s.RuntimeKey, out var id)) Assert.Equal(id, s.Node.Id);
            else idOf[s.RuntimeKey] = s.Node.Id;
        }
        Assert.Equal(300, idOf.Count);
        Assert.Equal(300, idOf.Values.Distinct().Count());
        Assert.Equal(300, r.Count);
    }

    [Fact]
    public void TrimAndRegisterAreOneCriticalSection()
    {
        // Split into a trim then a register, two threads could both pass the size check and both add their read.
        // Atomic, the registry never holds more than the cap plus one read.
        const int ReadSize = 500;
        var r = new ElementRegistry<string>();
        r.Commit(Read("seed", ElementRegistry<string>.MaxEntries - 1), trim: false);
        int max = 0;
        using var done = new CancellationTokenSource();
        var sampler = new Thread(() =>
        {
            while (!done.IsCancellationRequested) max = Math.Max(max, r.Count);
        });
        sampler.Start();
        Parallel.For(0, 8, t =>
        {
            for (int b = 0; b < 30; b++) r.Commit(Read($"t{t}b{b}k", ReadSize), trim: true);
        });
        done.Cancel();
        sampler.Join();
        Assert.True(max <= ElementRegistry<string>.MaxEntries + ReadSize, $"registry reached {max}");
        Assert.True(r.Count <= ElementRegistry<string>.MaxEntries + ReadSize);
    }

    [Fact]
    public void RefreshesOfOneRefAreSerialized()
    {
        var r = new ElementRegistry<string>();
        var e = r.Register("k", "el", Node("0"));
        Parallel.For(0, 8, t =>
        {
            for (int i = 0; i < 2000; i++)
            {
                // A read-modify-write on the node: lost updates if two refreshes ran at once.
                r.Refresh(e, "t" + t, n => n.Name = (int.Parse(n.Name) + 1).ToString());
                if (i % 100 == 0) r.Commit(Read("x", 20), trim: true);
            }
        });
        Assert.Equal("16000", e.Node.Name);
        Assert.Same(e, r.Get(e.Node.Id));
    }

    [Fact]
    public async Task AHungRoundTripInAWalkBlocksNoRegistry()
    {
        // Window A's walk hangs in a provider round trip (a busy Qt app). Meanwhile window B's observe, and
        // even a search in window A itself, must register their reads without waiting for it.
        var tree = Corpus.All().Single(f => f.Name == "qt-chat").Root;
        var regA = new ElementRegistry<ElementNode>();
        var regB = new ElementRegistry<ElementNode>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var readA = new List<ElementRegistry<ElementNode>.Seen>();
        var walk = Task.Run(() =>
        {
            var root = BoundedWalk.Run(tree, 6000, null, (el, _) =>
            {
                if (el.Name == "Messages")
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }
                return el.Children;
            }, (el, parent) =>
            {
                var n = new ElementNode { Role = el.Role, Name = el.Name, Bounds = el.Bounds, Parent = parent };
                readA.Add(new(el.Id.ToString(), el, n));
                return n;
            });
            regA.Commit(readA, trim: true);
            return root;
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the walk never reached the hung container");
            var others = Task.Run(() =>
            {
                var b = regB.Commit([new("b1", tree, Node("Save"))], trim: true);
                var a = regA.Commit([new("a1", tree, Node("Find"))], trim: false);
                return (Id: b[0].Node.Id, Name: regA.Get(a[0].Node.Id)?.Node.Name);
            });
            Assert.True(await Task.WhenAny(others, Task.Delay(5000)) == others, "a registry waited for another walk's round trip");
            var (id, name) = await others;
            Assert.Equal(1, id);
            Assert.Equal("Find", name);
            Assert.False(walk.IsCompleted);
        }
        finally { release.Set(); }
        Assert.True(await Task.WhenAny(walk, Task.Delay(10_000)) == walk, "the walk did not finish once released");
        var root = await walk;
        Assert.Equal(readA.Count + 1, regA.Count);
        Assert.Equal(1 + root.Descendants().Count(), readA.Count);
    }
}

public class BoundedWalkTests
{
    static readonly ElementNode QtChat = Corpus.All().Single(f => f.Name == "qt-chat").Root;
    static readonly Rect Screen = Corpus.All().Single(f => f.Name == "qt-chat").Window.Bounds;

    static ElementNode Copy(ElementNode el, ElementNode? parent) =>
        new() { Id = el.Id, Role = el.Role, Name = el.Name, Bounds = el.Bounds, Flags = el.Flags, Parent = parent };

    static ElementNode Walk(int max, Rect? viewport, Func<ElementNode, bool, IReadOnlyList<ElementNode>?>? kids = null) =>
        BoundedWalk.Run(QtChat, max, viewport, kids ?? ((el, _) => el.Children), Copy);

    static IEnumerable<ElementNode> All(ElementNode root) => new[] { root }.Concat(root.Descendants());

    /// <summary>Breadth-first order of the source tree, descending only where the walk may.</summary>
    static List<int> Bfs(Rect? viewport)
    {
        var order = new List<int> { QtChat.Id };
        var q = new Queue<ElementNode>([QtChat]);
        while (q.Count > 0)
            foreach (var k in q.Dequeue().Children)
            {
                order.Add(k.Id);
                if (BoundedWalk.Descends(k, viewport)) q.Enqueue(k);
            }
        return order;
    }

    [Fact]
    public void UnboundedWalkSkipsOnlyTheChildrenOfLeafRoles()
    {
        var got = Walk(100_000, null);
        Assert.Equal(Bfs(null).Order(), All(got).Select(n => n.Id).Order());
        Assert.All(All(got).Where(n => n.Role is "text" or "image"), n => Assert.Empty(n.Children));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(40)]
    [InlineData(300)]
    public void BudgetTakesTheFirstNodesInBreadthFirstOrder(int max)
    {
        var got = Walk(max, Screen);
        var ids = new List<int>();
        var q = new Queue<ElementNode>([got]);
        while (q.Count > 0)
        {
            var n = q.Dequeue();
            ids.Add(n.Id);
            foreach (var c in n.Children) q.Enqueue(c);
        }
        Assert.Equal(Bfs(Screen).Take(max), ids);
    }

    [Fact]
    public void ViewportPrunesWhatIsOffScreen()
    {
        var viewport = new Rect(100, 100, 1500, 600); // the lower half of the window is "off screen"
        var got = Walk(100_000, viewport);
        Assert.All(All(got).Where(n => n.Children.Count > 0),
            n => Assert.True(n.Bounds.IsEmpty || !n.Bounds.Intersect(viewport).IsEmpty, n.Name));
        Assert.True(All(got).Count() < All(Walk(100_000, null)).Count());
    }

    [Fact]
    public void ZeroSizeWrappersAreStillDescended()
    {
        var wrapper = new ElementNode { Role = "group", Bounds = default };
        Assert.True(BoundedWalk.Descends(wrapper, new Rect(0, 0, 100, 100)));
        Assert.False(BoundedWalk.Descends(new ElementNode { Role = "group", Bounds = new(500, 500, 10, 10) }, new Rect(0, 0, 100, 100)));
        Assert.False(BoundedWalk.Descends(new ElementNode { Role = "scrollbar" }, null));
    }

    [Fact]
    public void OnlyTheFirstFetchIsTheRootsAndAFailedFetchSkipsOneContainer()
    {
        var calls = new List<(string Name, bool IsRoot)>();
        var got = Walk(100_000, null, (el, isRoot) =>
        {
            calls.Add((el.Name, isRoot));
            return el.Name == "Chats" ? null : el.Children;
        });
        Assert.Equal(("Chat", true), calls[0]);
        Assert.All(calls.Skip(1), c => Assert.False(c.IsRoot));
        var chats = All(got).Single(n => n.Name == "Chats");
        Assert.Empty(chats.Children);
        Assert.NotEmpty(All(got).Single(n => n.Name == "Messages").Children); // the walk went on past it
    }

    [Fact]
    public void ParentLinksPointIntoTheNewTree()
    {
        var got = Walk(100_000, Screen);
        Assert.Null(got.Parent);
        Assert.All(got.Descendants(), n => Assert.Contains(n, n.Parent!.Children));
    }
}
