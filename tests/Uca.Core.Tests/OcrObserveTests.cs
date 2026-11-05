using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P3.T5: OCR inside observe (incremental reads, ids, masks, re-check) and the "OCR only raises risk" rule.</summary>
public class OcrViewTests
{
    static Fixture Canvas() => Corpus.All().Single(f => f.Name == "canvas-sparse");

    /// <summary>A fake screen: lines in frame pixels, read by a recognizer that returns those inside the crop.</summary>
    sealed class Screen(Rect window)
    {
        public readonly Rect Window = window;
        public readonly int Stride = window.W * 4;
        public readonly byte[] Px = Enumerable.Repeat((byte)0x80, window.W * 4 * window.H).ToArray();
        public readonly List<OcrText> Lines = [];
        public readonly List<Rect> Crops = [];
        public Func<Rect, bool>? OnCrop;

        public IReadOnlyList<OcrText> Recognize(Rect crop)
        {
            Crops.Add(crop);
            if (OnCrop is { } f) Assert.True(f(crop));
            return Lines.Where(l => crop.Contains(l.Box)).ToList();
        }

        /// <summary>New pixels under a frame box (the app repainted it).</summary>
        public void Paint(Rect r, byte v)
        {
            for (int y = r.Y; y < r.Bottom; y++) Px.AsSpan(y * Stride + r.X * 4, r.W * 4).Fill(v);
        }

        public byte[] Copy() => (byte[])Px.Clone();
    }

    static Screen CanvasScreen(Fixture f)
    {
        var s = new Screen(f.Window.Bounds);
        for (int i = 0; i < 20; i++)
            s.Lines.Add(new OcrText($"Layer {i} note", new Rect(50 + i % 2 * 700, 100 + i / 2 * 80, 300, 24)));
        return s;
    }

    static OcrView.Outcome Read(OcrView v, Fixture f, Screen s, ElementRegistry<object> reg, Func<bool>? over = null)
    {
        var plan = Coverage.Find(f.Root, f.Window.Bounds);
        return v.Refresh(f.Root, plan, s.Window, s.Copy(), s.Window.W, s.Window.H, s.Stride, s.Recognize, over ?? (() => false),
            (key, node) => reg.Register(key, new object(), node));
    }

    static Dictionary<string, int> IdsByText(OcrView.Outcome o) => o.Added.ToDictionary(n => n.Name, n => n.Id);

    [Fact]
    public void ConsentedCanvasStringsAppearAsRefs()
    {
        var f = Canvas();
        var s = CanvasScreen(f);
        var res = Read(new OcrView(), f, s, new());
        var text = Format.Tree(f.Root, new TreeOptions(Viewport: f.Window.Bounds)).Text;
        int shown = Enumerable.Range(0, 20).Count(i => System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?m)^\s*e[1-9]\d* text ""Layer {i} note"" ocr$"));
        Assert.True(shown >= 18, $"{shown}/20 canvas strings shown as refs:\n{text}");
        Assert.Equal(res.Added.Count, res.Added.Select(n => n.Id).Distinct().Count());
        Assert.Equal(1, res.Read); // one region, one crop
    }

    [Fact]
    public void UnchangedPixelsAreNotReadAgainAndKeepTheirIds()
    {
        var f = Canvas();
        var s = CanvasScreen(f);
        var v = new OcrView();
        var reg = new ElementRegistry<object>();
        var first = IdsByText(Read(v, f, s, reg));
        s.Crops.Clear();
        var again = Read(v, Canvas(), s, reg);
        Assert.Empty(s.Crops);
        Assert.Equal(0, again.Read);
        Assert.Equal(first, IdsByText(again));
    }

    [Fact]
    public void ChangedRowsAloneAreReadAndOtherIdsStay()
    {
        var f = Canvas();
        var s = CanvasScreen(f);
        var v = new OcrView();
        var reg = new ElementRegistry<object>();
        var first = IdsByText(Read(v, f, s, reg));
        var old = s.Lines[10];
        s.Lines[10] = old with { Text = "Totally different words" };
        s.Paint(old.Box, 0x10);
        s.Crops.Clear();
        var next = IdsByText(Read(v, Canvas(), s, reg));
        var crop = Assert.Single(s.Crops);
        Assert.True(crop.Contains(old.Box));
        Assert.True(crop.H <= 2 * TileHash.Tile, $"crop {crop} re-reads more than the changed rows");
        Assert.DoesNotContain("Layer 10 note", next.Keys);
        Assert.DoesNotContain(next["Totally different words"], first.Values); // new text, new id
        foreach (var (t, id) in first.Where(kv => kv.Key != "Layer 10 note")) Assert.Equal(id, next[t]);
    }

