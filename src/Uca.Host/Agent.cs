using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Uca.Core;
using Uca.Windows;
using UiaEntry = Uca.Core.ElementRegistry<Interop.UIAutomationClient.IUIAutomationElement>.Entry;

namespace Uca.Host;

/// <summary>
/// Per-MCP-connection state: what this Claude session has already seen. The client runs read-only tools in parallel,
/// so everything here may be touched by several calls at once (acts and plans are serialized by the agent's lease).
/// </summary>
public sealed class Session
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..6];
    public Dictionary<long, WindowInfo>? Seen;
    public long SeenFg;
    public nint LastWindow;
    /// <summary>The window LastWindow belongs to (a dialog's owner): what untargeted calls mean once the dialog closed.</summary>
    public nint LastOwner;
    public Dictionary<string, TabInfo>? SeenTabs;
    /// <summary>Guards the Seen/SeenFg/SeenTabs swap: two parallel calls must not both report the same news.</summary>
    public readonly Lock DeltaLock = new();
    /// <summary>What this session last saw per window / tab: baseline for the diffs that actions report.</summary>
    public readonly ConcurrentDictionary<nint, Dictionary<int, string>> WinLines = new();
    public readonly ConcurrentDictionary<int, (string Url, Dictionary<int, string> Lines)> TabLines = new();
    /// <summary>A window's last observe that showed content: what to answer with while it hides it (covered Firefox).
    /// Kept with the process id: a reused handle must not show another app's lines.</summary>
    public readonly ConcurrentDictionary<nint, (long Tick, int Pid, string Lines)> LastSeen = new();
    public nint LastActWindow;
    /// <summary>The ChangeTracker sequence this session's Δ has reported up to, and the virtual desktop it last saw.</summary>
    public long ChangeCursor;
    public int SeenDesk;
    /// <summary>When the last desktop action finished (Environment.TickCount64): its effects settle from there.</summary>
    public long ActedAt;
    /// <summary>The element id (in LastActWindow) the last action was on; 0 for none.</summary>
    public int LastActElement;
    /// <summary>The acted window's element events were streaming before the action: its effects get the fixed wait.</summary>
    public bool SettlePlain;
    public bool ExpectNav;
    /// <summary>The model's think time between this session's calls (journaled as gap_ms).</summary>
    public readonly GapMeter Gaps = new();
    LastRunInfo? _lastRun;
    /// <summary>The last plan that ran clean, with what its ref steps resolved to (for workflow save fromLastRun).</summary>
    public LastRunInfo? LastRun
    {
        get => Volatile.Read(ref _lastRun);
        set => Volatile.Write(ref _lastRun, value);
    }
    static readonly AsyncLocal<StrongBox<bool>?> CallSecret = new();
    /// <summary>
    /// Set when the current call types into a password field: its text never reaches the journal. Each tool call has
    /// its own flag (started by <see cref="BeginCall"/>), so a parallel call cannot clear it.
    /// </summary>
    public bool Secret
    {
        get => CallSecret.Value?.Value ?? false;
        set { if (CallSecret.Value is { } box) box.Value = value; }
    }
    /// <summary>Gives the tool call running in this async flow its own <see cref="Secret"/> flag.</summary>
    public static void BeginCall() => CallSecret.Value = new StrongBox<bool>(false);
    public int LastActTab;
    /// <summary>Text field picked without moving the real focus: type/key with no target go there.</summary>
    public (nint Hwnd, int Id) Field;
    /// <summary>
    /// Windows whose element refs this connection has been shown. Element numbers start over when UCA restarts, so an
    /// eN of any other window is from before the restart and may now name a different element.
    /// </summary>
    public readonly ConcurrentDictionary<nint, byte> RefWindows = new();
    /// <summary>Content-script instance per tab when this session last read it: eN of an older page are stale.</summary>
    public readonly ConcurrentDictionary<int, string> TabDocs = new();
}

/// <summary>
/// A plan's steps and, by JSON pointer, the window/element each step with a session ref acted on (P1.T11); Unpinned:
/// the pointers of confirmed steps with no window of their own to check a title on.
/// </summary>
public sealed record LastRunInfo(JsonElement Steps, IReadOnlyDictionary<string, Locator> Located, IReadOnlyList<string> Unpinned);

/// <summary>A resolved action target: window, optional element, optional screen point.</summary>
public sealed record Target(nint Hwnd, WindowInfo? Window, UiaEntry? Element, (int X, int Y)? Point, string Label)
{
    /// <summary>The element the ref or query picked, when typing goes to a field inside it (Element is that field).</summary>
    public UiaEntry? Picked { get; init; }
    /// <summary>What UI Automation reports under Point (names a click by coordinates for the risk check).</summary>
    public ElementNode? AtPoint { get; init; }
    /// <summary>OCR text at Point (c7.oN targets): also judged by the risk check.</summary>
    public string? PointText { get; init; }
    /// <summary>The OCR ref (eN) Point was read for: after a confirmation it is read once more right before acting.</summary>
    public int? OcrId { get; init; }
    /// <summary>launch: what will start, resolved once so the gate judges what the burst runs.</summary>
    public LaunchPlan? Launch { get; init; }
    /// <summary>Display-configuration version Point was computed under: checked again right before the click.</summary>
    public int? Display { get; init; }
    /// <summary>The window Point lies in and that window's rect then: right before the click Point follows it if it moved.</summary>
    public (nint Hwnd, Rect Bounds)? Anchor { get; init; }
}

