using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// The gate measures with <see cref="Uca.Core.Tokens"/> (P0.T5's per-script calibration). Its ratios are part of
/// <see cref="Calibration"/>, so changing them makes the gate ask for re-recorded baselines instead of comparing
/// apples to pears.
/// </summary>
static class TokenCalibration
{
    public static readonly string Calibration = FormattableString.Invariant(
        $"chars/token latin={Tokens.Latin} cyrillic={Tokens.Cyrillic} symbol={Tokens.Symbol} other={Tokens.Other}");
}

/// <summary>
/// Token regression gate: every fixture's default observe may cost at most 20% more than its recorded baseline.
/// A deliberate change re-records: set UCA_REBASELINE=1, run the tests, commit baselines.json with the reason.
/// </summary>
public class TokenGateTests
{
    public const double Allowed = 1.20;

    static bool Exceeds(int baseline, int actual) => actual > baseline * Allowed;

    sealed record Baselines(string Calibration, SortedDictionary<string, int> Fixtures);

    static string BaselinePath([CallerFilePath] string src = "") => Path.Combine(Path.GetDirectoryName(src)!, "Fixtures", "baselines.json");

    [Fact]
    public void NoFixtureGrowsBeyondItsBaseline()
    {
        var current = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in Corpus.All()) current[f.Name] = Tokens.Estimate(f.Render());
        var path = BaselinePath();
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

        if (Environment.GetEnvironmentVariable("UCA_REBASELINE") == "1")
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new Baselines(TokenCalibration.Calibration, current), json) + "\n");
            return;
        }

        Assert.True(File.Exists(path), $"no baselines at {path}: record them with UCA_REBASELINE=1");
        var b = JsonSerializer.Deserialize<Baselines>(File.ReadAllText(path), json)!;
        Assert.True(b.Calibration == TokenCalibration.Calibration, $"baselines were recorded with '{b.Calibration}', the estimate is now '{TokenCalibration.Calibration}': re-record with UCA_REBASELINE=1");
        var failures = new List<string>();
        foreach (var (name, tokens) in current)
        {
            if (!b.Fixtures.TryGetValue(name, out var was)) failures.Add($"{name}: no baseline (now {tokens})");
            else if (Exceeds(was, tokens)) failures.Add($"{name}: {was} -> {tokens} tokens (+{(tokens - was) * 100.0 / was:0}%)");
        }
        failures.AddRange(b.Fixtures.Keys.Where(k => !current.ContainsKey(k)).Select(k => $"{k}: baseline without a fixture"));
        Assert.True(failures.Count == 0, "token gate (+20% max per fixture; re-record deliberate changes with UCA_REBASELINE=1):\n" + string.Join('\n', failures));
    }

    [Fact]
    public void TripsAboveTwentyPercentOnly()
    {
        Assert.False(Exceeds(100, 120));
        Assert.True(Exceeds(100, 121));
        Assert.False(Exceeds(100, 50));
    }

    [Fact]
    public void CatchesARealisticRegression()
    {
        // Rects on every line by default: the kind of "small" change that silently doubles every observe.
        var f = Corpus.All().Single(x => x.Name == "ide-3k");
        // Token budget off: the skeleton would fold both views under the same cap and hide the per-line cost.
        int plain = Tokens.Estimate(f.Render(new TreeOptions(Viewport: f.Window.Bounds, TokenBudget: 0)));
        int withBounds = Tokens.Estimate(f.Render(new TreeOptions(Bounds: true, Viewport: f.Window.Bounds, TokenBudget: 0)));
        Assert.True(Exceeds(plain, withBounds), $"{plain} -> {withBounds}");
    }

    [Fact]
    public void EstimateWeighsScripts()
    {
        Assert.Equal(2, Tokens.Estimate("abcdefg"));       // 7 / 4.5, rounded up
        Assert.Equal(3, Tokens.Estimate("абвгдеж"));       // 7 / 2.5, rounded up
        Assert.Equal(5, Tokens.Estimate("⟦…⟧"));           // 3 / 0.6
    }
}

public class CorpusTests
{
    [Fact]
    public void HasEveryFrameworkShape()
    {
        string[] expected = ["qt-chat", "electron-partial", "firefox-covered", "minimized-win32", "minimized-qt", "minimized-qt-maximized",
            "minimized-chromium", "uwp-minimized", "qt-hidden", "ide-3k", "canvas-sparse", "terminal", "owner-drawn", "electron-chat"];
        var all = Corpus.All();
        Assert.Equal(expected, all.Select(f => f.Name));
        foreach (var big in all.Where(f => f.Name is "qt-chat" or "ide-3k"))
            Assert.InRange(big.NodeCount, 2800, 3300);
        Assert.Empty(all.Single(f => f.Name == "qt-hidden").Root.Children);
        Assert.All(all.Where(f => f.Name.Contains("minimized")), f => Assert.True(f.Window.Has(WindowFlags.Minimized) && f.Window.Bounds.X == -32000));
    }

    static Fixture Get(string name) => Corpus.All().Single(f => f.Name == name);

