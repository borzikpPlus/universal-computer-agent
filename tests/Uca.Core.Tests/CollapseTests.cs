using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P3.T8: template collapse (shared per-item controls print once) and the skeleton over budget.</summary>
public partial class CollapseTests
{
    const string Legend = "per item [refs]: ";

    static Fixture Get(string name) => Corpus.All().Single(f => f.Name == name);

    static string Tree(ElementNode root, TreeOptions o) => Format.Tree(root, o).Text;

    /// <summary>Every element on its own line: what the action-diff cache sees.</summary>
    static TreeOptions Plain(Rect? viewport = null) => new(MaxItems: 100_000, Viewport: viewport, Collapse: false);

    /// <summary>Template collapse only (no line or token cap, so no skeleton).</summary>
    static TreeOptions TemplateOnly(Rect? viewport = null) => new(MaxItems: 100_000, Viewport: viewport, TokenBudget: 0);

    [GeneratedRegex(@"^(\s*)e(\d+) (.*)$")]
    private static partial Regex ElementRx();

    [GeneratedRegex(@" \[((?:e\d+|-)(?: (?:e\d+|-))*)\]")]
    private static partial Regex RefsRx();

    /// <summary>Element line text without its "eN " ref, keyed by id.</summary>
    static Dictionary<int, string> Bodies(string text)
    {
        var map = new Dictionary<int, string>();
        foreach (var l in text.Split('\n'))
            if (ElementRx().Match(l) is { Success: true } m) map[int.Parse(m.Groups[2].Value)] = m.Groups[3].Value;
        return map;
    }

    // ---- Property: differing text is never dropped ----

    static readonly string[] Names = ["React", "Reply", "More", "Close", "Open", "Alice", "Bob", "Pin", ""];
    static readonly string[] Leaves = ["button", "button", "button", "link", "check", "text", "edit", "menuitem"];

    /// <summary>Random lists of records whose controls often repeat, sometimes differ by a name, state or value.</summary>
    static ElementNode RandomTree(Random rnd)
    {
        int id = 0;
        ElementNode Node(string role, string name, ElementNode? parent)
        {
            var n = new ElementNode { Id = ++id, Role = role, Name = name, Parent = parent };
            if (role is "button" or "link" or "menuitem") n.Flags |= ElementFlags.CanInvoke;
            if (role == "check") n.Flags |= ElementFlags.CanToggle | (rnd.Next(4) == 0 ? ElementFlags.On : ElementFlags.Off);
            if (role == "edit") { n.Flags |= ElementFlags.CanValue; n.Value = rnd.Next(3) == 0 ? $"v{rnd.Next(3)}" : null; }
            if (rnd.Next(25) == 0) n.Flags |= ElementFlags.Disabled;
            if (rnd.Next(60) == 0) n.Flags |= ElementFlags.Focused;
            parent?.Children.Add(n);
            return n;
        }
        void Records(ElementNode list, int depth)
        {
            int count = rnd.Next(0, 9);
            for (int r = 0; r < count; r++)
            {
                var rec = rnd.Next(3) switch
                {
                    0 => Node("item", $"Record {rnd.Next(5)}", list),
                    1 => Node("group", "", list),
                    _ => Node("tabitem", $"Tab {r}", list),
                };
                int kids = rnd.Next(0, 5);
                for (int k = 0; k < kids; k++)
                {
                    if (depth < 2 && rnd.Next(6) == 0) Records(Node("list", $"Inner {k}", rec), depth + 1);
                    else Node(Leaves[rnd.Next(Leaves.Length)], Names[rnd.Next(Names.Length)], rec);
                }
            }
        }
        var root = Node("window", "W", null);
        for (int i = rnd.Next(1, 4); i > 0; i--) Records(Node("list", $"List {i}", root), 0);
        return root;
    }

    [Fact]
    public void TemplateCollapseNeverDropsDifferingText()
    {
        int folds = 0;
        for (int seed = 1; seed <= 500; seed++)
        {
            var root = RandomTree(new Random(seed));
            var plain = Bodies(Tree(root, Plain()));
            var text = Tree(root, TemplateOnly());
            var shown = Bodies(text);
            var lines = text.Split('\n');
            var legends = lines.Where(l => l.TrimStart().StartsWith(Legend)).Select(l => l.TrimStart()[Legend.Length..].Split(", ")).ToList();
            foreach (var (id, body) in plain)
            {
                if (shown.TryGetValue(id, out var line))
                {
                    // Kept: the same text, at most with the refs of the record's shared controls appended.
                    Assert.True(line == body || line.StartsWith(body + " ["), $"seed {seed}: e{id} '{body}' became '{line}'");
                    continue;
                }
                // Folded: its ref is printed on its record's line, and a legend states its exact text at that position.
                var anchor = lines.FirstOrDefault(l => RefsRx().Match(l) is { Success: true } m && m.Groups[1].Value.Split(' ').Contains($"e{id}"));
                Assert.True(anchor is not null, $"seed {seed}: e{id} '{body}' vanished\n{text}");
                int k = Array.IndexOf(RefsRx().Match(anchor!).Groups[1].Value.Split(' '), $"e{id}");
                Assert.Contains(legends, l => k < l.Length && l[k] == body);
                folds++;
            }
            Assert.All(shown.Keys, id => Assert.True(plain.ContainsKey(id), $"seed {seed}: e{id} invented"));
        }
        Assert.True(folds > 200, $"the generator should exercise folding ({folds} folds)");
    }