    [Fact]
    public void ACropReadsWholeLinesOnly()
    {
        var region = new Rect(0, 0, 1000, 400);
        var line = new OcrText("spans two tile rows", new Rect(100, 50, 300, 30)); // rows 0 and 1
        var crops = OcrView.Crops([new Rect(64, 64, 64, 64)], [region], [line]);
        var c = Assert.Single(crops);
        Assert.True(c.Contains(line.Box));
        Assert.Equal(region.X, c.X);
        Assert.Equal(region.W, c.W);
    }

    [Fact]
    public void TimeBudgetLeavesTheRestForTheNextObserve()
    {
        // Two separate blind panes: two crops on a full read.
        var w = new Rect(0, 0, 800, 600);
        ElementNode Tree()
        {
            var root = new ElementNode { Role = "window", Name = "Game", Bounds = w };
            root.Children.Add(new ElementNode { Role = "button", Name = "Menu", Bounds = new(0, 0, 80, 30), Flags = ElementFlags.CanInvoke, Parent = root });
            root.Children.Add(new ElementNode { Role = "pane", Bounds = new(0, 40, 800, 200), Parent = root });
            root.Children.Add(new ElementNode { Role = "pane", Bounds = new(0, 380, 800, 200), Parent = root });
            return root;
        }
        var s = new Screen(w);
        s.Lines.Add(new OcrText("top text", new Rect(20, 60, 200, 20)));
        s.Lines.Add(new OcrText("bottom text", new Rect(20, 400, 200, 20)));
        var v = new OcrView();
        var reg = new ElementRegistry<object>();
        var root = Tree();
        var res = v.Refresh(root, Coverage.Find(root, w), w, s.Copy(), w.W, w.H, s.Stride, s.Recognize, () => true, (k, n) => reg.Register(k, new object(), n));
        Assert.Equal((1, 1), (res.Read, res.Unread));
        Assert.Equal(["top text"], res.Added.Select(n => n.Name));
        root = Tree();
        res = v.Refresh(root, Coverage.Find(root, w), w, s.Copy(), w.W, w.H, s.Stride, s.Recognize, () => true, (k, n) => reg.Register(k, new object(), n));
        Assert.Equal(0, res.Unread);
        Assert.Equal(["bottom text", "top text"], res.Added.Select(n => n.Name).Order());
    }

    [Fact]
    public void MaskedPixelsAreZeroBeforeTheRecognizerAndRecheckSeesThem()
    {
        var w = new Rect(100, 100, 1000, 800);
        var pwd = new Rect(400, 400, 200, 30); // screen
        var root = new ElementNode { Role = "window", Name = "Remote", Bounds = w };
        root.Children.Add(new ElementNode { Role = "pane", Bounds = w, Parent = root });
        root.Children.Add(new ElementNode { Role = "edit", Bounds = pwd, Flags = ElementFlags.Password, Parent = root });
        var plan = Coverage.Find(root, w);
        var s = new Screen(w);
        var px = s.Copy();
        var mask = new Rect(pwd.X - Coverage.MaskMargin - w.X, pwd.Y - Coverage.MaskMargin - w.Y, pwd.W + 2 * Coverage.MaskMargin, pwd.H + 2 * Coverage.MaskMargin);
        bool Blank(byte[] buf) => Enumerable.Range(mask.Y, mask.H).All(y => buf.AsSpan(y * s.Stride + mask.X * 4, mask.W * 4).IndexOfAnyExcept((byte)0) < 0);
        s.OnCrop = _ => Blank(px);
        s.Lines.Add(new OcrText("hunter2", new Rect(pwd.X - w.X, pwd.Y - w.Y, 120, 24)));
        s.Lines.Add(new OcrText("Connect", new Rect(300, 600, 120, 24)));
        var reg = new ElementRegistry<object>();
        var v = new OcrView();
        var res = v.Refresh(root, plan, w, px, w.W, w.H, s.Stride, s.Recognize, () => false, (k, n) => reg.Register(k, new object(), n));
        Assert.NotEmpty(s.Crops);
        Assert.Equal(["Connect"], res.Added.Select(n => n.Name));

        // The re-check blanks the same masks in a fresh frame.
        var fresh = s.Copy();
        s.OnCrop = _ => Blank(fresh);
        var ok = v.Recheck(res.Added[0].Id, w, fresh, w.W, w.H, s.Stride, s.Recognize);
        Assert.True(ok.Check.Ok);
        Assert.Equal((w.X + 360, w.Y + 612), ok.Point);
    }