    [Fact]
    public void KeepsTheShapesC1ToC3DependOn()
    {
        // C1: a covered Firefox flags everything offscreen and is big enough for Agent.Observe's covered-window path.
        var ff = Get("firefox-covered");
        Assert.True(ff.NodeCount > 100, $"{ff.NodeCount} nodes");
        Assert.All(ff.Root.Descendants(), n => Assert.True(n.Has(ElementFlags.Offscreen), $"e{n.Id} {n.Role} not offscreen"));
        Assert.True(Format.Tree(ff.Root, new TreeOptions(Viewport: ff.Window.Bounds)).Emitted < 3);
        var docs = ff.Root.Descendants().Where(n => n.Role == "doc").ToList();
        Assert.Equal(2, docs.Count);
        Assert.Equal(docs[0].Bounds, docs[1].Bounds);
        Assert.Contains(ff.Root.Descendants(), n => n.Role == "menu" && n.Bounds.IsEmpty && n.Children.Count > 0);
        // Qt never sets offscreen.
        Assert.DoesNotContain(Get("qt-chat").Root.Descendants(), n => n.Has(ElementFlags.Offscreen));
        // C2: minimized Qt keeps restored coordinates, minimized Chromium collapses to the origin.
        Assert.All(Get("minimized-qt").Root.Descendants(), n => Assert.True(n.Bounds.X >= 100, $"e{n.Id} at {n.Bounds}"));
        Assert.All(Get("minimized-chromium").Root.Descendants(), n => Assert.True(n.Bounds.X == 0 && n.Bounds.Y == 0, $"e{n.Id} at {n.Bounds}"));
        // C2/C3: the suspended UWP CoreWindow exposes nothing.
        Assert.Empty(Get("uwp-minimized").Root.Descendants().Single(n => n.ClassName == "Windows.UI.Core.CoreWindow").Children);
    }

    [Fact]
    public void RendersAreDeterministic()
    {
        var a = Corpus.All();
        var b = Corpus.All();
        for (int i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Render(), b[i].Render());
            Assert.Equal(NodeJson.Write(a[i].Root), NodeJson.Write(b[i].Root));
        }
    }

    static IEnumerable<string> Strings(Fixture f) =>
        new[] { f.Window.Title, f.Window.App, f.Window.ClassName }.Concat(
            f.Root.Descendants().Prepend(f.Root).SelectMany(n => new[] { n.Name, n.Value, n.AutomationId, n.ClassName }))
        .OfType<string>().Where(s => s.Length > 0);

    [Fact]
    public void ContainsNoRealUserContent()
    {
        // Cheap tripwires for pasted captures: mail addresses, real hosts, phone-like numbers, profile paths.
        var real = new Regex(@"[\w.-]+@[\w-]+\.\w|https?://(?!example\.com/)|\d{7,}|[A-Za-z]:\\Users\\", RegexOptions.IgnoreCase);
        foreach (var f in Corpus.All())
            foreach (var s in Strings(f))
                Assert.False(real.IsMatch(s), $"{f.Name}: '{s}' looks like real content");
    }
}

public class NodeJsonTests
{
    [Fact]
    public void RoundTripsEveryFixture()
    {
        foreach (var f in Corpus.All())
        {
            var json = NodeJson.Write(f.Root);
            var back = NodeJson.Read(json);
            Assert.Equal(json, NodeJson.Write(back));
            Assert.Equal(f.Render(), (f with { Root = back }).Render());
            Assert.All(back.Descendants(), n => Assert.Contains(n, n.Parent!.Children));
        }
    }

    [Fact]
    public void OmitsDefaultsAndKeepsTextReadable()
    {
        var n = new ElementNode { Id = 3, Role = "button", Name = "Отправить …", Flags = ElementFlags.CanInvoke | ElementFlags.Focused, Bounds = new(1, 2, 3, 4) };
        Assert.Equal("""{"id":3,"role":"button","name":"Отправить …","rect":[1,2,3,4],"flags":"Focused, CanInvoke"}""", NodeJson.Write(n));
        Assert.Equal("""{"id":0,"role":"pane"}""", NodeJson.Write(new ElementNode { Role = "pane" }));
        var empty = NodeJson.Read("""{"id":1,"role":"edit","value":""}""");
        Assert.Equal("", empty.Value);
    }

    [Theory]
    [InlineData("""{"id":1,"role":"button","nmae":"typo"}""")]
    [InlineData("""{"id":1,"role":"button","flags":"Clickable"}""")]
    [InlineData("""{"id":1,"role":"button","rect":[1,2,3]}""")]
    [InlineData("""{"id":1,"role":"button","flags":"99999"}""")]
    [InlineData("""{"id":1,"role":"button","flags":"Focused, 4096"}""")]
    [InlineData("""{"id":"x","role":"button"}""")]
    [InlineData("""{"id":1,"role":7}""")]
    [InlineData("""{"id":1}""")]
    [InlineData("""{"role":"button"}""")]
    public void RejectsMalformedFixtures(string json) => Assert.Throws<JsonException>(() => NodeJson.Read(json));

    [Fact]
    public void HandlesDeepTrees()
    {
        var root = new ElementNode { Role = "window" };
        var cur = root;
        for (int i = 0; i < 300; i++)
        {
            var c = new ElementNode { Id = i + 1, Role = "group", Parent = cur };
            cur.Children.Add(c);
            cur = c;
        }
        Assert.Equal(300, NodeJson.Read(NodeJson.Write(root)).Descendants().Count());
    }
}
