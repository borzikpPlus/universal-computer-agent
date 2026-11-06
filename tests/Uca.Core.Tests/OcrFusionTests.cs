using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class CoverageTests
{
    static Fixture F(string name) => Corpus.All().Single(f => f.Name == name);

    static ElementNode N(string role, string name, Rect r, ElementFlags f = ElementFlags.None, params ElementNode[] kids)
    {
        var n = new ElementNode { Role = role, Name = name, Bounds = r, Flags = f };
        foreach (var k in kids) { k.Parent = n; n.Children.Add(k); }
        return n;
    }

    [Fact]
    public void CanvasSurfaceIsTheOnlySparseRegion()
    {
        var f = F("canvas-sparse");
        var plan = Coverage.Find(f.Root, f.Window.Bounds);
        Assert.Null(plan.Skip);
        Assert.Equal([new Rect(50, 120, 1600, 900)], plan.Regions);
        Assert.Empty(plan.Masks);
    }

    [Theory]
    [InlineData("qt-chat")]
    [InlineData("ide-3k")]
    [InlineData("terminal")]
    [InlineData("electron-partial")]
    [InlineData("firefox-covered")]
    public void AccessibleAppsNeedNoOcr(string name)
    {
        var f = F(name);
        Assert.Empty(Coverage.Find(f.Root, f.Window.Bounds).Regions);
    }

    [Fact]
    public void OwnerDrawnPanelsMergeIntoFewRegions()
    {
        var f = F("owner-drawn");
        var plan = Coverage.Find(f.Root, f.Window.Bounds);
        Assert.InRange(plan.Regions.Count, 1, Coverage.MaxRegions);
        foreach (var n in f.Root.Descendants().Where(n => n.Role == "custom" || n.Role == "button" && n.Name.Length == 0))
            Assert.Contains(plan.Regions, r => r.Contains(n.Bounds));
        Assert.DoesNotContain(plan.Regions, r => r.Contains(new Rect(820, 740, 90, 28))); // OK button has a name
    }

    [Fact]
    public void IconsAvatarsPicturesAndEmptyFieldsAreNotBlind()
    {
        var w = new Rect(0, 0, 1200, 800);
        var root = N("window", "Chat", w, kids:
        [
            N("listitem", "Alice", new(0, 40, 300, 60), ElementFlags.CanSelect, N("custom", "", new(8, 48, 44, 44)), N("text", "Alice", new(60, 48, 200, 20))),
            N("button", "", new(1100, 0, 40, 40), ElementFlags.CanInvoke),   // icon button
            N("button", "", new(1144, 4, 48, 32), ElementFlags.CanInvoke),   // wider icon button
            N("group", "", new(320, 420, 40, 40)),                            // avatar
            N("custom", "", new(380, 420, 40, 24)),                           // badge
            N("image", "", new(320, 100, 400, 300)),                          // picture in a message
            N("image", "Photo", new(740, 100, 400, 300)),
            N("edit", "", new(320, 740, 800, 40), ElementFlags.CanValue | ElementFlags.Focusable), // placeholder only
            N("edit", "Search", new(0, 0, 300, 36), ElementFlags.CanValue),
            N("check", "", new(320, 480, 60, 20), ElementFlags.CanToggle),
            N("slider", "", new(320, 520, 300, 24), ElementFlags.CanValue),
        ]);
        Assert.Empty(Coverage.Find(root, w).Regions);

        // An empty editor or a classic console: a document served by TextPattern, not pixels.
        foreach (var flags in new[] { ElementFlags.Focusable, ElementFlags.ReadOnly })
        {
            var editor = N("window", "Untitled", w, kids: N("doc", "Text editor", new(0, 30, 1200, 770), flags));
            Assert.Empty(Coverage.Find(editor, w).Regions);
        }
    }

    [Fact]
    public void BrowserCanvasExposedAsAnImageIsBlind()
    {
        // Chromium/Electron/Firefox map a <canvas> without fallback content to an image: Figma, Excalidraw, a game.
        var w = new Rect(0, 0, 1600, 1000);
        var canvas = new Rect(0, 80, 1600, 920);
        var root = N("window", "Board - Browser", w, kids:
            N("pane", "", w, ElementFlags.None,
                N("toolbar", "Address and search bar", new(0, 0, 1600, 40), ElementFlags.None, N("edit", "Address", new(100, 4, 1000, 32), ElementFlags.CanValue)),
                N("doc", "Board", new(0, 80, 1600, 920), ElementFlags.ReadOnly,
                    N("image", "", canvas),
                    N("image", "", new(20, 90, 300, 200)))));   // a picture on the page: not a surface
        Assert.Equal([canvas], Coverage.Find(root, w).Regions);
        // Window unknown: images are never blind.
        Assert.False(Coverage.IsBlindLeaf(root.Descendants().First(n => n.Role == "image")));
    }

    [Fact]
    public void ACanvasImagesNameDoesNotSwallowItsText()
    {
        // The canvas's accessible name does not describe what is drawn: lines that share its words are content.
        var w = new Rect(0, 0, 1600, 1000);
        var canvas = new Rect(0, 80, 1600, 920);
        var root = N("window", "Board", w, kids: N("image", "Whiteboard drawing canvas", canvas));
        var plan = Coverage.Find(root, w);
        var res = Fusion.Fuse(root, plan, [new OcrText("Drawing", new Rect(200, 300, 120, 24)), new OcrText("Canvas", new Rect(200, 400, 120, 24))]);
        Assert.Equal(2, res.Added.Count);
    }

    [Fact]
    public void ChromiumDocumentWithoutATreeYetIsBlind()
    {
        var w = new Rect(0, 0, 1200, 800);
        var doc = new Rect(0, 30, 1200, 770);
        var host = N("pane", "", w, ElementFlags.None, N("doc", "App", doc, ElementFlags.ReadOnly | ElementFlags.Focusable));
        host.ClassName = "Chrome_RenderWidgetHostHWND";
        Assert.Equal([doc], Coverage.Find(N("window", "App", w, kids: host), w).Regions);
    }

    [Fact]
    public void TreeWithNothingBelowTheRootIsBlindAsAWhole()
    {
        var w = new Rect(0, 0, 800, 600);
        var root = N("window", "Game", w, kids: N("titlebar", "", new(0, 0, 800, 30)));
        Assert.Equal([w], Coverage.Find(root, w).Regions);
    }

    [Fact]
    public void NoSurfaceNoBlockedWindowNoGuessedPassword()
    {
        var f = F("canvas-sparse");
        Assert.Empty(Coverage.Find(f.Root, f.Window.Bounds, selfBlocked: true).Regions);
        Assert.Empty(Coverage.Find(f.Root, f.Window.Bounds, minimized: true).Regions);
        var w = new Rect(0, 0, 800, 600);
        var root = N("window", "Login", w, kids: [N("pane", "", new(0, 0, 800, 600)), N("edit", "Password", default, ElementFlags.Password)]);
        var plan = Coverage.Find(root, w);
        Assert.Equal("password field without bounds", plan.Skip);
        Assert.Empty(plan.Regions);
    }

    [Fact]
    public void PasswordAndBlockedAreasAreCutOut()
    {
        var w = new Rect(0, 0, 1000, 800);
        var pwd = new Rect(300, 300, 200, 30);
        var blocked = new Rect(700, 500, 200, 200);
        var root = N("window", "Remote", w, kids: [N("pane", "", new(0, 40, 1000, 760)), N("edit", "", pwd, ElementFlags.Password)]);
        var plan = Coverage.Find(root, w, [blocked]);
        Assert.NotEmpty(plan.Regions);
        foreach (var r in plan.Regions)
        {
            Assert.True(r.Intersect(pwd).IsEmpty, $"{r} overlaps the password field");
            Assert.True(r.Intersect(blocked).IsEmpty, $"{r} overlaps the blocked window");
        }
        Assert.Contains(plan.Masks, m => m.Contains(pwd));
        Assert.Contains(blocked, plan.Masks);
    }

    [Fact]
    public void SubtractKeepsTheAreaOutsideTheMask()
    {
        var r = new Rect(0, 0, 100, 100);
        foreach (var m in new Rect[] { new(20, 30, 40, 10), new(-10, -10, 50, 50), new(90, 0, 50, 200), new(200, 200, 5, 5), new(0, 0, 100, 100) })
        {
            var parts = Coverage.Subtract(r, m).ToList();
            long area = parts.Sum(p => (long)p.W * p.H);
            var i = r.Intersect(m);
            Assert.Equal(100L * 100 - (long)i.W * i.H, area);
            Assert.All(parts, p => Assert.True(r.Contains(p) && p.Intersect(m).IsEmpty));
        }
    }

    [Fact]
    public void BlankZeroesOnlyMaskedPixels()
    {
        int w = 10, h = 6, bpp = 4, stride = w * bpp;
        var px = Enumerable.Repeat((byte)0xAB, stride * h).ToArray();
        Coverage.Blank(px, w, h, stride, bpp, (100, 200), [new Rect(102, 201, 3, 2), new Rect(0, 0, 5, 5)]);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            bool masked = x is >= 2 and < 5 && y is >= 1 and < 3;
            Assert.Equal(masked ? 0 : 0xAB, px[y * stride + x * bpp]);
        }
    }
}

