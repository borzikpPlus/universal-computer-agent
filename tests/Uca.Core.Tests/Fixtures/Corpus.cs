using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>One synthetic window as observe would see it: framework-shaped tree, generated text only.</summary>
public sealed record Fixture(string Name, WindowInfo Window, ElementNode Root)
{
    /// <summary>Minimized: the restored rect GetWindowPlacement reports (screen coordinates).</summary>
    public Rect? Restored { get; init; }
    /// <summary>UWP frame whose CoreWindow Windows detached while the app is suspended.</summary>
    public bool Suspended { get; init; }

    /// <summary>
    /// What a default observe of the window costs: window line plus the interactive tree, read the way Agent.Observe
    /// reads it (<see cref="QuietRead"/>: viewport and label of a minimized window, note of a covered one).
    /// </summary>
    public string Render(TreeOptions? o = null)
    {
        var read = QuietRead.Read(Window, new FixtureReader(this));
        var body = QuietRead.Render(Window, read, o ?? new TreeOptions(), bridge: false, lastSeen: null);
        return Format.Window(Window) + "\n" + (body.Hidden ? body.Text : read.Note + body.Tree);
    }

    public int NodeCount => 1 + Root.Descendants().Count();

    public override string ToString() => Name;
}

/// <summary>The platform side of a fixture: counts the UI Automation calls a read makes.</summary>
public sealed class FixtureReader(Fixture f) : IQuietReader
{
    public int UiaCalls { get; private set; }
    public Rect? Viewport { get; private set; }
    public bool HostsCoreWindow() => !f.Suspended; // a Win32 child-window lookup, not UIA
    public Rect? RestoredBounds() => f.Restored;

    public IReadOnlyList<Rect> RootRects()
    {
        UiaCalls++;
        return [f.Root.Bounds, .. f.Root.Children.Select(c => c.Bounds)];
    }

    public ElementNode Snapshot(Rect? viewport)
    {
        UiaCalls++;
        Viewport = viewport;
        return f.Root;
    }
}

/// <summary>
/// Synthetic fixture corpus. Each tree reproduces a shape real frameworks hand to UI Automation (Qt without offscreen
/// flags, Chromium's (0,0) when minimized, Firefox's all-offscreen when covered, ...), so the token gate and the
/// C1-C3 work can be tested offline. All text is generated here: never paste captured user content into it.
/// </summary>
public static class Corpus
{
    const ElementFlags Off = ElementFlags.Offscreen;
    const ElementFlags Click = ElementFlags.CanInvoke | ElementFlags.Focusable;
    const ElementFlags Field = ElementFlags.CanValue | ElementFlags.Focusable;
    // GetWindowRect of an iconic window.
    static readonly Rect MinRect = new(-32000, -32000, 160, 28);

    public static IReadOnlyList<Fixture> All() =>
    [
        QtChat(), ElectronPartial(), FirefoxCovered(), MinimizedWin32(), MinimizedQt(), MinimizedQtMaximized(), MinimizedChromium(),
        UwpMinimized(), QtHidden(), Ide3k(), CanvasSparse(), Terminal(), OwnerDrawn(), ElectronChat(),
    ];

    static ElementNode N(string role, string name = "", Rect r = default, ElementFlags f = ElementFlags.None,
        string? value = null, string? aid = null, string? cls = null, params IEnumerable<ElementNode> kids)
    {
        var n = new ElementNode { Role = role, Name = name, Bounds = r, Flags = f, Value = value, AutomationId = aid, ClassName = cls };
        n.Children.AddRange(kids);
        return n;
    }

    static ElementNode T(string name, Rect r, ElementFlags f = ElementFlags.None) => N("text", name, r, f);
    static ElementNode B(string name, Rect r, ElementFlags f = ElementFlags.None) => N("button", name, r, Click | f);

    /// <summary>Preorder ids from 1 and parent links, as a snapshot would assign them.</summary>
    static Fixture Make(string name, WindowInfo w, ElementNode root)
    {
        int id = 0;
        void Walk(ElementNode n, ElementNode? p)
        {
            n.Id = ++id;
            n.Parent = p;
            foreach (var c in n.Children) Walk(c, n);
        }
        Walk(root, null);
        return new Fixture(name, w, root);
    }