/// <summary>Wires the backends together; one instance per daemon, shared by all sessions.</summary>
public sealed partial class Agent : IDisposable
{
    const string CoveredBrowserNote = "(the covered browser hides its content from UI Automation; read pages via tab refs: observe {tabs:true})\n";

    /// <summary>Text paging stops here: each page reads offset + its size through COM or the extension.</summary>
    const int MaxTextOffset = 10_000_000;

    public WindowService Windows { get; } = new();
    public UiaService Uia { get; } = new();
    public CaptureService Capture { get; } = new();
    public DesktopState State { get; } = new();
    public PhysicalInputMonitor Monitor { get; } = new();
    public InputService Input { get; }
    public UiThread Ui { get; }
    public Journal Journal { get; }
    public PolicyStore Policy { get; }
    /// <summary>What the current burst changed outside UCA, on disk so a crash can be undone (see RecoverBurst).</summary>
    public BurstRecord Burst { get; }
    readonly string? _burstFile;
    readonly SemaphoreSlim _lease = new(1, 1);

    /// <param name="burstOnDisk">False outside the daemon: burst.txt is the daemon's, a second writer would overwrite it.</param>
    public Agent(string dataDir, bool burstOnDisk = true)
    {
        _burstFile = burstOnDisk ? Path.Combine(dataDir, "burst.txt") : null;
        Burst = new BurstRecord(_burstFile);
        Input = new InputService(Monitor) { Burst = Burst };
        Windows.Persist(Path.Combine(dataDir, "window-ids.json"));
        Browser.Persist(Path.Combine(dataDir, "tab-next.txt"));
        Journal = new Journal(Path.Combine(dataDir, "journal"));
        Ui = new UiThread(Monitor, dataDir, Journal.Directory);
        Input.Heartbeat = Ui.ShieldHeartbeat; // every input step of a burst extends its shield (up to the hard cap)
        Input.NameWindow = h => Windows.Describe(h) is { } w ? $"{w.Id} {w.App}" : "another window";
        Uia.RestoredBounds = Windows.RestoredBounds;
        Ui.WinEvent += State.OnWinEvent;
        Ui.WinEvent += RecordChange; // P2.T6: changes between snapshots (a dialog that flashed)
        // Monitor plugged, resolution changed (WM_DISPLAYCHANGE): points from earlier captures no longer map to the screen.
        Ui.DisplayChanged += Windows.Displays.Invalidate;
        Ui.WindowDestroyed += Uia.Forget; // per-window caches must not outlive the handle value
        Ui.FocusStolen += OnFocusStolen;
        Uia.ProcessName = pid => Windows.ProcessInfo(pid).Name;
        Uia.Budget.Settings = PollSettings.Load(Path.Combine(dataDir, "poll.json"));
        Windows.Activated += NoteActivation;
        Ui.IsElevatedPid = pid => Windows.ProcessInfo(pid).Elevated;
        Ui.WindowDestroyed += h => _ocr.TryRemove(h, out _); // and the OCR text read from it leaves memory
        Browser.Changed += State.Bump;
        Ui.Start();
        if (Ui.SetupError is { } err) Host.Log.Write("ui thread: " + err);
        if (Ui.QosState is { } qos) Host.Log.Write(qos);
        Host.Log.Write(Ui.HookThread == "ui" ? "input hooks on the UI thread (UCA_HOOKTHREAD=0)" : "input hooks on their own thread");
        if (UiaService.AutoSetFocusOff) Host.Log.Write("UI Automation AutoSetFocus off (UCA_AUTOSETFOCUS=0, S22 trial)");
        Policy = new PolicyStore(Ui, Journal);
        Policy.Start();
        // Prewarm the Start-menu list off every burst and gate: enumerating shell:AppsFolder can take seconds.
        ThreadPool.QueueUserWorkItem(_ => Windows.InstalledApps());
    }

    public void Dispose()
    {
        StopSampler();
        ReleaseBurst(Burst.State, notify: false); // a session may still be mid-burst while the daemon shuts down
        Policy.Dispose();
        Ui.Dispose();
        Journal.Dispose();
    }

    // ---- observe -----------------------------------------------------------------------------------------------