public class FusionTests
{
    static Fixture Canvas() => Corpus.All().Single(f => f.Name == "canvas-sparse");

    /// <summary>Twenty synthetic strings laid out on the canvas surface (50,120 1600x900).</summary>
    static List<OcrText> CanvasLines() => Enumerable.Range(0, 20)
        .Select(i => new OcrText($"Layer {i} note", new Rect(100 + i % 2 * 700, 150 + i / 2 * 80, 300, 24), 0.9f)).ToList();

    [Fact]
    public void CanvasStringsBecomeOcrTextNodes()
    {
        var f = Canvas();
        var plan = Coverage.Find(f.Root, f.Window.Bounds);
        var res = Fusion.Fuse(f.Root, plan, CanvasLines());
        Assert.Equal(20, res.Added.Count);
        var surface = f.Root.Descendants().Single(n => n.ClassName == "CanvasSurface");
        Assert.All(res.Added, n =>
        {
            Assert.Equal(ElementSource.Ocr, n.Src);
            Assert.Equal("text", n.Role);
            Assert.Equal(0.9f, n.Conf);
            Assert.Same(surface, n.Parent);
        });
        Assert.Equal(CanvasLines().Select(l => l.Text).Order(), res.Added.Select(n => n.Name).Order());
        // Fused lines do not hide the surface from the next read.
        Assert.Equal(plan.Regions, Coverage.Find(f.Root, f.Window.Bounds).Regions);
    }