    static WindowInfo Win(int n, string app, string title, string cls, Rect b, WindowFlags f = WindowFlags.None, string kind = "app") =>
        new($"w{n}", 0x10000 + n, 4000 + n, app, title, cls, kind, b, null, f);

    static string Msg(int i) => i % 3 == 0
        ? $"Сообщение {i}: синтетический текст для проверки бюджета токенов"
        : $"Message {i}: synthetic sample text for the token gate, nothing real";

    static string Clock(int i) => $"{9 + i / 60 % 12}:{i % 60:00}";

    static IEnumerable<ElementNode> Chats(int count, int x, int y) => Enumerable.Range(0, count).Select(i =>
        N("item", $"Contact {i}", new(x, y + i * 90, 400, 90), ElementFlags.CanSelect | (i == 0 ? ElementFlags.Selected : 0),
            kids: [T($"Contact {i}", new(x + 80, y + i * 90 + 10, 240, 24)), T(Msg(i), new(x + 80, y + i * 90 + 44, 300, 24)),
                   T(Clock(i), new(x + 340, y + i * 90 + 10, 50, 24)), T($"{i % 5}", new(x + 360, y + i * 90 + 50, 24, 24))]));

    /// <summary>Bottom-anchored like a chat: only the newest messages lie inside the window, older ones far above it.</summary>
    static IEnumerable<ElementNode> Messages(int count, int x, int bottom) => Enumerable.Range(0, count).Select(i =>
    {
        int y = bottom - (count - i) * 80;
        return N("group", "", new(x, y, 900, 76),
            kids: [T(Msg(i), new(x + 20, y + 8, 800, 40)), T(Clock(i), new(x + 820, y + 50, 60, 20)), B("React", new(x + 860, y + 8, 32, 32))]);
    });

    /// <summary>Qt chat at 125%: no offscreen flags at all, ~3k nodes, almost all outside the window.</summary>
    static Fixture QtChat()
    {
        var w = Win(1, "qtchat", "Chat", "Qt5QWindowIcon", new(100, 100, 1500, 1125), WindowFlags.Foreground);
        return Make("qt-chat", w, N("window", "Chat", w.Bounds, kids:
        [
            N("pane", "", new(100, 100, 500, 1125), kids:
            [
                N("edit", "Search", new(110, 140, 400, 40), Field), B("Menu", new(520, 140, 40, 40)),
                N("list", "Chats", new(100, 230, 500, 995), kids: Chats(100, 108, 230)),
            ]),
            N("group", "Contact 0", new(600, 100, 1000, 80), kids:
            [
                T("Contact 0", new(620, 110, 300, 30)), T("last seen recently", new(620, 140, 300, 24)),
                B("Search", new(1450, 120, 40, 40)), B("Call", new(1500, 120, 40, 40)), B("More", new(1550, 120, 40, 40)),
            ]),
            N("list", "Messages", new(600, 180, 1000, 905), kids: Messages(620, 620, 1085)),
            N("edit", "Write a message…", new(640, 1100, 800, 50), Field | ElementFlags.Focused),
            B("Attach", new(600, 1100, 40, 40)), B("Emoji", new(1450, 1100, 40, 40)), B("Send", new(1500, 1100, 40, 40)),
        ]));
    }

    /// <summary>Electron while its renderer tree is still being built: deep anonymous wrappers, zero rects, few names.</summary>
    static Fixture ElectronPartial()
    {
        var w = Win(2, "electronapp", "Workspace", "Chrome_WidgetWin_1", new(200, 150, 1280, 800));
        ElementNode chain = N("group", kids: [B("New message", default), B("Settings", default), N("link", "Help", default, ElementFlags.CanInvoke)]);
        for (int i = 0; i < 12; i++) chain = N("group", kids: [chain]);
        return Make("electron-partial", w, N("window", "Workspace", w.Bounds, kids:
        [
            N("pane", "", w.Bounds, cls: "Chrome_RenderWidgetHostHWND", kids:
            [
                N("doc", "Workspace", new(200, 180, 1280, 770), ElementFlags.ReadOnly,
                    kids: [chain, .. Enumerable.Range(0, 40).Select(_ => N("group"))]),
            ]),
        ]));
    }