    /// <param name="pageTab">Set when the window hides its content but the extension can read its active tab.</param>
    public string Observe(Session s, JsonElement a, out string? pageTab)
    {
        pageTab = null;
        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder();
        var target = A.Str(a, "target");
        var winSel = A.Obj(a, "window") is { } w ? WindowSelector.FromJson(w) : null;
        var query = A.Obj(a, "query") is { } q ? Selector.FromJson(q) : null;
        bool bounds = A.Bool(a, "bounds");
        int max = Math.Clamp(A.Int(a, "max") ?? 150, 1, 2000);
        var ocrLog = new Dictionary<string, object?>(); // counts only: OCR text is never journaled

        if (target is null or "desktop" && winSel is null && query is null)
        {
            // all:true also lists windows hidden to the tray, including app windows never seen visible (an app started
            // straight to the tray). Internal for now: the schema entry waits for the tool-text owner.
            bool all = A.Bool(a, "all");
            var list = Windows.List(hidden: all, unseen: all);
            long listMs = sw.ElapsedMilliseconds;
            sb.Append(Format.Monitors(Windows.Displays.Current().Monitors));
            foreach (var win in list) sb.Append(Format.Window(win)).Append('\n');
            if (list.Count == 0) sb.Append("no windows\n");
            Delta(s); // the list itself is the news
            Log(s, "observe", "desktop", sw, extra: ObserveStats("desktop", listMs, list.Count));
            return sb.ToString();
        }

        if (target == "system" && winSel is null && query is null)
        {
            // The taskbar and the tray icons on show, read-only (P3.T11): nothing is opened, no refs are given.
            var (items, bars) = Uia.TaskbarItems();
            long readMs = sw.ElapsedMilliseconds;
            var text = SystemUi.Render(items, bars);
            int nl = text.IndexOf('\n') + 1;
            sb.Append(text, 0, nl).Append(Format.Untrusted("ui", text[nl..]));
            Log(s, "observe", "system", sw, extra: ObserveStats("system", readMs, items.Count));
            return sb.ToString();
        }

        var (hwnd, elemId) = ResolveScope(s, target, winSel);
        var info = Windows.Describe(hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, "window closed");
        NoteWindow(info);
        s.RefWindows.TryAdd(hwnd, 0);
        // What the read cost the app (snapshot_ms is UI Automation time, i.e. work on the app's UI thread).
        string strategy;
        long snapMs;
        int? nodes = null;
        sb.Append(Format.Window(info)).Append('\n');
        if (info.Has(WindowFlags.Elevated))
            throw new UcaException(ErrorCodes.ElevatedTarget, $"{info.Id} runs as administrator; UCA cannot read or control it");
        if (info.Has(WindowFlags.OtherDesktop)) sb.Append(VirtualDesktops.ReadNote(info.ClassName));
        if (info.Has(WindowFlags.Hidden))
        {
            var (read, hiddenNote) = TrayWindows.ReadPlan(info.ClassName, info.App);
            sb.Append(hiddenNote);
            if (!read)
            {
                sb.Append(Delta(s));
                Log(s, "observe", info.Id, sw);
                return sb.ToString();
            }
        }

        if (query is not null)
        {
            var t0 = sw.ElapsedMilliseconds;
            var hits = Uia.Find(hwnd, query, elemId, limit: max);
            (strategy, snapMs, nodes) = ("query", sw.ElapsedMilliseconds - t0, hits.Count);
            if (hits.Count == 0) sb.Append("no match for ").Append(query).Append('\n');
            else sb.Append(Format.Untrusted("ui", string.Concat(hits.Select(h => Format.ElementLine(h, bounds) + "\n"))));
        }
        else if (elemId is int eid && A.Bool(a, "text"))
        {
            var t0 = sw.ElapsedMilliseconds;
            var e = Uia.Resolve(hwnd, eid);
            sb.Append(Format.ElementLine(e.Node)).Append('\n');
            if (e.Node.Has(ElementFlags.Password)) sb.Append("(password field: its text is never read)\n");
            else
            {
                // Read one char past the page, so the footer knows whether more follows.
                int offset = Math.Clamp(A.Int(a, "offset") ?? 0, 0, MaxTextOffset), take = Math.Clamp(A.Int(a, "max") ?? 6000, 100, Format.TreeChars);
                sb.Append(Format.TextPage(Uia.ReadText(e, offset + take + 1), offset, take));
            }
            (strategy, snapMs) = ("text", sw.ElapsedMilliseconds - t0);
        }
        else if (A.Bool(a, "text") && elemId is null)
        {
            // The window's visible text, no element tree: the cheap way to re-read a chat or a page without the extension.
            // Read where it is, like the tree below: never brought in front.
            var t0 = sw.ElapsedMilliseconds;
            var read = QuietRead.Read(info, new UiaQuietReader(this, hwnd, info));
            var text = read.Root is null ? "" : Format.VisibleText(read.Root, new TreeOptions(Viewport: read.Viewport), n => Uia.ReadVisibleText(hwnd, n.Id, Format.TreeChars));
            (strategy, snapMs, nodes) = ("text", sw.ElapsedMilliseconds - t0, read.Root is null ? null : UiaService.Count(read.Root));
            if (read.Root is null) sb.Append(read.Note);
            else if (text.Length == 0)
                // Covered Firefox flags all content offscreen: the tree path answers honestly or points to the tab refs.
                sb.Append(UiaService.Count(read.Root) <= 100 || info.Has(WindowFlags.Foreground)
                        ? info.Has(WindowFlags.Hidden) ? "(no readable text)\n" : "(no readable text: try capture with ocr)\n"
                    : Browser.Tabs().Any(t => t.Browser == info.App) ? CoveredBrowserNote
                    : "(content hidden while the window is covered: observe without text)\n");
            else sb.Append(read.Note).Append(Format.TextPage(text, A.Int(a, "offset") ?? 0, Math.Clamp(A.Int(a, "max") ?? Format.TreeChars, 100, Format.TreeChars)));
        }
        else if (elemId is not null)
        {
            if (A.Bool(a, "changes"))
                throw new UcaException(ErrorCodes.BadArgs, "changes compares a whole window: target w9, not an element");
            var t0 = sw.ElapsedMilliseconds;
            var root = Uia.Snapshot(hwnd, elemId);
            (strategy, snapMs, nodes) = ("subtree", sw.ElapsedMilliseconds - t0, UiaService.Count(root));
            var (text, _, _) = Format.Tree(root, new TreeOptions(A.Bool(a, "full"), max, A.Int(a, "offset") ?? 0, bounds, Viewport: info.Bounds, MaxChars: Format.TreeChars));
            sb.Append(text.Length > 0 ? Format.Untrusted("ui", text) : QuietRead.NoElements(info));
        }
        else
        {
            // changes:true answers with a diff against what this session last saw; with no baseline yet, the full view.
            Dictionary<int, string>? before = null;
            if (A.Bool(a, "changes") && !A.Bool(a, "full")) s.WinLines.TryGetValue(hwnd, out before);
            // Read where it is, never brought in front: covered and minimized windows are answered honestly instead.
            var t0 = sw.ElapsedMilliseconds;
            // The same window read a moment ago with nothing changed since (P2.T7): that read, said to be one.
            long? cachedMs = null;
            QuietReadResult read;
            bool cacheable = !A.Bool(a, "changes") && !A.Bool(a, "full");
            // A browser window whose shown tab the extension reads (P3.T7): its page comes from there (ObserveAsync
            // appends it), so UI Automation reads only the browser's own UI. Not for changes: diffs compare whole reads.
            var cover = A.Bool(a, "full") ? null : BridgeTabOf(info);
            bool chromeOnly = false;
            if (cacheable && _snapshots.Get(hwnd, info.Pid, Changes.Version(hwnd), Ui.Elements.LastSignalIn(hwnd)) is { } hit)
                (read, cachedMs) = (hit.Value, hit.AgeMs);
            else if (cacheable && cover is not null)
            {
                // Not cached: a read without the page must never answer an observe that needs it.
                read = QuietRead.Read(info, new UiaQuietReader(this, hwnd, info, chromeOnly: true));
                chromeOnly = true;
            }
            else read = WholeRead(hwnd, info);
            // The tab matched by its title must be this window's page: the window's address field names its host. Else
            // (another window's tab of the same title, a new tab, no address field found) the window is read whole, as
            // without the extension, and nothing of that tab is shown as its page.
            if (cover is not null && read.Root is not null && !BrowserUia.ShowsTab(read.Root, cover.Url))
            {
                cover = null;
                if (chromeOnly) (read, chromeOnly) = (WholeRead(hwnd, info), false);
            }
            var bridgeTab = cover?.Ref;
            (strategy, snapMs, nodes) = (cachedMs is not null ? "cached" : chromeOnly ? "chrome" : "tree", sw.ElapsedMilliseconds - t0,
                read.Root is null ? null : UiaService.Count(read.Root));
            if (cachedMs is { } age) sb.Append($"(read {age} ms ago; nothing changed in it since)\n");
            // An explicit max asks for that many lines: then only it bounds the view, not the default token budget.
            var opts = new TreeOptions(A.Bool(a, "full"), max, A.Int(a, "offset") ?? 0, bounds, MaxChars: Format.TreeChars,
                TokenBudget: A.Int(a, "max") is null ? TreeOptions.DefaultTokenBudget : 0);
            var tabs = opts.Full ? [] : Browser.Tabs().Where(t => t.Browser == info.App).ToList();
            (long, string)? last = s.LastSeen.TryGetValue(hwnd, out var ls) && ls.Pid == info.Pid ? (Environment.TickCount64 - ls.Tick, ls.Lines) : null;
            var body = QuietRead.Render(info, read, opts, bridge: tabs.Count > 0, last, bridgeTab);
            // The page this window shows, read through the extension in the background (see ObserveAsync).
            if (body.Hidden && read.Root is not null)
                pageTab = tabs.FirstOrDefault(t => t.Active && t.Title.Length > 0 && info.Title.StartsWith(t.Title, StringComparison.Ordinal))?.Ref;
            // Without the page, the read is no baseline: the next diff (every one reads whole trees) would list the
            // page as added. Without one, an action's effects show the acted element's surroundings instead.
            if (chromeOnly) s.WinLines.TryRemove(hwnd, out _);
            else if (read.Root is not null && !opts.Full && !body.Hidden)
            {
                // Hidden content keeps the last real view: as the effects baseline and as "last seen" lines.
                RememberWindow(s, hwnd, read.Root, info);
                // Only Firefox hides its content while covered: other windows' text is never answered from here.
                if (body.Tree.Length > 0 && info.ClassName == "MozillaWindowClass")
                {
                    foreach (var gone in s.LastSeen.Keys.Where(h => !WindowService.Exists(h))) s.LastSeen.TryRemove(gone, out _);
                    s.LastSeen[hwnd] = (Environment.TickCount64, info.Pid, body.Tree);
                }
            }
            // Content hidden right now (covered Firefox, suspended app): the full answer says so; the baseline is kept.
            if (before is not null && !body.Hidden && s.WinLines.TryGetValue(hwnd, out var after))
            {
                var changes = Format.Changes(info.Id, before, after, max) + Delta(s);
                Log(s, "observe", info.Id, sw, extra: ObserveStats(strategy, snapMs, nodes));
                return changes;
            }
            // UIA-blind regions (canvas, RDP, owner-drawn) read by OCR, after the window was remembered: action diffs
            // compare accessibility reads only. Best effort: the accessibility read stands on its own if OCR fails.
            string? ocrNote = null;
            // A cached read already holds the OCR lines fused into it then: read again they would be doubled. A read
            // without the page holds none of its password fields: its pixels are never OCRed.
            if (read.Root is not null && !body.Hidden && cachedMs is null && !chromeOnly)
            {
                try { ocrNote = ObserveOcr(hwnd, info, read.Root, ocrLog); }
                catch (Exception ex) { Host.Log.Error(ex, "observe ocr"); }
                if (ocrLog.GetValueOrDefault("ocr") is int added && added > 0)
                    body = QuietRead.Render(info, read, opts, bridge: tabs.Count > 0, last, bridgeTab);
            }
            sb.Append(body.Text).Append(ocrNote);
            if (bridgeTab is not null) pageTab = bridgeTab; // the header above, the page from the extension below it
            // A terminal's tree is one text area: its visible text as "~term" lines (P3.T6, read-only).
            // conhost exposes a document; Windows Terminal a "text" control (named like the tab): the biggest that has
            // a text pattern is the screen.
            if (read.Root is not null && !body.Hidden && !opts.Full && AppClasses.Classify(info.App, info.ClassName) == AppClass.Console)
                foreach (var area in read.Root.Descendants().Where(n => n.Role is "doc" or "edit" or "text" && !n.Bounds.IsEmpty)
                             .OrderByDescending(n => (long)n.Bounds.W * n.Bounds.H).Take(3))
                    if (Uia.ReadVisibleText(hwnd, area.Id, TerminalTail.MaxChars) is { Length: > 0 } screen)
                    {
                        sb.Append(TerminalTail.Render(screen));
                        break;
                    }
            // A screen-reader-mode app (P1.T12): one note per daemon run if the tree shows it switched. Checked again
            // every 30 min until then (it may switch later); a partial first read does not count as checked.
            if (read.Root is not null && ScreenReaderMode.Watched(info.App)
                && (!_srChecked.TryGetValue(info.App, out var checkedAt) || checkedAt != long.MaxValue && Environment.TickCount64 - checkedAt > 30 * 60_000))
            {
                if (ScreenReaderMode.Note(info.App, read.Root) is { } srNote)
                {
                    sb.Append(srNote);
                    _srChecked[info.App] = long.MaxValue;
                }
                else if (UiaService.Count(read.Root) >= ScreenReaderMode.WholeTreeNodes) _srChecked[info.App] = Environment.TickCount64;
            }
        }
        sb.Append(Delta(s));
        Log(s, "observe", info.Id, sw, extra: ObserveStats(strategy, snapMs, nodes, ocrLog));
        return sb.ToString();
    }

