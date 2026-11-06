using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>
/// XB1: browsers through UI Automation alone. Synthetic Chrome/Edge/Firefox trees shaped like their providers
/// (Chromium's OmniboxViewViews, Firefox's urlbar-input, Firefox stacking every tab's document); generated text only.
/// </summary>
public class BrowserUiaTests
{
    const ElementFlags Click = ElementFlags.CanInvoke | ElementFlags.Focusable;
    const ElementFlags Field = ElementFlags.CanValue | ElementFlags.Focusable;

    static ElementNode N(string role, string name = "", Rect r = default, ElementFlags f = ElementFlags.None,
        string? value = null, string? aid = null, string? cls = null, params IEnumerable<ElementNode> kids)
    {
        var n = new ElementNode { Role = role, Name = name, Bounds = r, Flags = f, Value = value, AutomationId = aid, ClassName = cls };
        n.Children.AddRange(kids);
        return n;
    }

    static ElementNode B(string name, Rect r) => N("button", name, r, Click);

    /// <summary>Preorder ids and parent links, as a snapshot assigns them; round-tripped through NodeJson like the corpus.</summary>
    static ElementNode Ids(ElementNode root)
    {
        int id = 0;
        void Walk(ElementNode n) { n.Id = ++id; foreach (var c in n.Children) Walk(c); }
        Walk(root);
        return NodeJson.Read(NodeJson.Write(root));
    }

    static WindowInfo Win(string app, string title, string cls, Rect b) => new("w1", 0x10001, 4001, app, title, cls, "app", b, null, WindowFlags.Foreground);

    static readonly Rect Screen = new(0, 0, 1400, 1000);

    static IEnumerable<ElementNode> Page(string title, int y0) =>
    [
        N("header", $"{title} heading", new(40, y0 + 20, 800, 30)),
        N("text", $"{title}: synthetic paragraph for the page body", new(40, y0 + 60, 900, 24)),
        N("link", $"{title} more information", new(40, y0 + 100, 300, 24), ElementFlags.CanInvoke),
        N("edit", "Search the site", new(40, y0 + 140, 300, 28), Field),
        N("button", "Subscribe", new(360, y0 + 140, 100, 28), Click),
    ];

    /// <summary>Chrome or Edge: tab strip, toolbar with the omnibox, bookmarks, extension buttons, then the page.</summary>
    static ElementNode Chromium(string barName, string? barClass, string? address, string[] tabs, int selected, string pageTitle, string? docUrl)
    {
        return Ids(N("window", pageTitle, Screen, kids:
        [
            N("pane", "", new(0, 0, 1400, 120), kids:
            [
                N("tab", "Tab strip", new(0, 0, 1200, 40), kids: tabs.Select((t, i) => N("tabitem", t, new(i * 200, 0, 200, 40),
                    ElementFlags.CanSelect | (i == selected ? ElementFlags.Selected : 0), kids: [B("Close", new(i * 200 + 170, 8, 24, 24))]))),
                N("toolbar", "", new(0, 40, 1400, 44), kids:
                [
                    B("Back", new(8, 46, 32, 32)), B("Forward", new(44, 46, 32, 32)), B("Reload", new(80, 46, 32, 32)),
                    N("group", "", new(130, 44, 900, 36), kids: [N("edit", barName, new(160, 46, 860, 32), Field, value: address, cls: barClass)]),
                    B("Extensions", new(1300, 46, 32, 32)), B("Settings and more", new(1350, 46, 32, 32)),
                ]),
                N("toolbar", "Bookmarks", new(0, 84, 1400, 36), kids: Enumerable.Range(0, 6).Select(i => B($"Bookmark {i}", new(i * 120, 86, 110, 30)))),
            ]),
            N("pane", "", new(0, 120, 1400, 880), cls: "Chrome_RenderWidgetHostHWND", kids:
            [
                N("doc", pageTitle, new(0, 120, 1400, 880), ElementFlags.ReadOnly, value: docUrl, kids:
                [
                    .. Page(pageTitle, 120),
                    N("doc", "Embedded frame", new(40, 400, 600, 200), ElementFlags.ReadOnly, value: "https://frames.example/embed",
                        kids: [N("button", "Play", new(60, 420, 80, 30), Click)]),
                ]),
            ]),
        ]));
    }