    /// <summary>
    /// Firefox while covered: every element below the root flagged offscreen, so a default observe shows almost nothing;
    /// a background tab's document stacked in the same cell as the active one; a closed context popup left in the tree
    /// with empty rects; empty rects inside the documents. Over 100 nodes, as real pages are, so Agent.Observe takes its
    /// covered-window path. Geometry cannot tell any of this apart from the visible page (finding C1).
    /// </summary>
    static Fixture FirefoxCovered()
    {
        var w = Win(3, "firefox", "Example Domain — Browser", "MozillaWindowClass", new(0, 0, 1400, 1000));
        var cell = new Rect(0, 90, 1400, 910);
        IEnumerable<ElementNode> Page(string title, int count) => Enumerable.Range(0, count).Select(i => (i % 4) switch
        {
            0 => N("header", $"{title} section {i}", new(40, 100 + i * 30, 800, 28), Off),
            1 => N("link", $"{title} link {i}", new(40, 100 + i * 30, 300, 24), Off | ElementFlags.CanInvoke),
            2 => T($"{title} paragraph {i}: synthetic filler text for a covered page", i % 8 == 2 ? default : new(40, 100 + i * 30, 1200, 24), Off),
            _ => B($"{title} action {i}", new(40, 100 + i * 30, 120, 28), Off),
        });
        string[] menu = ["Back", "Forward", "Reload", "Bookmark Page", "Save Page As…", "Select All", "View Page Source", "Inspect", "Take Screenshot", "Translate"];
        return Make("firefox-covered", w, N("window", w.Title, w.Bounds, kids:
        [
            N("toolbar", "Navigation", new(0, 40, 1400, 50), Off, kids:
            [
                B("Back", new(8, 48, 32, 32), Off), B("Forward", new(44, 48, 32, 32), Off), B("Reload", new(80, 48, 32, 32), Off),
                N("edit", "Search or enter address", new(130, 48, 900, 32), Field | Off, value: "https://example.com/"),
            ]),
            N("tab", "Tabs", new(0, 0, 1400, 40), Off, kids:
                new[] { "Example Domain", "Background Page", "Another Page" }.Select((t, i) => N("tabitem", t, new(i * 240, 0, 240, 40),
                    Off | ElementFlags.CanSelect | (i == 0 ? ElementFlags.Selected : 0), kids: [B("Close tab", new(i * 240 + 210, 8, 24, 24), Off)]))),
            N("pane", "", cell, Off, kids:
            [
                N("doc", "Example Domain", cell, Off | ElementFlags.ReadOnly, kids: Page("Example", 60)),
                N("doc", "Background Page", cell, Off | ElementFlags.ReadOnly, kids: Page("Background", 80)),
            ]),
            N("menu", "Context", default, Off, kids: menu.Select(m => N("menuitem", m, default, Off | ElementFlags.CanInvoke))),
        ]));
    }

    /// <summary>Win32 iconic window: bounds at -32000, children laid out at the restored size around that corner.</summary>
    static Fixture MinimizedWin32()
    {
        var w = Win(4, "win32app", "Untitled - Editor", "Win32AppClass", MinRect, WindowFlags.Minimized);
        string[] menus = ["File", "Edit", "Format", "View", "Help"];
        return Make("minimized-win32", w, N("window", w.Title, new(-32000, -32000, 960, 640), kids:
        [
            N("titlebar", "", new(-32000, -32000, 960, 31), kids:
                [B("Minimize", new(-31862, -32000, 46, 31)), B("Maximize", new(-31816, -32000, 46, 31)), B("Close", new(-31770, -32000, 46, 31))]),
            N("menubar", "Application", new(-31992, -31969, 944, 20), kids:
                menus.Select((m, i) => N("menuitem", m, new(-31992 + i * 50, -31969, 48, 20), ElementFlags.CanExpand | ElementFlags.Collapsed))),
            N("doc", "Text editor", new(-31992, -31949, 944, 560), Field, value: "draft line one\ndraft line two"),
            N("status", "", new(-31992, -31389, 944, 22), kids: [T("Ln 1, Col 1", new(-31700, -31389, 100, 22)), T("UTF-8", new(-31500, -31389, 60, 22))]),
        ])) with { Restored = new(300, 200, 960, 640) };
    }