    [Fact]
    public void PasswordAndBlockedAreasNeverProduceLines()
    {
        var w = new Rect(0, 0, 1000, 800);
        var pwd = new Rect(300, 300, 200, 30);
        var blocked = new Rect(700, 500, 200, 200);
        var rnd = new Random(7);
        for (int round = 0; round < 50; round++)
        {
            var root = new ElementNode { Role = "window", Name = "Remote", Bounds = w };
            root.Children.Add(new ElementNode { Role = "pane", Bounds = new(0, 0, 1000, 800), Parent = root });
            root.Children.Add(new ElementNode { Role = "edit", Bounds = pwd, Flags = ElementFlags.Password, Parent = root });
            var plan = Coverage.Find(root, w, [blocked]);
            // A recognizer that reads everywhere, including straight through the masks.
            var lines = Enumerable.Range(0, 80).Select(i => new OcrText($"s{i}",
                new Rect(rnd.Next(-50, 1000), rnd.Next(-50, 800), rnd.Next(10, 300), rnd.Next(8, 40)), (float)rnd.NextDouble())).ToList();
            lines.Add(new OcrText("hunter2", pwd));
            lines.Add(new OcrText("secret", new Rect(750, 550, 100, 20)));
            var res = Fusion.Fuse(root, plan, lines);
            Assert.True(res.Masked >= 2);
            Assert.All(res.Added, n =>
            {
                Assert.True(n.Bounds.Intersect(pwd).IsEmpty, $"{n.Bounds} reads the password field");
                Assert.True(n.Bounds.Intersect(blocked).IsEmpty, $"{n.Bounds} reads the blocked window");
            });
            Assert.DoesNotContain(res.Added, n => n.Name is "hunter2" or "secret");
        }
    }