    static ElementNode ChromeEn(string? address = "example.com/path", bool focused = false)
    {
        var root = Chromium("Address and search bar", "OmniboxViewViews", address, ["Example Domain", "Other tab", "Third tab"], 0,
            "Example Domain", "https://example.com/path");
        if (focused) BrowserUia.AddressBar(root)!.Flags |= ElementFlags.Focused;
        return root;
    }

    /// <summary>Edge in Russian, without the view class: found by its localized name.</summary>
    static ElementNode EdgeRu() => Chromium("Адресная строка и строка поиска", null, "ya.ru/search?text=погода", ["Поиск", "Почта"], 0,
        "Поиск", "https://ya.ru/search?text=погода");

    /// <summary>Firefox: the urlbar (localized name), and every tab's document stacked in one cell.</summary>
    static ElementNode Firefox(string? address, bool covered, string? activeUrl = "https://example.org/", string? backgroundUrl = "https://background.example/")
    {
        var off = covered ? ElementFlags.Offscreen : 0;
        var cell = new Rect(0, 90, 1400, 910);
        return Ids(N("window", "Example Org — Mozilla Firefox", Screen, kids:
        [
            N("tab", "", new(0, 0, 1400, 40), off, kids: new[] { "Background Page", "Example Org" }.Select((t, i) =>
                N("tabitem", t, new(i * 240, 0, 240, 40), off | ElementFlags.CanSelect | (i == 1 ? ElementFlags.Selected : 0)))),
            N("toolbar", "Navigation", new(0, 40, 1400, 50), off, kids:
            [
                B("Back", new(8, 48, 32, 32)),
                N("edit", "Поиск или адрес", new(130, 48, 900, 32), Field | off, value: address, aid: "urlbar-input"),
            ]),
            N("pane", "", cell, off, kids:
            [
                N("doc", "Background Page", covered ? cell : default, off | ElementFlags.ReadOnly, value: backgroundUrl, kids: Page("Background Page", 90)),
                N("doc", "Example Org", cell, off | ElementFlags.ReadOnly, value: activeUrl, kids: Page("Example Org", 90)),
            ]),
        ]));
    }

    static TreeOptions Opts => new(Viewport: Screen);

    // ---- detection ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("chrome", "Chrome_WidgetWin_1", BrowserKind.Chromium)]
    [InlineData("msedge", "Chrome_WidgetWin_1", BrowserKind.Chromium)]
    [InlineData("brave", "Chrome_WidgetWin_1", BrowserKind.Chromium)]
    [InlineData("vivaldi", "Chrome_WidgetWin_1", BrowserKind.Chromium)]
    [InlineData("opera", "Chrome_WidgetWin_1", BrowserKind.Chromium)]
    [InlineData("firefox", "MozillaWindowClass", BrowserKind.Firefox)]
    [InlineData("code", "Chrome_WidgetWin_1", BrowserKind.None)]          // Electron app
    [InlineData("chrome", "Chrome_WidgetWin_2", BrowserKind.None)]        // browser helper window
    [InlineData("thunderbird", "MozillaWindowClass", BrowserKind.None)]
    [InlineData("firefox", "MozillaDialogClass", BrowserKind.None)]
    [InlineData("notepad", "Notepad", BrowserKind.None)]
    public void KindOfBrowserWindows(string app, string cls, BrowserKind kind) =>
        Assert.Equal(kind, BrowserUia.KindOf(Win(app, "Title", cls, Screen)));

    [Fact]
    public void CorpusHasOnlyFirefoxAsBrowser()
    {
        // Every other corpus window keeps the generic observe text byte for byte (Agent.WindowTree falls through).
        var browsers = Corpus.All().Where(f => BrowserUia.KindOf(f.Window) != BrowserKind.None).Select(f => f.Name);
        Assert.Equal(["firefox-covered"], browsers);
    }

    [Fact]
    public void CoverageNeedsSameBrowserActiveTabAndTitlePrefix()
    {
        var w = Win("chrome", "Example Domain - Google Chrome", "Chrome_WidgetWin_1", Screen);
        Assert.True(BrowserUia.Covers("chrome", "Example Domain", true, w));
        Assert.False(BrowserUia.Covers("chrome", "Example Domain", false, w));   // background tab
        Assert.False(BrowserUia.Covers("msedge", "Example Domain", true, w));    // other browser
        Assert.False(BrowserUia.Covers("chrome", "Other tab", true, w));         // other window of the same browser
        Assert.False(BrowserUia.Covers("chrome", "", true, w));                  // untitled tab matches every window
        Assert.False(BrowserUia.Covers("chrome", "example domain", true, w));    // ordinal, like the extension path
    }