    /// <summary>Qt iconic window: the window rect says -32000, its elements still report the restored position (C2).</summary>
    static Fixture MinimizedQt()
    {
        var w = Win(5, "qtchat", "Chat", "Qt5QWindowIcon", MinRect, WindowFlags.Minimized);
        return Make("minimized-qt", w, N("window", "Chat", new(100, 100, 1500, 1125), kids:
        [
            N("pane", "", new(100, 100, 500, 1125), kids:
                [N("edit", "Search", new(110, 140, 400, 40), Field), N("list", "Chats", new(100, 230, 500, 995), kids: Chats(20, 108, 230))]),
            N("list", "Messages", new(600, 180, 1000, 905), kids: Messages(30, 620, 1085)),
            N("edit", "Write a message…", new(640, 1100, 800, 50), Field),
            B("Send", new(1500, 1100, 40, 40)),
        ])) with { Restored = new(100, 100, 1500, 1125) };
    }

    /// <summary>Monitor of the maximized fixture: 1920x1080, taskbar at the bottom.</summary>
    public static readonly MonitorInfo[] OneMonitor = [new(1, new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), 96, true)];

    /// <summary>The normal (pre-maximize) rect GetWindowPlacement reports for the maximized fixture.</summary>
    public static readonly Rect MaximizedNormal = new(400, 200, 1000, 700);

    /// <summary>
    /// Qt window minimized from maximized: its content stays laid out at the work area, while the placement's normal
    /// rect is the smaller pre-maximize one (WPF_RESTORETOMAXIMIZED). The input and Send lie outside that rect.
    /// </summary>
    static Fixture MinimizedQtMaximized()
    {
        var w = Win(13, "qtchat", "Chat", "Qt5QWindowIcon", MinRect, WindowFlags.Minimized);
        return Make("minimized-qt-maximized", w, N("window", "Chat", new(0, 0, 1920, 1040), kids:
        [
            N("pane", "", new(0, 0, 500, 1040), kids:
                [N("edit", "Search", new(10, 40, 400, 40), Field), N("list", "Chats", new(0, 130, 500, 910), kids: Chats(10, 8, 130))]),
            N("list", "Messages", new(500, 80, 1420, 880), kids: Messages(12, 520, 960)),
            N("edit", "Write a message…", new(540, 975, 1300, 50), Field),
            B("Send", new(1860, 980, 40, 40)),
        ])) with { Restored = QuietRead.Restored(MaximizedNormal, toMaximized: true, OneMonitor) };
    }

    /// <summary>Chromium iconic window: elements collapse to the screen origin, some with zero size (C2).</summary>
    static Fixture MinimizedChromium()
    {
        var w = Win(6, "chromiumapp", "Dashboard", "Chrome_WidgetWin_1", MinRect, WindowFlags.Minimized);
        string[] tools = ["Refresh", "Filter", "Export", "Share"];
        return Make("minimized-chromium", w, N("window", "Dashboard", new(0, 0, 1280, 800), kids:
        [
            N("pane", "", default, cls: "Chrome_RenderWidgetHostHWND", kids:
            [
                N("toolbar", "Dashboard tools", default, kids: tools.Select(t => B(t, default))),
                N("doc", "Dashboard", new(0, 0, 1280, 800), ElementFlags.ReadOnly, kids:
                    Enumerable.Range(0, 24).Select(i => i % 2 == 0 ? B($"Widget {i}", new(0, 0, 200, 120)) : T($"Metric {i}: 0.{i}", new(0, 0, 200, 24)))),
            ]),
        ])) with { Restored = new(200, 150, 1280, 800) };
    }

    /// <summary>Minimized UWP: the frame survives, the suspended CoreWindow exposes nothing.</summary>
    static Fixture UwpMinimized()
    {
        var w = Win(7, "uwpapp", "Converter", "ApplicationFrameWindow", MinRect, WindowFlags.Minimized);
        return Make("uwp-minimized", w, N("window", "Converter", MinRect, kids:
        [
            N("titlebar", "Converter", MinRect, kids: [B("Minimize", MinRect), B("Maximize", MinRect), B("Close", MinRect)]),
            N("pane", "Converter", MinRect, cls: "Windows.UI.Core.CoreWindow"),
        ])) with { Suspended = true };
    }

    /// <summary>Qt window hidden to the tray: addressable, but the root has no children (C3).</summary>
    static Fixture QtHidden()
    {
        var w = Win(8, "qtchat", "Chat", "Qt5QWindowIcon", new(100, 100, 1500, 1125));
        return Make("qt-hidden", w, N("window", "Chat", w.Bounds));
    }

    /// <summary>Electron IDE, maximized and in front, ~3k nodes; Chromium flags scrolled-out rows offscreen.</summary>
    static Fixture Ide3k()
    {
        var w = Win(9, "ide", "Program.cs - sample - Editor", "Chrome_WidgetWin_1", new(0, 0, 1600, 1000), WindowFlags.Foreground | WindowFlags.Maximized);
        ElementFlags Vis(int y, int bottom) => y < bottom ? ElementFlags.None : Off;
        string[] menus = ["File", "Edit", "Selection", "View", "Go", "Run", "Terminal", "Window", "Help"];
        string[] activity = ["Explorer", "Search", "Source Control", "Run and Debug", "Extensions", "Accounts"];
        return Make("ide-3k", w, N("window", w.Title, w.Bounds, kids:
        [
            N("menubar", "Application menu", new(0, 0, 600, 30), kids:
                menus.Select((m, i) => N("menuitem", m, new(i * 60, 0, 58, 30), ElementFlags.CanExpand | ElementFlags.Collapsed))),
            N("toolbar", "Activity bar", new(0, 30, 48, 940), kids:
                activity.Select((a, i) => B(a, new(0, 30 + i * 48, 48, 48), i == 0 ? ElementFlags.Selected : 0))),
            N("tree", "Files Explorer", new(48, 60, 300, 910), kids: Enumerable.Range(0, 360).Select(i =>
            {
                int y = 60 + i * 22;
                bool folder = i % 9 == 0;
                var name = folder ? $"folder{i / 9}" : $"File{i}.cs";
                return N("treeitem", name, new(48, y, 300, 22), Vis(y, 970) | ElementFlags.CanSelect |
                    (folder ? ElementFlags.CanExpand | (i % 18 == 0 ? ElementFlags.Expanded : ElementFlags.Collapsed) : 0), kids: [T(name, new(70, y, 200, 22), Vis(y, 970))]);
            })),
            N("tab", "Editor tabs", new(348, 30, 1252, 35), kids: Enumerable.Range(0, 12).Select(i =>
                N("tabitem", $"File{i}.cs", new(348 + i * 150, 30, 150, 35), Vis(348 + i * 150, 1600) | ElementFlags.CanSelect | (i == 0 ? ElementFlags.Selected : 0),
                    kids: [B("Close", new(348 + i * 150 + 120, 36, 22, 22), Vis(348 + i * 150, 1600))]))),
            N("edit", "Editor content", new(348, 65, 1252, 680), Field | ElementFlags.Focused, value: "namespace Sample;", kids:
            [
                N("group", "", new(348, 65, 1252, 680), kids: Enumerable.Range(0, 1300).Select(i =>
                    T(i % 5 == 0 ? $"// step {i}: synthetic comment line" : $"    var value{i} = Compute(value{i - 1}, {i % 17});",
                        new(400, 65 + i * 19, 1100, 19), Vis(65 + i * 19, 745)))),
            ]),
            N("list", "Problems", new(348, 745, 1252, 225), kids: Enumerable.Range(0, 230).Select(i =>
            {
                int y = 770 + i * 22;
                var f = Vis(y, 970);
                return N("item", $"Warning: unused variable value{i}", new(348, y, 1252, 22), f | ElementFlags.CanSelect,
                    kids: [T($"unused variable value{i}", new(380, y, 600, 22), f), T($"File{i % 40}.cs", new(1000, y, 200, 22), f), T($"Ln {i * 3 + 1}", new(1220, y, 80, 22), f)]);
            })),
            N("status", "Status bar", new(0, 975, 1600, 25), kids: new[]
                { "main", "Sync", "0 errors", "230 warnings", "Ln 1, Col 1", "Spaces: 4", "UTF-8", "CRLF", "C#", "Layout", "Notifications", "Live Share", "Copilot", "Feedback" }
                .Select((s, i) => B(s, new(i * 110, 975, 108, 25)))),
        ]));
    }

    /// <summary>Canvas app: a few tool buttons around one big surface UI Automation cannot see into.</summary>
    static Fixture CanvasSparse()
    {
        var w = Win(10, "canvasapp", "Sketch - Canvas", "CanvasHostClass", new(50, 50, 1600, 1000), WindowFlags.Foreground);
        string[] tools = ["Brush", "Eraser", "Fill", "Shapes", "Text", "Zoom in", "Zoom out", "Undo"];
        return Make("canvas-sparse", w, N("window", w.Title, w.Bounds, kids:
        [
            N("toolbar", "Tools", new(50, 80, 1600, 40), kids: tools.Select((t, i) => B(t, new(60 + i * 44, 84, 40, 32)))),
            N("pane", "", new(50, 120, 1600, 900), cls: "CanvasSurface"),
            N("status", "", new(50, 1020, 1600, 30), kids: [T("1600 x 1000 px", new(60, 1022, 200, 26)), T("100%", new(1500, 1022, 60, 26))]),
        ]));
    }

    /// <summary>Terminal: a handful of tabs and one text area whose value is a long synthetic buffer.</summary>
    static Fixture Terminal()
    {
        var w = Win(11, "terminal", "Shell", "CASCADIA_HOSTING_WINDOW_CLASS", new(300, 200, 1200, 700));
        var buffer = string.Join('\n', Enumerable.Range(0, 120).Select(i => $"PS D:\\sample> build step {i} ... ok ({i % 7} warnings)"));
        string[] tabs = ["Shell", "Command Prompt", "Linux"];
        return Make("terminal", w, N("window", "Shell", w.Bounds, kids:
        [
            N("tab", "", new(300, 200, 1200, 40), kids: tabs.Select((t, i) => N("tabitem", t, new(300 + i * 200, 200, 200, 40),
                ElementFlags.CanSelect | (i == 0 ? ElementFlags.Selected : 0), kids: [B("Close tab", new(470 + i * 200, 208, 24, 24))]))),
            B("New tab", new(910, 200, 40, 40)), B("Open a new tab dropdown", new(950, 200, 40, 40)),
            N("pane", "", new(300, 240, 1200, 660), kids:
                [N("doc", "Shell", new(300, 240, 1200, 660), ElementFlags.ReadOnly | ElementFlags.Focused | ElementFlags.Focusable, value: buffer, cls: "TermControl")]),
        ]));
    }

    /// <summary>
    /// Electron chat (Discord-shaped), maximized and in front: server rail, channel list whose rows each carry the same
    /// hover-revealed buttons (still in the accessibility tree, only transparent), bottom-anchored messages with an
    /// author button, a timestamp link and the same per-message action buttons, member list. The repeated per-item
    /// buttons are what P3.T8's template collapse targets.
    /// </summary>
    static Fixture ElectronChat()
    {
        var w = Win(13, "electronchat", "#general | Sample Server - Chat", "Chrome_WidgetWin_1", new(0, 0, 1600, 1000),
            WindowFlags.Foreground | WindowFlags.Maximized);
        IEnumerable<ElementNode> Servers() => Enumerable.Range(0, 30).Select(i =>
            N("treeitem", i == 0 ? "Direct Messages" : $"Server {i}", new(0, 30 + i * 56, 72, 56), ElementFlags.CanSelect | (i == 1 ? ElementFlags.Selected : 0)));
        IEnumerable<ElementNode> Channels() => Enumerable.Range(0, 40).Select(i =>
        {
            int y = 110 + i * 34;
            return N("item", $"channel-{i} (text channel)", new(72, y, 240, 34), ElementFlags.CanSelect | (i == 0 ? ElementFlags.Selected : 0),
                kids: [N("link", $"channel-{i}", new(80, y, 150, 34), Click), B("Create Invite", new(260, y + 8, 20, 20)), B("Edit Channel", new(285, y + 8, 20, 20))]);
        });
        IEnumerable<ElementNode> Posts() => Enumerable.Range(0, 200).Select(i =>
        {
            int y = 880 - (200 - i) * 88;
            var author = $"User {i % 6}";
            return N("item", $"{author}, {Msg(i)}, {Clock(i)}", new(312, y, 1000, 86), kids:
            [
                B(author, new(380, y + 4, 120, 20)), N("link", $"Today at {Clock(i)}", new(510, y + 4, 100, 20), Click),
                T(Msg(i), new(380, y + 28, 900, 40)),
                N("group", "Message Actions", new(1180, y - 16, 120, 32), kids:
                    [B("Add Reaction", new(1184, y - 12, 24, 24)), B("Reply", new(1212, y - 12, 24, 24)), B("Forward", new(1240, y - 12, 24, 24)), B("More", new(1268, y - 12, 24, 24))]),
            ]);
        });
        IEnumerable<ElementNode> Members() => Enumerable.Range(0, 40).Select(i =>
            N("item", $"Member {i}", new(1360, 60 + i * 44, 240, 44), ElementFlags.CanSelect, kids: [T($"Member {i}", new(1410, 70 + i * 44, 150, 24))]));
        string[] tools = ["Threads", "Notification Settings", "Pinned Messages", "Show Member List"];
        return Make("electron-chat", w, N("window", w.Title, w.Bounds, kids:
        [
            N("pane", "", w.Bounds, cls: "Chrome_RenderWidgetHostHWND", kids:
            [
                N("doc", "Chat", new(0, 30, 1600, 970), ElementFlags.ReadOnly, kids:
                [
                    N("tree", "Servers sidebar", new(0, 30, 72, 970), kids: Servers()),
                    N("list", "Channels", new(72, 110, 240, 830), kids: Channels()),
                    N("group", "User area", new(72, 940, 240, 60), kids: [B("Mute", new(220, 950, 28, 28)), B("Deafen", new(250, 950, 28, 28)), B("User Settings", new(280, 950, 28, 28))]),
                    N("toolbar", "", new(312, 30, 1288, 30), kids:
                        [.. tools.Select((t, i) => B(t, new(1000 + i * 32, 34, 28, 24))), N("edit", "Search", new(1140, 34, 200, 24), Field), B("Inbox", new(1350, 34, 28, 24))]),
                    N("list", "Messages in general", new(312, 60, 1048, 820), kids: Posts()),
                    N("edit", "Message #general", new(330, 900, 1000, 44), Field | ElementFlags.Focused),
                    B("Upload a File", new(335, 908, 28, 28)), B("Select emoji", new(1290, 908, 28, 28)),
                    N("list", "Members", new(1360, 60, 240, 940), kids: Members()),
                ]),
            ]),
        ]));
    }

    /// <summary>Owner-drawn Win32 dialog: anonymous custom panels with no patterns, buttons known only by control id.</summary>
    static Fixture OwnerDrawn()
    {
        var w = Win(12, "legacyapp", "Settings", "#32770", new(400, 300, 640, 480), kind: "dialog");
        return Make("owner-drawn", w, N("window", "Settings", w.Bounds, kids:
        [
            T("Choose an option", new(420, 340, 600, 24)),
            N("pane", "", new(420, 370, 600, 340), cls: "OwnerDrawPanel", kids:
            [
                .. Enumerable.Range(0, 36).Select(i => N("custom", "", new(420 + i % 6 * 100, 370 + i / 6 * 50, 96, 46))),
                .. Enumerable.Range(0, 6).Select(i => N("button", "", new(420 + i * 100, 680, 96, 26), ElementFlags.CanInvoke, aid: $"{1001 + i}")),
            ]),
            B("OK", new(820, 740, 90, 28)), B("Cancel", new(920, 740, 90, 28)),
        ]));
    }
}