    [Fact]
    public void SkeletonAccountsForEveryLine()
    {
        for (int seed = 1; seed <= 300; seed++)
        {
            var root = RandomTree(new Random(seed));
            var full = Format.Tree(root, TemplateOnly());
            var o = new TreeOptions(MaxItems: 1 + seed % 40, TokenBudget: seed % 3 == 0 ? 0 : 60 + seed % 200);
            var (text, emitted, total) = Format.Tree(root, o);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) { Assert.Equal(0, full.Total); continue; }
            if (lines[^1].StartsWith("… +"))
            {
                // Could not fold under MaxItems: plain paging over the unfolded view, offsets unchanged.
                Assert.Equal(full.Total, total);
                Assert.DoesNotContain(" folded (observe e", text);
                continue;
            }
            Assert.True(emitted <= o.MaxItems);
            Assert.Equal(full.Total, total); // the view's size, folded or not
            // Shown lines plus what each fold says it hides add up to the whole view: nothing disappears silently.
            int hidden = lines.Sum(l => Regex.Match(l, @" \+(\d+) folded \(observe e\d+\)$") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0);
            Assert.Equal(full.Total, emitted + hidden);
            // The focus is never folded away.
            foreach (var f in root.Descendants().Where(n => n.Has(ElementFlags.Focused) && full.Text.Contains($"e{n.Id} ")))
                Assert.Contains($"e{f.Id} ", text);
        }
    }

    // ---- Corpus ----

    [Fact]
    public void ChatMessagesShareOneReactLegend()
    {
        var f = Get("qt-chat");
        var text = f.Render();
        Assert.Single(Regex.Matches(text, "button \"React\""));
        Assert.Contains(Legend + "button \"React\"", text);
        var visible = Bodies(Tree(f.Root, Plain(f.Window.Bounds)));
        var react = f.Root.Descendants().Where(n => n.Name == "React" && visible.ContainsKey(n.Id)).ToList();
        Assert.True(react.Count >= 10);
        Assert.All(react, b => Assert.Contains($"[e{b.Id}]", text)); // every ref still printed
        Assert.True(Tokens.Estimate(text) < Tokens.Estimate(f.Render(Plain(f.Window.Bounds))));
    }

    [Fact]
    public void TabsKeepTheirLineWithTheCloseRef()
    {
        var text = Get("terminal").Render();
        Assert.Contains(Legend + "button \"Close tab\"", text);
        Assert.Contains("e3 tabitem \"Shell\" sel [e4]", text);
        Assert.Contains("e7 tabitem \"Linux\" [e8]", text);
        Assert.DoesNotContain("e4 button", text);
    }

    [Fact]
    public void DiscordShapedChatFitsItsBenchmark()
    {
        var f = Get("electron-chat");
        var text = f.Render();
        int before = Tokens.Estimate(f.Render(Plain(f.Window.Bounds)));
        int after = Tokens.Estimate(text);
        Assert.True(after <= 900, $"electron-chat {after} tokens (roadmap P3.T8: Discord <= 900)\n{text}");
        Assert.True(before > 1500, $"the fixture should carry the per-item weight it models ({before})");
        // Messages and the focused composer stay; side lists fold to headers that say how to open them.
        Assert.Contains("e2008 edit \"Message #general\" focus", text);
        Assert.Contains("item \"User 1, Message 199", text);
        Assert.Matches(@"e35 list ""Channels"" \+\d+ folded \(observe e35\)", text);
        Assert.DoesNotContain("… +", text);
    }

    [Fact]
    public void IdeFitsItsBenchmarkAndKeepsTheFocusedEditor()
    {
        var f = Get("ide-3k");
        var text = f.Render();
        Assert.True(Tokens.Estimate(text) <= 1300, $"ide-3k {Tokens.Estimate(text)} tokens (roadmap P3.T8: <= 1,300)");
        Assert.Contains("e765 edit \"Editor content\"", text);
        Assert.Contains("text \"// step 0: synthetic comment line\"", text);
        // Every region is still there (the status bar used to be cut off by the 150-line cap on taller trees).
        foreach (var region in new[] { "menubar \"Application menu\"", "tree \"Files Explorer\"", "list \"Problems\"", "status \"Status bar\"" })
            Assert.Contains(region, text);
    }

    [Fact]
    public void SkeletonKeepsEveryRegionWhereTheLineCapCutTheTail()
    {
        var f = Get("qt-chat");
        var o = new TreeOptions(MaxItems: 40, Viewport: f.Window.Bounds);
        var old = Tree(f.Root, o with { Collapse = false });
        var text = Tree(f.Root, o);
        Assert.DoesNotContain("e2996 button \"Send\"", old);   // the cap used to drop the composer row
        Assert.Contains("e2996 button \"Send\"", text);
        Assert.Contains("e2993 edit \"Write a message…\" focus", text);
        Assert.Matches(@"list ""(Chats|Messages)"" \+\d+ folded \(observe e\d+\)", text);
        Assert.DoesNotContain("… +", text);
    }

    // ---- Boundaries ----

    static ElementNode List(params ElementNode[][] records)
    {
        int id = 0;
        var root = new ElementNode { Id = ++id, Role = "window", Name = "W" };
        var list = new ElementNode { Id = ++id, Role = "list", Name = "L", Parent = root };
        root.Children.Add(list);
        foreach (var kids in records)
        {
            var rec = new ElementNode { Id = ++id, Role = "group", Parent = list };
            list.Children.Add(rec);
            foreach (var k in kids) { k.Id = ++id; k.Parent = rec; rec.Children.Add(k); }
        }
        return root;
    }

    static ElementNode T(string name) => new() { Role = "text", Name = name };
    static ElementNode B(string name, ElementFlags f = ElementFlags.None) => new() { Role = "button", Name = name, Flags = ElementFlags.CanInvoke | f };

    [Fact]
    public void TwoRecordsDoNotFold()
    {
        var text = Tree(List([T("a"), B("Pin")], [T("b"), B("Pin")]), TemplateOnly());
        Assert.DoesNotContain(Legend, text);
        Assert.Equal(2, Regex.Matches(text, "button \"Pin\"").Count);
    }

    [Fact]
    public void ADifferentStateKeepsItsOwnLine()
    {
        var root = List([T("a"), B("Pin")], [T("b"), B("Pin")], [T("c"), B("Pin", ElementFlags.Disabled)], [T("d"), B("Pin")]);
        var text = Tree(root, TemplateOnly());
        Assert.Contains(Legend + "button \"Pin\"\n", text);
        Assert.Contains("button \"Pin\" disabled", text);
    }

    [Fact]
    public void ARepeatedControlWithinOneRecordIsNotShared()
    {
        var root = List([T("a"), B("Pin"), B("Pin")], [T("b"), B("Pin")], [T("c"), B("Pin")], [T("d"), B("Pin")]);
        Assert.DoesNotContain(Legend, Tree(root, TemplateOnly()));
    }

    [Fact]
    public void ANameThatOnlyRecursIsNotASharedControl()
    {
        // One author's button in 3 of 8 messages: shown as is, not as a legend with mostly empty slots.
        var recs = Enumerable.Range(0, 8).Select(i => new[] { T($"m{i}"), B(i % 3 == 0 ? "Alice" : $"User {i}") }).ToArray();
        Assert.DoesNotContain(Legend, Tree(List(recs), TemplateOnly()));
    }

    [Fact]
    public void ARecordMissingASharedControlGetsAPlaceholder()
    {
        var root = List([T("a"), B("Pin"), B("More")], [T("b"), B("Pin"), B("More")], [T("c"), B("More")], [T("d"), B("Pin"), B("More")]);
        var text = Tree(root, TemplateOnly());
        Assert.Contains(Legend + "button \"Pin\", button \"More\"", text);
        Assert.Matches(@"text ""c"" \[- e\d+\]", text);
    }

    [Fact]
    public void ARecordOfOnlySharedControlsKeepsThem()
    {
        var root = List([T("a"), B("Pin")], [T("b"), B("Pin")], [B("Pin")], [T("d"), B("Pin")]);
        var text = Tree(root, TemplateOnly());
        Assert.Contains(Legend, text);
        var lone = root.Children[0].Children[2].Children[0];
        Assert.Contains($"e{lone.Id} button \"Pin\"", text);
    }

    [Fact]
    public void CacheAndFullViewsKeepEveryElementOnItsOwnLine()
    {
        var f = Get("qt-chat");
        var cache = Format.LinesById(Tree(f.Root, Plain(f.Window.Bounds)));
        Assert.DoesNotContain(Legend, Tree(f.Root, Plain(f.Window.Bounds)));
        Assert.Contains(f.Root.Descendants(), n => n.Name == "React" && cache.ContainsKey(n.Id));
        Assert.DoesNotContain(Legend, Tree(f.Root, new TreeOptions(Full: true, MaxItems: 100_000)));
    }

    [Fact]
    public void PagingAndAnExplicitBudgetOfZeroDoNotFoldContainers()
    {
        var f = Get("electron-chat");
        var paged = Tree(f.Root, new TreeOptions(Offset: 10, Viewport: f.Window.Bounds));
        Assert.DoesNotContain(" folded (observe", paged);
        var noBudget = Tree(f.Root, new TreeOptions(MaxItems: 2000, Viewport: f.Window.Bounds, TokenBudget: 0));
        Assert.DoesNotContain(" folded (observe", noBudget);
        Assert.Contains(Legend, noBudget); // template collapse still applies
    }
}