    // ---- address field -----------------------------------------------------------------------------------------

    [Fact]
    public void AddressBarChromeByClass() => Assert.Equal("example.com/path", BrowserUia.AddressBar(ChromeEn())!.Value);

    [Fact]
    public void AddressBarEdgeRussianByName() =>
        Assert.Equal("Адресная строка и строка поиска", BrowserUia.AddressBar(EdgeRu())!.Name);

    [Fact]
    public void AddressBarFirefoxById() => Assert.Equal("urlbar-input", BrowserUia.AddressBar(Firefox("https://example.org/", false))!.AutomationId);

    [Fact]
    public void AddressBarNeverAPageField()
    {
        // A page field named like the address bar (a phishing page can name its inputs anything) is not the browser's.
        var root = Ids(N("window", "w", Screen, kids:
        [
            N("doc", "Page", new(0, 120, 1400, 880), kids: [N("edit", "Address and search bar", new(0, 200, 400, 30), Field, value: "web.whatsapp.com", cls: "OmniboxViewViews")]),
            N("toolbar", "", new(0, 40, 1400, 44), kids: [N("edit", "Address and search bar", new(0, 40, 400, 30), Field, value: "example.com")]),
        ]));
        Assert.Equal("example.com", BrowserUia.AddressBar(root)!.Value);
        root.Children.RemoveAt(1);
        Assert.Null(BrowserUia.AddressBar(root));
    }

    [Fact]
    public void AddressBarMissingInNonBrowserTrees()
    {
        foreach (var f in Corpus.All().Where(f => f.Name != "firefox-covered")) Assert.Null(BrowserUia.AddressBar(f.Root));
    }

    [Fact]
    public void IsAddressBarOnFindResults()
    {
        // UiaService.Find returns parentless nodes: the predicate must work on the node alone.
        Assert.True(BrowserUia.IsAddressBar(N("edit", "x", cls: "OmniboxViewViews")));
        Assert.True(BrowserUia.IsAddressBar(N("edit", "x", aid: "urlbar-input")));
        Assert.True(BrowserUia.IsAddressBar(N("edit", "ADDRESS AND SEARCH BAR")));
        Assert.False(BrowserUia.IsAddressBar(N("button", "Address and search bar")));
        Assert.False(BrowserUia.IsAddressBar(N("edit", "Search")));
    }