    [Fact]
    public void LinesOutsideSparseRegionsAreDropped()
    {
        var f = Canvas();
        var res = Fusion.Fuse(f.Root, Coverage.Find(f.Root, f.Window.Bounds), [new OcrText("Brush", new Rect(60, 84, 40, 32))]);
        Assert.Empty(res.Added);
        Assert.Equal(1, res.Outside);
    }

    [Fact]
    public void LinesRepeatingAccessibleTextOrEachOtherAreDropped()
    {
        var w = new Rect(0, 0, 1000, 800);
        var root = new ElementNode { Role = "window", Name = "Canvas board", Bounds = w };
        ElementNode Add(ElementNode n) { n.Parent = root; root.Children.Add(n); return n; }
        Add(new ElementNode { Role = "pane", Bounds = new(0, 0, 1000, 800) });
        Add(new ElementNode { Role = "text", Name = "Status ready", Bounds = new(10, 760, 200, 24) });
        Add(new ElementNode { Role = "text", Name = "Total: 42 items", Bounds = new(500, 700, 400, 40) });
        var plan = Coverage.Find(root, w);
        var res = Fusion.Fuse(root, plan,
        [
            new("Status ready", new Rect(12, 762, 190, 20)),   // same box as the label
            new("42 items", new Rect(600, 710, 80, 20)),       // inside a label that already says it
            new("Canvas", new Rect(100, 100, 80, 20)),         // the window title is context, not a duplicate
            new("Hello", new Rect(300, 300, 100, 20), 0.95f),
            new("He1lo", new Rect(305, 302, 100, 20), 0.5f),   // the same line read twice: higher confidence wins
        ]);
        Assert.Equal(["Canvas", "Hello"], res.Added.Select(n => n.Name));
        Assert.Equal(3, res.Duplicates);
    }

    [Fact]
    public void CapAndTokenGuardBoundTheOutput()
    {
        var w = new Rect(0, 0, 4000, 4000);
        var root = new ElementNode { Role = "window", Bounds = w };
        var plan = new Coverage.Plan([w], []);
        var many = Enumerable.Range(0, 100).Select(i => new OcrText($"w{i}", new Rect(i % 10 * 400, i / 10 * 400, 100, 20))).ToList();
        var res = Fusion.Fuse(root, plan, many);
        Assert.Equal(Fusion.Cap, res.Added.Count);
        Assert.Equal(40, res.OverBudget);

        root = new ElementNode { Role = "window", Bounds = w };
        var longOnes = Enumerable.Range(0, 30).Select(i => new OcrText(new string((char)('a' + i % 26), 400), new Rect(0, i * 100, 3000, 20))).ToList();
        res = Fusion.Fuse(root, plan, longOnes);
        Assert.All(res.Added, n => Assert.True(n.Name.Length <= Fusion.MaxChars));
        Assert.True(res.Added.Sum(n => Tokens.Estimate(n.Name)) <= Fusion.TokenBudget);
        Assert.True(res.OverBudget > 0);
    }

    [Fact]
    public void ProvenanceRoundTripsThroughFixtureJson()
    {
        var f = Canvas();
        Fusion.Fuse(f.Root, Coverage.Find(f.Root, f.Window.Bounds), CanvasLines());
        var json = NodeJson.Write(f.Root);
        Assert.Contains("\"src\":\"ocr\",\"conf\":0.9", json);
        var back = NodeJson.Read(json);
        Assert.Equal(20, back.Descendants().Count(n => n.Src == ElementSource.Ocr && n.Conf == 0.9f));
        Assert.Equal(json, NodeJson.Write(back));
        Assert.Throws<JsonException>(() => NodeJson.Read("""{"id":1,"role":"text","src":"pixels"}"""));
        Assert.Throws<JsonException>(() => NodeJson.Read("""{"id":1,"role":"text","conf":1.5}"""));
    }
}