    /// <summary>
    /// The window that an action, query or condition without a target means: the one this session works with, never
    /// whatever has the focus (UCA keeps the user's own window in front). When that window is blocked by a modal
    /// dialog it opened (Save As after Ctrl+S), the dialog: input to the blocked window goes nowhere. Only a session
    /// that has not worked with any window yet falls back to the foreground window. Once that window is gone, the one it
    /// belonged to (a closed dialog's owner); with neither, TARGET_NOT_FOUND: an untargeted close must never hit the
    /// user's own window.
    /// </summary>
    nint SessionWindow(Session s) => SessionWindowOrZero(s) is var h and not 0 ? h
        : throw new UcaException(ErrorCodes.TargetNotFound, "the window this session worked with is gone; name a target (observe lists the windows)");

    /// <summary><see cref="SessionWindow"/>, 0 instead of the error (a condition with no window to check matches nothing).</summary>
    nint SessionWindowOrZero(Session s)
    {
        if (s.LastWindow == 0) return WindowService.Foreground();
        if (Windows.Describe(s.LastWindow) is not { } w)
        {
            if (s.LastOwner == 0 || Windows.Describe(s.LastOwner) is not { } owner) return 0;
            (s.LastWindow, s.LastOwner, w) = (s.LastOwner, 0, owner);
        }
        if (!w.Has(WindowFlags.Disabled)) return s.LastWindow;
        var dialog = Windows.List().FirstOrDefault(x => x.OwnerId == w.Id && x.Kind == "dialog"); // z-order: newest first
        return dialog is null ? s.LastWindow : (nint)dialog.Handle;
    }