    // ---- host ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("example.com/path", "example.com")]
    [InlineData("web.whatsapp.com", "web.whatsapp.com")]
    [InlineData("https://Mail.Google.com/mail/u/0/#inbox", "mail.google.com")]
    [InlineData("  https://example.org/  ", "example.org")]
    [InlineData("http://192.168.1.1/admin", "192.168.1.1")]
    [InlineData("localhost:3000/app", "localhost")]
    [InlineData("example.com:8080", "example.com")]
    [InlineData("ya.ru/search?text=погода сегодня", "ya.ru")]   // Chromium shows the query unescaped
    [InlineData("пример.рф/путь", "пример.рф")]
    [InlineData("chrome://settings", "settings")]              // same as HostOf on an extension tab URL
    [InlineData("weather today", null)]                         // search text being typed
    [InlineData("whatsapp", null)]                              // one word: typed text, not a host
    [InlineData("whatsapp/x", null)]
    [InlineData("localhost", "localhost")]
    [InlineData("10.0.0.2:8080", "10.0.0.2")]
    [InlineData("http://[::1]:8080/x", "[::1]")]
    [InlineData("about:blank", null)]
    [InlineData("data:text/html,<b>x</b>", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("mailto:someone@example.com", null)]
    [InlineData("file:///C:/temp/a.html", null)]
    [InlineData("view-source:https://example.com/", null)]
    [InlineData("https://", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void HostFromAddressValues(string? value, string? host) => Assert.Equal(host, BrowserUia.HostFromAddress(value));

    [Fact]
    public void HostOfAddressBars()
    {
        Assert.Equal("example.com", BrowserUia.HostOf(BrowserUia.AddressBar(ChromeEn())));
        Assert.Equal("ya.ru", BrowserUia.HostOf(BrowserUia.AddressBar(EdgeRu())));
        Assert.Equal("example.org", BrowserUia.HostOf(BrowserUia.AddressBar(Firefox("https://example.org/", covered: true))));
        Assert.Null(BrowserUia.HostOf(null));
        Assert.Null(BrowserUia.HostOf(BrowserUia.AddressBar(ChromeEn(address: null))));
        // While the field has the focus its text may be someone's typing, not the page shown.
        Assert.Null(BrowserUia.HostOf(BrowserUia.AddressBar(ChromeEn(focused: true))));
    }

    [Fact]
    public void WebMessengerRulesApplyWithoutTheExtension()
    {
        // The host from the address field reaches the risk gate: Enter in web.whatsapp.com is a send.
        var bar = BrowserUia.AddressBar(Chromium("Address and search bar", "OmniboxViewViews", "web.whatsapp.com", ["WhatsApp"], 0, "WhatsApp", null))!;
        var ctx = new ActionContext { Action = "type", App = "chrome", WindowTitle = "(2) Chats - Google Chrome", Host = BrowserUia.HostOf(bar), Text = "hi\n" };
        Assert.Equal(Risk.R3, RiskClassifier.Classify(ctx).Risk);
        Assert.NotEqual(Risk.R3, RiskClassifier.Classify(ctx with { Host = null }).Risk); // the title alone would not tell
    }

    [Theory]
    [InlineData("example.com", "https://example.com")]
    [InlineData("https://example.com/a?b=c", "https://example.com/a?b=c")]
    [InlineData("http://localhost:3000", "http://localhost:3000")]
    [InlineData("about:blank", "about:blank")]
    [InlineData("file:///C:/temp/a.html", "file:///C:/temp/a.html")]
    [InlineData("javascript://%0aalert(1)", null)]   // eval through the address bar
    [InlineData("javascript:alert(1)", null)]
    [InlineData("data:text/html,<script>x</script>", null)]
    [InlineData("chrome://settings", null)]
    [InlineData("example.com\nmore", null)]          // Enter typed early
    [InlineData("example.com\tx", null)]             // Tab moves the focus
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NavigableUrls(string? url, string? expected) => Assert.Equal(expected, BrowserUia.NavigableUrl(url));

    // ---- active document -----------------------------------------------------------------------------------------

    [Fact]
    public void ActiveDocumentByUrlEvenWhenAllOffscreen()
    {
        var root = Firefox("https://example.org/", covered: true);
        Assert.Equal("Example Org", BrowserUia.ActiveDocument(root, Screen, "https://example.org/", "Example Org")!.Name);
        // Chromium hides scheme and www: still the same page.
        Assert.Equal("Example Domain", BrowserUia.ActiveDocument(ChromeEn(), Screen, "example.com/path/", null)!.Name);
    }

    [Fact]
    public void ActiveDocumentWithoutUrlValues()
    {
        // Covered, no values: the selected tab's title decides (the corpus's covered Firefox too).
        var root = Firefox(null, covered: true, activeUrl: null, backgroundUrl: null);
        Assert.Equal("Example Org", BrowserUia.ActiveDocument(root, Screen, null, "Example Org")!.Name);
        var corpus = Corpus.All().Single(f => f.Name == "firefox-covered");
        Assert.Equal("Example Domain", BrowserUia.ActiveDocument(corpus.Root, corpus.Window.Bounds, "not-a-match.example", "Example Domain")!.Name);
        // Visible: the background document has no rect, the shown one covers the viewport.
        var shown = Firefox("garbage value with spaces", covered: false, activeUrl: null, backgroundUrl: null);
        Assert.Equal("Example Org", BrowserUia.ActiveDocument(shown, Screen, "garbage value with spaces", null)!.Name);
    }

    [Fact]
    public void ActiveDocumentIgnoresFramesAndMissingDocs()
    {
        var root = ChromeEn();
        // The frame's URL matches, but a frame is part of its page, never the page itself.
        Assert.Equal("Example Domain", BrowserUia.ActiveDocument(root, Screen, "https://frames.example/embed", null)!.Name);
        root.Children.RemoveAt(1);
        Assert.Null(BrowserUia.ActiveDocument(root, Screen, "example.com/path", null));
    }

    // ---- rendering -----------------------------------------------------------------------------------------------

    [Fact]
    public void RenderChromeHeaderThenPage()
    {
        var root = ChromeEn();
        var (text, emitted, _, hidden) = BrowserUia.Render(root, Opts)!.Value;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Matches("^tabs: e\\d+ \"Example Domain\"\\* e\\d+ \"Other tab\" e\\d+ \"Third tab\"$", lines[0]);
        Assert.Matches("^e\\d+ url \"example.com/path\"$", lines[1]);
        Assert.Matches("^e\\d+ doc \"Example Domain\" =\"https://example.com/path\" ro$", lines[2]);
        Assert.All(lines.Skip(3), l => Assert.StartsWith(" ", l));
        Assert.Contains(lines, l => l.Contains("link \"Example Domain more information\""));
        Assert.Contains(lines, l => l.Contains("button \"Play\""));   // frames stay inside their page
        // Toolbar noise is folded away: no Back/Reload/bookmark/extension lines, no page field taken for the address.
        Assert.DoesNotContain("Back", text);
        Assert.DoesNotContain("Bookmark", text);
        Assert.DoesNotContain("Extensions", text);
        Assert.DoesNotContain("Close", text);
        Assert.Equal(lines.Length + 2, emitted); // the tabs line holds three elements
        Assert.True(Tokens.Estimate(text) < Tokens.Estimate(Format.Tree(root, Opts).Text));
        Assert.False(hidden);
    }

    [Fact]
    public void RenderEdgeRussian()
    {
        var text = BrowserUia.Render(EdgeRu(), Opts)!.Value.Text;
        Assert.Matches("^tabs: e\\d+ \"Поиск\"\\* e\\d+ \"Почта\"\ne\\d+ url \"ya.ru/search\\?text=погода\"\ne\\d+ doc \"Поиск\"", text);
    }

    [Fact]
    public void RenderFirefoxShowsOnlyTheShownTab()
    {
        var text = BrowserUia.Render(Firefox("https://example.org/", covered: false), Opts)!.Value.Text;
        Assert.Contains("\"Example Org\"*", text);
        Assert.Contains("url \"https://example.org/\"", text);
        Assert.Contains("Example Org more information", text);
        Assert.DoesNotContain("Background Page more information", text);
    }

    [Fact]
    public void RenderCoveredByExtensionIsTheHeaderOnly()
    {
        // The caller appends the tab's page as the extension reads it (P3.T7).
        var (text, emitted, _, hidden) = BrowserUia.Render(ChromeEn(), Opts, bridgeTab: "t5")!.Value;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("tabs: ", lines[0]);
        Assert.Contains(" url \"example.com/path\"", lines[1]);
        Assert.DoesNotContain("more information", text);
        Assert.Equal(4, emitted); // three tabs and the address: no covered-window handling
        Assert.False(hidden);
        // A later page has no header lines left: nothing, not "no elements".
        Assert.Equal("", BrowserUia.Render(ChromeEn(), Opts with { Offset = 4 }, bridgeTab: "t5")!.Value.Text);
    }

    [Fact]
    public void RenderMalformedOrMissingAddress()
    {
        var text = BrowserUia.Render(ChromeEn(address: null), Opts)!.Value.Text;
        Assert.Matches("\ne\\d+ url \"\"\n", text);
        Assert.Contains("doc \"Example Domain\"", text);   // the visible document still found
        var focused = BrowserUia.Render(ChromeEn(address: "half typed \"query\"", focused: true), Opts)!.Value.Text;
        Assert.Matches("\ne\\d+ url \"half typed 'query'\" focus\n", focused);
        var noDoc = ChromeEn();
        noDoc.Children.RemoveAt(1);
        Assert.EndsWith("(no page in UI Automation yet: observe again, or capture with ocr)\n", BrowserUia.Render(noDoc, Opts)!.Value.Text);
    }

    [Fact]
    public void RenderFallsBackForOtherTrees()
    {
        // No address field (popups, DevTools, PWAs) or full:true: the generic rendering applies.
        foreach (var f in Corpus.All().Where(f => f.Name != "firefox-covered")) Assert.Null(BrowserUia.Render(f.Root, Opts));
        Assert.Null(BrowserUia.Render(ChromeEn(), Opts with { Full = true }));
    }

    [Fact]
    public void RenderPagesThroughTheDocument()
    {
        var root = ChromeEn();
        var first = BrowserUia.Render(root, Opts with { MaxItems = 2 })!.Value.Text;
        Assert.Contains("… +", first);
        var next = BrowserUia.Render(root, Opts with { MaxItems = 2, Offset = 2 })!.Value.Text;
        Assert.DoesNotContain("tabs:", next);   // the header is shown once, on the first page
        Assert.DoesNotContain(" url ", next);
        Assert.StartsWith(" e", next);
    }

    [Fact]
    public void ManyTabsAreCapped()
    {
        var titles = Enumerable.Range(0, 30).Select(i => $"Tab {i}").ToArray();
        var root = Chromium("Address and search bar", "OmniboxViewViews", "example.com", titles, 25, "Tab 25", "https://example.com/");
        var header = BrowserUia.Render(root, Opts)!.Value.Text.Split('\n')[0];
        // The selected tab is always listed, even beyond the cap.
        Assert.EndsWith($"\"Tab 18\" e{root.Descendants().First(n => n.Name == "Tab 25").Id} \"Tab 25\"* +10 more", header);
        Assert.DoesNotContain("\"Tab 19\"", header);
    }

    // ---- review fixes --------------------------------------------------------------------------------------------

    [Fact]
    public void CoveredFirefoxStillTakesTheCoveredWindowPath()
    {
        // The path Agent.Observe uses (Agent.WindowTree = BrowserUia.View): the header lines must not hide that the
        // page is empty, or a covered Firefox without the extension is never read in front.
        var ff = Corpus.All().Single(f => f.Name == "firefox-covered");
        var opts = new TreeOptions(Viewport: ff.Window.Bounds);
        var view = BrowserUia.View(ff.Root, ff.Window, opts);
        Assert.Contains(" url \"https://example.com/\"", view.Text);
        Assert.True(view.PageHidden);
        // Shown pages, and pages read through the extension, are not hidden.
        var chrome = Win("chrome", "Example Domain - Google Chrome", "Chrome_WidgetWin_1", Screen);
        Assert.False(BrowserUia.View(ChromeEn(), chrome, Opts).PageHidden);
        Assert.False(BrowserUia.View(Firefox("https://example.org/", covered: false), Win("firefox", "Example Org — Mozilla Firefox", "MozillaWindowClass", Screen), Opts).PageHidden);
        Assert.False(BrowserUia.View(ChromeEn(), chrome, Opts, bridgeTab: "t5").PageHidden);
    }

    [Fact]
    public void OtherWindowsViewExactlyAsFormatTree()
    {
        foreach (var f in Corpus.All().Where(f => f.Name != "firefox-covered"))
        {
            var opts = new TreeOptions(Viewport: f.Window.Bounds);
            var (text, emitted, total) = Format.Tree(f.Root, opts);
            Assert.Equal((text, emitted, total, emitted < 3), BrowserUia.View(f.Root, f.Window, opts));
        }
    }

    [Fact]
    public void PageHostNeedsTheDocumentToConfirmTheAddress()
    {
        static ElementNode Doc(string title, string? url) => N("doc", title, value: url);
        var bar = N("edit", "Address and search bar", value: "example.com", cls: "OmniboxViewViews");
        Assert.Equal("example.com", BrowserUia.PageHost(bar, [Doc("Example", "https://example.com/a")], "Example - Google Chrome"));
        // Unfinished text left in the field after the focus went back to the page: the page is WhatsApp.
        Assert.Null(BrowserUia.PageHost(bar, [Doc("WhatsApp", "https://web.whatsapp.com/")], "WhatsApp - Google Chrome"));
        // A background tab of that host (Firefox stacks every tab's document) is not the page shown.
        Assert.Null(BrowserUia.PageHost(bar, [Doc("WhatsApp", "https://web.whatsapp.com/"), Doc("Example", "https://example.com/")], "WhatsApp — Mozilla Firefox"));
        Assert.Null(BrowserUia.PageHost(bar, [], "Example - Google Chrome"));           // no document yet
        Assert.Null(BrowserUia.PageHost(N("edit", "Address and search bar", value: "whatsapp", cls: "OmniboxViewViews"),
            [Doc("", "https://whatsapp/")], "WhatsApp - Google Chrome"));               // one word is never a host
        // Unconfirmed host: the browser-title messenger fallback still makes Enter a send (R3, not R1).
        var ctx = new ActionContext
        {
            Action = "type", App = "chrome", WindowTitle = "WhatsApp - Google Chrome", Text = "hi\n",
            Host = BrowserUia.PageHost(N("edit", "Address and search bar", value: "whatsapp", cls: "OmniboxViewViews"), [Doc("WhatsApp", "https://web.whatsapp.com/")], "WhatsApp - Google Chrome"),
        };
        Assert.Equal(Risk.R3, RiskClassifier.Classify(ctx).Risk);
        Assert.Equal(Risk.R3, RiskClassifier.Classify(ctx with { Host = BrowserUia.PageHost(bar, [Doc("WhatsApp", "https://web.whatsapp.com/")], ctx.WindowTitle!) }).Risk);
    }

    [Fact]
    public void CoveringTabIsUnambiguous()
    {
        var a = Win("chrome", "Google Maps - Google Chrome", "Chrome_WidgetWin_1", Screen);
        var b = Win("chrome", "Google - Google Chrome", "Chrome_WidgetWin_1", Screen);
        List<(string, string, bool)> tabs = [("chrome", "Google", true), ("chrome", "Google Maps", true)];
        Assert.Equal(1, BrowserUia.CoveringTab(tabs, a));   // "Google" is a prefix of A's title, but not A's tab
        Assert.Equal(0, BrowserUia.CoveringTab(tabs, b));
        Assert.Equal(-1, BrowserUia.CoveringTab([("chrome", "Google", true)], a));
        // Two windows on "New Tab": either could be this one, so neither covers it.
        var n = Win("chrome", "New Tab - Google Chrome", "Chrome_WidgetWin_1", Screen);
        Assert.Equal(-1, BrowserUia.CoveringTab([("chrome", "New Tab", true), ("chrome", "New Tab", true)], n));
        // The longest title wins when titles contain the separator themselves.
        var s = Win("chrome", "Docs - Project - Google Chrome", "Chrome_WidgetWin_1", Screen);
        Assert.Equal(1, BrowserUia.CoveringTab([("chrome", "Docs", true), ("chrome", "Docs - Project", true)], s));
        // Edge appends "and N more pages" to the active tab's title.
        Assert.Equal(0, BrowserUia.CoveringTab([("msedge", "Inbox", true)], Win("msedge", "Inbox and 3 more pages - Personal - Microsoft Edge", "Chrome_WidgetWin_1", Screen)));
    }

    [Fact]
    public void BrowserDialogsAreListedAndTheHeaderCountsTowardMax()
    {
        var root = ChromeEn();
        var bubble = N("window", "example.com wants to show notifications", new(160, 90, 400, 160), kids: [B("Allow", new(170, 200, 80, 30)), B("Block", new(260, 200, 80, 30))]);
        root.Children[0].Children.Add(bubble);
        root = Ids(root);
        var text = BrowserUia.Render(root, Opts)!.Value.Text;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Matches("^e\\d+ window \"example.com wants to show notifications\"", lines[2]);
        Assert.Matches("^e\\d+ doc ", lines[3]);
        var (small, emitted, _, _) = BrowserUia.Render(root, Opts with { MaxItems = 6 })!.Value;
        Assert.Equal(4 + 2, small.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => !l.Contains("… +")));
        Assert.Contains("… +", small);
        Assert.Equal(3 + 1 + 1 + 1 + 2, emitted); // three tabs, url, bubble, doc, then two page lines
    }

    // ---- P3.T7: the browser's own UI without the page ------------------------------------------------------------

    static ElementNode Copy(ElementNode el, ElementNode? parent) => new()
    {
        Id = el.Id, Role = el.Role, Name = el.Name, Value = el.Value, AutomationId = el.AutomationId, ClassName = el.ClassName,
        Bounds = el.Bounds, Flags = el.Flags, Parent = parent,
    };

    /// <summary>The walk UiaService.SnapshotChrome makes, over a synthetic tree; <paramref name="entered"/> gets every node whose children were asked for.</summary>
    static ElementNode ChromeWalk(ElementNode full, List<ElementNode> entered) =>
        BoundedWalk.Run(full, 1500, Screen, (el, _) => { entered.Add(el); return el.Children; }, Copy, BrowserUia.ChromeLeaf);

    static bool InsideDoc(ElementNode n)
    {
        for (var p = n.Parent; p is not null; p = p.Parent) if (p.Role == "doc") return true;
        return false;
    }

    static IEnumerable<ElementNode> Browsers()
    {
        yield return ChromeEn();
        yield return EdgeRu();
        yield return Firefox("https://example.org/", covered: false);
        var withBubble = ChromeEn();
        withBubble.Children[0].Children.Add(N("window", "example.com wants to show notifications", new(160, 90, 400, 160),
            kids: [B("Allow", new(170, 200, 80, 30)), B("Block", new(260, 200, 80, 30))]));
        yield return Ids(withBubble);
    }

    [Fact]
    public void ChromeWalkNeverAsksForThePage()
    {
        foreach (var full in Browsers())
        {
            var entered = new List<ElementNode>();
            var chrome = ChromeWalk(full, entered);
            // No round trip into a document, a field, a button or a tab; nothing of the page is read at all.
            Assert.All(entered, n => Assert.False(n.Role is "doc" or "edit" or "button" or "tabitem" || InsideDoc(n), $"{n.Role} \"{n.Name}\""));
            Assert.All(chrome.Descendants(), n => Assert.False(InsideDoc(n), $"{n.Role} \"{n.Name}\""));
            // The top documents stay, as leaves: the shown one is still found by its address.
            var docs = chrome.Descendants().Where(n => n.Role == "doc").ToList();
            Assert.NotEmpty(docs);
            Assert.All(docs, d => Assert.Empty(d.Children));
            Assert.True(chrome.Descendants().Count() < full.Descendants().Count());
        }
    }

    [Fact]
    public void ChromeWalkRendersTheSameHeader()
    {
        foreach (var full in Browsers())
        {
            var chrome = ChromeWalk(full, []);
            Assert.Equal(BrowserUia.Render(full, Opts, bridgeTab: "t5"), BrowserUia.Render(chrome, Opts, bridgeTab: "t5"));
            // The same element ids: refs from the header act on the same controls either way.
            Assert.Equal(BrowserUia.AddressBar(full)!.Id, BrowserUia.AddressBar(chrome)!.Id);
        }
        var c = ChromeWalk(ChromeEn(), []);
        Assert.Equal("example.com", BrowserUia.PageHost(BrowserUia.AddressBar(c), c.Descendants().Where(n => n.Role == "doc"), "Example Domain - Google Chrome"));
    }

    [Fact]
    public void TabShownOnlyWhenTheAddressNamesItsHost()
    {
        Assert.True(BrowserUia.ShowsTab(ChromeEn(), "https://example.com/path"));
        Assert.True(BrowserUia.ShowsTab(ChromeWalk(ChromeEn(), []), "https://EXAMPLE.com/other#x")); // the host, from the page-less read too
        Assert.True(BrowserUia.ShowsTab(Firefox("https://example.org/", covered: true), "https://example.org/"));
        Assert.False(BrowserUia.ShowsTab(ChromeEn(), "https://www.youtube.com/"));                 // same title, another window's tab
        Assert.False(BrowserUia.ShowsTab(ChromeEn(address: ""), "edge://newtab/"));                 // a new tab names no host
        Assert.False(BrowserUia.ShowsTab(ChromeEn(address: "about:blank"), "about:blank"));
        Assert.False(BrowserUia.ShowsTab(ChromeEn(focused: true), "https://example.com/path"));     // being typed in: proves nothing
        var noBar = ChromeEn();
        noBar.Children[0].Children.RemoveAt(1); // the toolbar with the address field (fullscreen, a UI of its own)
        Assert.False(BrowserUia.ShowsTab(noBar, "https://example.com/path"));
    }

    [Fact]
    public void LaterPageOfAWindowReadThroughItsTabIsNotEmpty()
    {
        // QuietRead.Render, the path Agent.Observe takes: the header was on the first page, the page comes from the tab.
        var edge = Win("msedge", "Example Domain - Microsoft Edge", "Chrome_WidgetWin_1", Screen);
        var read = new QuietReadResult(ChromeEn(), Screen, null);
        Assert.Equal("", QuietRead.Render(edge, read, Opts with { Offset = 4 }, bridge: true, lastSeen: null, bridgeTab: "t5").Text);
        var first = QuietRead.Render(edge, read, Opts, bridge: true, lastSeen: null, bridgeTab: "t5");
        Assert.StartsWith("⟦untrusted:ui⟧\ntabs: ", first.Text);
        Assert.DoesNotContain("more information", first.Text);
        Assert.False(first.Hidden);
    }
}