public class RebindTests
{
    [Fact]
    public void SimilarityIgnoresCaseAndSpacing()
    {
        Assert.Equal(1, Rebind.Similarity("Send  message", " send message"));
        Assert.Equal(0.75, Rebind.Similarity("Save", "Sava"));
        Assert.True(Rebind.Similarity("Отправить сообщение", "Отправить сообщенне") >= Rebind.Same);
        Assert.Equal(0, Rebind.Similarity("", "x"));
        Assert.Equal(1, Rebind.Similarity("", " "));
    }

    [Fact]
    public void MatchKeepsIdsAcrossSmallMovesAndTellsTwinsApart()
    {
        Rebind.Known[] prev = [new(5, "OK", new(100, 100, 40, 20)), new(6, "OK", new(100, 300, 40, 20)), new(7, "Draft 3", new(100, 500, 120, 20))];
        OcrText[] cur = [new("OK", new(100, 310, 40, 20)), new("OK", new(100, 108, 40, 20)), new("Final", new(100, 500, 120, 20)), new("New", new(900, 900, 50, 20))];
        Assert.Equal([6, 5, 0, 0], Rebind.Match(prev, cur));
    }

    [Fact]
    public void RecheckRefusesChangedOrVanishedText()
    {
        var box = new Rect(200, 200, 120, 24);
        Assert.True(Rebind.Recheck("Accept invite", box, [new("Accept invlte", box)]).Ok);
        var changed = Rebind.Recheck("Accept invite", box, [new("Decline invite", box)]);
        Assert.False(changed.Ok);
        Assert.True(changed.Similarity < Rebind.Same);
        var gone = Rebind.Recheck("Accept invite", box, [new("Accept invite", new(900, 900, 120, 24))]);
        Assert.False(gone.Ok);
        Assert.Null(gone.Line);
    }
}

public class TileHashTests
{
    [Fact]
    public void Crc32IsTheStandardOne() => Assert.Equal(0xCBF43926u, TileHash.Crc32("123456789"u8));

    [Fact]
    public void BoxHashSeesOnlyItsOwnPixels()
    {
        int w = 100, h = 80, bpp = 4, stride = w * bpp + 16; // padded rows, as GDI buffers are
        var px = new byte[stride * h];
        var box = new Rect(10, 10, 20, 20);
        uint before = TileHash.Of(px, w, h, stride, bpp, box);
        px[5 * stride + 5 * bpp] = 1;          // outside the box
        px[10 * stride + w * bpp + 3] = 1;     // row padding
        Assert.Equal(before, TileHash.Of(px, w, h, stride, bpp, box));
        px[15 * stride + 15 * bpp + 2] = 1;    // inside
        Assert.NotEqual(before, TileHash.Of(px, w, h, stride, bpp, box));
    }

    [Fact]
    public void ChangedBandsCoverOnlyChangedTileRows()
    {
        int w = 300, h = 300, bpp = 4, stride = w * bpp, t = 64;
        var px = new byte[stride * h];
        var a = TileHash.Grid(px, w, h, stride, bpp, tile: t);
        Assert.Equal([new Rect(0, 0, w, h)], TileHash.ChangedBands(null, a, w, h, t));
        Assert.Empty(TileHash.ChangedBands(a, TileHash.Grid(px, w, h, stride, bpp, tile: t), w, h, t));

        px[(2 * t + 5) * stride + (t + 5) * bpp] = 9;  // tile (1,2)
        px[(3 * t + 5) * stride + (3 * t + 5) * bpp] = 9; // tile (3,3)
        px[(4 * t + 30) * stride + 290 * bpp] = 9;      // tile (4,4), the partial corner
        var b = TileHash.Grid(px, w, h, stride, bpp, tile: t);
        Assert.Equal([new Rect(t, 2 * t, w - t, h - 2 * t)], TileHash.ChangedBands(a, b, w, h, t));

        px[5 * stride + 5 * bpp] = 9;                    // tile (0,0): a separate band
        var c = TileHash.Grid(px, w, h, stride, bpp, tile: t);
        Assert.Equal([new Rect(0, 0, t, t)], TileHash.ChangedBands(b, c, w, h, t));
    }
}