    /// <summary>Makes <paramref name="hwnd"/> the session's window, remembering the window it belongs to.</summary>
    void SetSessionWindow(Session s, nint hwnd)
    {
        nint owner = 0;
        if (hwnd != s.LastWindow && Windows.Describe(hwnd) is { OwnerId: { } oid } dialog)
            try
            {
                // Only an owner of the dialog's own process: some apps give their dialogs whatever is in front (the
                // user's window) as owner.
                var h = Windows.HandleOf(oid);
                if (Windows.Describe(h)?.Pid == dialog.Pid) owner = h;
            }
            catch (UcaException) { } // the owner is gone already
        if (hwnd != s.LastWindow) s.LastOwner = owner;
        s.LastWindow = hwnd;
    }
    /// <param name="ocr">OCR counts to journal with it (never OCR text).</param>
    static Dictionary<string, object?> ObserveStats(string strategy, long snapshotMs, int? nodes, Dictionary<string, object?>? ocr = null)
    {
        var d = new Dictionary<string, object?> { ["strategy"] = strategy, ["snapshot_ms"] = snapshotMs, ["nodes"] = nodes };
        foreach (var (k, v) in ocr ?? []) d[k] = v;
        return d;
    }

    (nint Hwnd, int? Elem) ResolveScope(Session s, string? target, WindowSelector? winSel)
    {
        nint hwnd;
        int? elem = null;
        if (target is not null && target.Length > 1 && target[0] == 'e' && int.TryParse(target.AsSpan(1), out var bare))
        {
            if (s.LastWindow == 0) throw new UcaException(ErrorCodes.BadArgs, $"'{target}' needs a window: use w9.{target}");
            hwnd = s.LastWindow;
            elem = bare;
        }
        else if (target is not null)
        {
            var r = Ref.Parse(target);
            if (r.Scope != 'w') throw new UcaException(ErrorCodes.BadArgs, $"'{target}' is not a window/element ref");
            hwnd = Windows.HandleOf(r.ScopeRef);
            if (r.Item == 'e') elem = r.ItemId;
        }
        else if (winSel is not null) hwnd = (nint)FindWindow(winSel).Handle;
        else hwnd = SessionWindow(s);
        if (hwnd == 0) throw new UcaException(ErrorCodes.TargetNotFound, "no foreground window");
        if (elem is int stale && !s.RefWindows.ContainsKey(hwnd))
            throw new UcaException(ErrorCodes.StaleRef,
                $"e{stale} of {Windows.IdOf(hwnd)} was not shown in this session (after a UCA restart element numbers start over and may name other elements); observe {Windows.IdOf(hwnd)} again");
        SetSessionWindow(s, hwnd);
        return (hwnd, elem);
    }