    [Fact]
    public void RecheckRefusesChangedVanishedOrUnknownText()
    {
        var f = Canvas();
        var s = CanvasScreen(f);
        var v = new OcrView();
        var res = Read(v, f, s, new());
        var target = res.Added.Single(n => n.Name == "Layer 3 note");
        var line = s.Lines.Single(l => l.Text == "Layer 3 note");

        // A small re-layout: still the same text nearby, the click follows it.
        s.Lines[s.Lines.IndexOf(line)] = line with { Box = line.Box with { X = line.Box.X + 6, Y = line.Box.Y + 3 } };
        var moved = v.Recheck(target.Id, f.Window.Bounds, s.Copy(), s.Window.W, s.Window.H, s.Stride, s.Recognize);
        Assert.True(moved.Check.Ok);
        Assert.Equal((f.Window.Bounds.X + line.Box.X + 6 + 150, f.Window.Bounds.Y + line.Box.Y + 3 + 12), moved.Point);

        s.Lines.RemoveAll(l => l.Text == "Layer 3 note");
        s.Lines.Add(line with { Text = "Delete everything" });
        var changed = v.Recheck(target.Id, f.Window.Bounds, s.Copy(), s.Window.W, s.Window.H, s.Stride, s.Recognize);
        Assert.False(changed.Check.Ok);
        Assert.Null(changed.Point);
        Assert.True(changed.Check.Similarity < Rebind.Same);

        s.Lines.RemoveAll(l => l.Text == "Delete everything");
        var gone = v.Recheck(target.Id, f.Window.Bounds, s.Copy(), s.Window.W, s.Window.H, s.Stride, s.Recognize);
        Assert.False(gone.Check.Ok);
        Assert.Null(gone.Check.Line);

        Assert.False(v.Recheck(99_999, f.Window.Bounds, s.Copy(), s.Window.W, s.Window.H, s.Stride, s.Recognize).Check.Ok);
    }

    [Fact]
    public void AFreshViewNeverReusesAnEarlierViewsIds()
    {
        var f = Canvas();
        var reg = new ElementRegistry<object>();
        var a = Read(new OcrView(), f, CanvasScreen(f), reg).Added.Select(n => n.Id).ToHashSet();
        var g = Canvas();
        var b = Read(new OcrView(), g, CanvasScreen(g), reg).Added.Select(n => n.Id);
        Assert.Empty(a.Intersect(b));
    }

    [Fact]
    public void OcrLinesAreMarkedInTheOutput()
    {
        var n = new ElementNode { Id = 7, Role = "text", Name = "Layer 1", Src = ElementSource.Ocr };
        Assert.Equal("e7 text \"Layer 1\" ocr", Format.ElementLine(n));
        Assert.Equal("e7 text \"Layer 1\"", Format.ElementLine(new ElementNode { Id = 7, Role = "text", Name = "Layer 1" }));
    }
}

public class OcrRiskTests
{
    static ActionContext Point(string? app, string? name, string? ocr, string action = "click", string? host = null) =>
        new() { Action = action, App = app, Name = name, OcrText = ocr, ByPoint = true, Host = host, Role = name is null ? null : "pane" };

    [Fact]
    public void OcrTextRaisesTheRiskWithoutNamingItself()
    {
        var v = RiskClassifier.Classify(Point("mstsc", "", "Delete all files"));
        Assert.Equal((Risk.R3, Kinds.Delete), (v.Risk, v.Kind));
        Assert.DoesNotContain("files", v.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Risk.R1, RiskClassifier.Classify(Point("mstsc", "", null)).Risk);
    }

    [Fact]
    public void OcrTextNeverLowersTheRisk()
    {
        // An unnamed spot in a messenger asks; text seen there must not make it look named and harmless.
        Assert.Equal(Risk.R3, RiskClassifier.Classify(Point("telegram", "", null)).Risk);
        var v = RiskClassifier.Classify(Point("telegram", "", "Hello"));
        Assert.Equal((Risk.R3, Kinds.Unknown), (v.Risk, v.Kind));
        // A UIA "Send" with misread or planted OCR text still sends.
        Assert.Equal(Kinds.Send, RiskClassifier.Classify(Point("telegram", "Send", "Cancel")).Kind);
    }

    [Fact]
    public void PropertyOcrOnlyRaises()
    {
        string[] names = ["", "Send", "OK", "Cancel", "Delete", "Layer 1", "Install", "Pay now", "Edit"];
        string[] apps = ["telegram", "mstsc", "notepad", "systemsettings", "explorer"];
        string[] actions = ["click", "double_click", "type", "key", "invoke", "right_click"];
        foreach (var app in apps)
        foreach (var act in actions)
        foreach (var name in names)
        foreach (var ocr in names.Append("Отправить").Append("Удалить сообщение"))
        {
            var ctx = Point(app, name, ocr, act) with { Text = act == "type" ? "hi" : null, Keys = act == "key" ? "enter" : null };
            var plain = RiskClassifier.Classify(ctx with { OcrText = null });
            var seen = RiskClassifier.Classify(ctx);
            Assert.True(seen.Risk >= plain.Risk, $"{app} {act} '{name}' + ocr '{ocr}': {seen.Risk} < {plain.Risk}");
            // A raised verdict's reason is a fixed phrase: the OCR text never rides along into the journal.
            if (seen.Risk > plain.Risk) Assert.StartsWith("the text read by OCR there looks like ", seen.Reason);
        }
    }
}