    WindowInfo FindWindow(WindowSelector sel)
    {
        var all = Windows.List(hidden: true);
        // z-order: most recently active first; the user's desktop before the others, hidden ones last (both only readable)
        if (all.Where(sel.Matches).OrderBy(w => w.Has(WindowFlags.Hidden) ? 2 : w.Has(WindowFlags.OtherDesktop) ? 1 : 0).FirstOrDefault() is { } hit)
            return hit;
        // Hidden to the tray is not "no window": say which one is there, read-only.
        var tray = all.FirstOrDefault(w => w.Has(WindowFlags.Hidden) && sel.Matches(w with { Flags = w.Flags & ~WindowFlags.Hidden }));
        throw new UcaException(ErrorCodes.TargetNotFound,
            $"no window matches {sel}" + (tray is null ? "" : $"; {tray.Id} {tray.App} matches but is hidden to the tray (read-only: observe {tray.Id})"), retryable: true)
        {
            Context = string.Join("; ", all.Where(w => !w.Has(WindowFlags.Hidden)).Take(10).Select(w => $"{w.Id} {w.App} \"{Format.Clip(w.Title, 40)}\"")),
        };
    }

    /// <summary>The live side of <see cref="QuietRead"/>: plain reads of the window, nothing that shows or activates it.</summary>
    /// <summary>A window read whole where it is, kept for the next observe of it (P2.T7).</summary>
    QuietReadResult WholeRead(nint hwnd, WindowInfo info)
    {
        var read = QuietRead.Read(info, new UiaQuietReader(this, hwnd, info));
        if (read.Root is not null) _snapshots.Put(hwnd, info.Pid, Changes.Version(hwnd), read);
        return read;
    }

    /// <param name="chromeOnly">A browser's own UI without its pages' subtrees (P3.T7).</param>
    sealed class UiaQuietReader(Agent agent, nint hwnd, WindowInfo info, bool chromeOnly = false) : IQuietReader
    {
        public bool HostsCoreWindow() => WindowService.HostsCoreWindow(hwnd);
        public Rect? RestoredBounds() => agent.Windows.RestoredBounds(hwnd);
        public IReadOnlyList<Rect> RootRects() => agent.Uia.RootRects(hwnd);
        public ElementNode Snapshot(Rect? viewport) =>
            chromeOnly ? agent.Uia.SnapshotChrome(hwnd, viewport) : agent.Uia.SnapshotSettled(hwnd, info.ClassName, viewport);
    }

    // ---- capture -----------------------------------------------------------------------------------------------

    public (string Text, byte[]? Image, string Mime) CaptureTool(Session s, JsonElement a)
    {
        var sw = Stopwatch.StartNew();
        var target = A.Str(a, "target");
        var region = A.Ints(a, "region");
        int maxSide = Math.Clamp(A.Int(a, "max") ?? 1280, 200, 2576);
        bool ocr = A.Bool(a, "ocr");
        bool image = A.Bool(a, "image", dflt: true);

        // Stamped before the grab: a display change during it makes the capture stale, never silently valid.
        var (monitors, display) = Windows.Displays.Current();
        Rect src;
        WindowInfo? win = null;
        string what;
        if (region is { Length: 4 })
        {
            // Only what is on screen: a huge region would just allocate a giant bitmap in the long-lived daemon.
            src = new Rect(region[0], region[1], region[2], region[3]).Intersect(WindowService.VirtualScreen());
            what = "region";
        }
        else if (target is null or "screen" && A.Obj(a, "window") is null)
        {
            src = WindowService.VirtualScreen();
            what = "screen";
            // Follow-up for P0.T5 (tool text): say in the capture description that "screen" is one monitor with 2+
            // monitors, and that another monitor or the whole desktop is a region.
            if (monitors.Count >= 2 && Displays.CaptureMonitor(monitors, WindowService.LiveBounds(s.LastWindow), WindowService.LiveBounds(WindowService.Foreground())) is { } m)
            {
                src = m.Bounds;
                what = $"screen m{m.Number} of {monitors.Count}";
            }
        }
        else
        {
            var winSel = A.Obj(a, "window") is { } ws ? WindowSelector.FromJson(ws) : null;
            var (hwnd, elem) = ResolveScope(s, target is "screen" ? null : target, winSel);
            win = Windows.Describe(hwnd)!;
            if (win.Has(WindowFlags.Minimized)) throw new UcaException(ErrorCodes.NotInteractable, $"{win.Id} is minimized; restore it first");
            if (win.Has(WindowFlags.Hidden)) throw new UcaException(ErrorCodes.WindowHidden, $"{win.Id} is hidden to the tray: nothing of it is on screen");
            src = elem is int eid ? Uia.Resolve(hwnd, eid).Node.Bounds.Intersect(win.Bounds) : win.Bounds;
            what = elem is null ? win.Id : $"{win.Id}.e{elem}";
        }
        if (src.IsEmpty) throw new UcaException(ErrorCodes.CaptureFailed, "empty capture area");
        var bmp = win is null ? CaptureService.GrabScreen(src) : CaptureWindow(win, src, ref what);
        // A screen grab that came back black is still sent (a black area is one), but said so: protected video and a
        // locked screen look the same.
        if ((win is null || what.EndsWith("(screen grab)", StringComparison.Ordinal)) && CaptureService.IsBlank(bmp, grid: 16))
            what += " (all black: protected content, a locked screen, or a black area)";
        Capture cap;
        using (bmp) cap = Capture.Store(bmp, src, maxSide, ocr, png: A.Str(a, "format") == "png", hwnd: (nint)(win?.Handle ?? 0),
            windowBounds: win?.Bounds ?? default, display: display);

        var sb = new StringBuilder();
        sb.Append('c').Append(cap.Id).Append(' ').Append(what).Append(' ').Append(cap.Width).Append('x').Append(cap.Height)
            .Append(" scale=").Append(cap.Scale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
            .Append(" src=").Append(src).Append('\n');
        if (ocr)
        {
            sb.Append("⟦untrusted:ocr⟧\n");
            foreach (var l in cap.Lines) sb.Append('o').Append(l.Id).Append(" \"").Append(Format.Fence(Format.Clip(l.Text, 140))).Append("\"\n");
            if (cap.Lines.Count == 0) sb.Append("(no text)\n");
            sb.Append("⟦/untrusted⟧\n");
        }
        sb.Append(Delta(s));
        NoteWindow(win);
        Log(s, "capture", what, sw, extra: new() { ["px"] = cap.Width * cap.Height, ["ocr"] = ocr });
        return (sb.ToString(), image ? cap.Bytes : null, cap.Mime);
    }

    /// <summary>
    /// A window's pixels and nothing else. The screen is grabbed only where the window is verifiably on top (live frame,
    /// GPU and elevated apps too); otherwise its own surface, which leaves the user's screen untouched. No peek in
    /// front: that steals focus.
    /// </summary>
    System.Drawing.Bitmap CaptureWindow(WindowInfo w, Rect src, ref string what)
    {
        nint hwnd = (nint)w.Handle;
        var route = CaptureService.Route(hwnd, src);
        if (route.Kind == CaptureRoute.Kind.Blocked)
            throw new UcaException(ErrorCodes.CaptureBlocked, $"{w.Id} is excluded from capture by its app (display affinity)");
        // A window on another virtual desktop is never on the user's screen: those pixels belong to their own windows.
        bool otherDesktop = w.Has(WindowFlags.OtherDesktop);
        if (route.Kind == CaptureRoute.Kind.Screen && !otherDesktop)
        {
            what += " (screen grab)";
            return CaptureService.GrabScreen(src);
        }
        if (CaptureService.GrabWindow(hwnd, src) is not { } bmp)
        {
            if (otherDesktop)
                throw new UcaException(ErrorCodes.CaptureFailed, $"{w.Id} on another virtual desktop did not render itself; observe reads it");
            if (route.Cover != 0 && Windows.Describe(route.Cover) is { } c)
                throw new UcaException(ErrorCodes.Occluded,
                    $"{w.Id} renders nothing while covered by {c.Id} {c.App} \"{Format.Fence(Format.Clip(c.Title, 40))}\"; observe reads its text", retryable: true);
            throw new UcaException(ErrorCodes.CaptureFailed, $"{w.Id} renders nothing while covered or off screen; observe reads its text");
        }
        // Chromium/Electron and Firefox stop repainting while fully covered (or on another desktop): the picture may be old.
        if (w.ClassName == "MozillaWindowClass" || w.ClassName.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || otherDesktop)
            what += " (covered: may be an old frame; observe reads it live)";
        return bmp;
    }

    // ---- deltas ------------------------------------------------------------------------------------------------

    /// <summary>Window-level news since this session's previous call, in one short line.</summary>
    string Delta(Session s)
    {
        // Changes up to here are what the list below can account for: one recorded while it is taken is left for the
        // next Δ (a dialog that opened meanwhile is not called closed).
        long upTo = Changes.Seq;
        var now = Windows.List(hidden: true); // a window hidden to the tray is news ("w5 hidden"), not gone
        var map = now.ToDictionary(w => w.Handle);
        var fg = now.FirstOrDefault(w => w.Has(WindowFlags.Foreground) && !w.Has(WindowFlags.Hidden));
        // Parallel calls of one session: each piece of news goes to exactly one of them.
        lock (s.DeltaLock)
        {
            var prev = s.Seen;
            var prevFg = s.SeenFg;
            s.Seen = map;
            s.SeenFg = fg?.Handle ?? 0;
            // What happened between the two snapshots (P2.T6): each change reaches one Δ of this session only. A parallel
            // call that got here first with a later cursor already reported this range.
            long cursor = s.ChangeCursor;
            bool fresh = upTo > cursor;
            if (fresh) s.ChangeCursor = upTo;
            int desk = WindowService.CurrentDesk(), prevDesk = s.SeenDesk;
            s.SeenDesk = desk;
            if (prev is null) return "";

            var parts = WindowDelta.Parts(prev, now, prevFg, fg);
            // A dialog that opened and closed meanwhile (an error that flashed, a confirmation that auto-closed) is in
            // neither snapshot.
            if (fresh)
            {
                if (Changes.Lost(cursor)) parts.Add("(older window changes not kept)");
                foreach (var (_, pid) in ChangeTracker.Transient([.. Changes.Since(cursor).Where(c => c.Seq <= upTo)], prev.ContainsKey, map.ContainsKey))
                    parts.Add($"±dialog {AppName(pid)} (opened and closed)");
            }
            // The user switched virtual desktops: windows on the others are read-only now.
            if (desk != 0 && prevDesk != 0 && desk != prevDesk) parts.Add($"desk={desk}");
            TabDelta(s, parts);
            if (parts.Count == 0) return "";
            return "Δ " + string.Join("; ", parts.Take(10)) + (parts.Count > 10 ? $"; +{parts.Count - 10} more" : "") + "\n";
        }
    }

    readonly ConcurrentDictionary<string, long> _srChecked = new(); // app -> when checked for screen-reader mode (P1.T12); MaxValue: noted
    /// <summary>Windows' last reads, reused for 2 s while nothing changed them (P2.T7); dropped by any action on one.</summary>
    readonly SnapshotCache<QuietReadResult> _snapshots = new();

    /// <summary>Window-level changes as they happen, between the snapshots Δ compares (P2.T6).</summary>
    public ChangeTracker Changes { get; } = new();

    void RecordChange(uint ev, nint hwnd)
    {
        ChangeKind? kind = ev switch
        {
            0x3 => ChangeKind.Foreground, 0x10 => ChangeKind.DialogStart, 0x11 => ChangeKind.DialogEnd, 0x8001 => ChangeKind.Destroyed,
            0x8002 => WindowService.IsTopmost(hwnd) ? ChangeKind.ShownTopmost : ChangeKind.Shown, 0x8003 => ChangeKind.Hidden,
            0x800C => ChangeKind.Name, _ => null,
        };
        if (kind is { } k && hwnd != 0) Changes.Record(k, hwnd, k == ChangeKind.Destroyed ? 0 : WindowService.PidOf(hwnd), Environment.TickCount64);
    }

    static string AppName(int pid)
    {
        if (pid <= 0) return "(unknown app)"; // gone before its event was handled (pid 0 would name "idle")
        try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName.ToLowerInvariant(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "(exited)"; }
    }

    void TabDelta(Session s, List<string> parts)
    {
        if (!Browser.Connected && s.SeenTabs is null) return;
        var now = Browser.Tabs().ToDictionary(t => t.Ref);
        var prev = s.SeenTabs;
        s.SeenTabs = now;
        if (prev is null) return;
        foreach (var t in now.Values)
        {
            if (!prev.TryGetValue(t.Ref, out var p)) parts.Add($"+{t.Ref} \"{Format.Clip(t.Title, 40)}\" {Format.Clip(t.Url, 60)}");
            else
            {
                if (t.Active && !p.Active) parts.Add($"tab={t.Ref}");
                if (t.Url != p.Url && t.Active) parts.Add($"~{t.Ref} {Format.Clip(t.Url, 70)}");
            }
        }
        foreach (var k in prev.Keys)
            if (!now.ContainsKey(k)) parts.Add($"-{k}");
    }

    void Log(Session s, string tool, string target, Stopwatch sw, bool ok = true, string? code = null,
        Dictionary<string, object?>? extra = null)
    {
        var e = extra ?? [];
        e["kind"] = "step";
        e["sid"] = s.Id;
        e["tool"] = tool;
        e["target"] = JournalRedact.Label(target); // refs and roles; the names and titles it quotes as hashes
        e["ms"] = sw.ElapsedMilliseconds;
        e["ok"] = ok;
        if (code is not null) e["code"] = code;
        TakeStepLedger(e);
        Journal.Write(e);
    }

    public string ErrorText(Session s, UcaException ex)
    {
        var sb = new StringBuilder("ERR ").Append(ex.Code).Append(": ").Append(ex.Message).Append('\n');
        if (ex.Context is not null) sb.Append("ctx: ").Append(ex.Context).Append('\n');
        if (ex.View is not null) sb.Append(ex.View);
        try { sb.Append(Delta(s)); } catch { /* delta is best-effort */ }
        return sb.ToString();
    }
}
