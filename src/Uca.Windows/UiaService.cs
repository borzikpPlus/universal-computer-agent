using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Uca.Core;
using WindowElements = Uca.Core.ElementRegistry<Interop.UIAutomationClient.IUIAutomationElement>;
using Entry = Uca.Core.ElementRegistry<Interop.UIAutomationClient.IUIAutomationElement>.Entry;
using Seen = Uca.Core.ElementRegistry<Interop.UIAutomationClient.IUIAutomationElement>.Seen;

namespace Uca.Windows;

/// <summary>Where the keyboard focus is relative to an element.</summary>
public enum FocusPlace { Unknown, Inside, Container, Elsewhere }

/// <summary>What a background scroll did.</summary>
public enum ScrollResult { None, Scrolled, AtEnd }

/// <summary>
/// UI Automation client: cached subtree snapshots (one cross-process round trip), provider-side search,
/// stable element ids (eN) keyed by RuntimeId, pattern-based actions.
/// </summary>
public sealed class UiaService
{
    // Property ids (UIAutomationClient.h)
    const int P_RuntimeId = 30000, P_Bounds = 30001, P_ControlType = 30003, P_Name = 30005, P_HasFocus = 30008,
        P_Focusable = 30009, P_Enabled = 30010, P_AutomationId = 30011, P_ClassName = 30012, P_IsPassword = 30019,
        P_Offscreen = 30022, P_CanExpand = 30028, P_CanInvoke = 30031, P_CanScroll = 30034, P_CanSelectItem = 30036,
        P_CanToggle = 30041, P_CanValue = 30043, P_Value = 30045, P_ValueReadOnly = 30046, P_ExpandState = 30070,
        P_IsSelected = 30079, P_ToggleState = 30086;

    // Pattern ids
    const int Pat_Invoke = 10000, Pat_Value = 10002, Pat_Scroll = 10004, Pat_ExpandCollapse = 10005,
        Pat_SelectionItem = 10010, Pat_Text = 10014, Pat_Toggle = 10015, Pat_ScrollItem = 10017;

    static readonly int[] Props =
    [
        P_RuntimeId, P_Bounds, P_ControlType, P_Name, P_HasFocus, P_Focusable, P_Enabled, P_AutomationId, P_ClassName,
        P_IsPassword, P_Offscreen, P_CanExpand, P_CanInvoke, P_CanScroll, P_CanSelectItem, P_CanToggle, P_CanValue,
        P_Value, P_ValueReadOnly, P_ExpandState, P_IsSelected, P_ToggleState,
    ];

    readonly IUIAutomation _uia;
    // Lean: what a wait needs to tell a match (role, name, id, class, where, which element), not a reference to it.
    static readonly int[] LeanProps = [P_Name, P_ControlType, P_RuntimeId, P_Bounds, P_AutomationId, P_ClassName];

    readonly IUIAutomationCacheRequest _subtreeReq, _elementReq, _childrenReq, _leanReq;
    readonly object _notSupported;
    // Covers only the window map. Reads run unlocked; each window's registry serializes its own writes (P2.T1).
    readonly Lock _lock = new();
    readonly Dictionary<long, WindowElements> _windows = [];
    // Reads keyed by window run on UiaExecutor's threads under a deadline (P2.T2a); nested reads run inline.
    readonly UiaExecutor _exec = new();

    /// <summary>UCA_AUTOSETFOCUS=0: the trial of spike S22's result (see the constructor).</summary>
    public static readonly bool AutoSetFocusOff = Environment.GetEnvironmentVariable("UCA_AUTOSETFOCUS") == "0";

    public UiaService()
    {
        _uia = new CUIAutomation8();
        if (_uia is IUIAutomation2 u2)
        {
            // Process-wide for every read (C12): no shorter "probe" instance; UiaExecutor tells hung from busy instead.
            u2.ConnectionTimeout = 2000;
            u2.TransactionTimeout = 3000;
        }
        // S22 trial switch (UCA_AUTOSETFOCUS=0, off by default): UI Automation no longer sets the focus on the element a
        // pattern call targets. Measured 2026-11-08: a background SetValue on a Win32 edit then stole the foreground 0 of
        // 10 times instead of 10 of 10; Invoke and Toggle still did (their control activates itself).
        if (AutoSetFocusOff && _uia is IUIAutomation6 u6) u6.AutoSetFocus = 0;
        _notSupported = _uia.ReservedNotSupportedValue;
        _subtreeReq = MakeRequest(TreeScope.TreeScope_Subtree);
        _elementReq = MakeRequest(TreeScope.TreeScope_Element);
        _childrenReq = MakeRequest(TreeScope.TreeScope_Element | TreeScope.TreeScope_Children);
        _leanReq = MakeRequest(TreeScope.TreeScope_Element, LeanProps, AutomationElementMode.AutomationElementMode_None);
    }

    IUIAutomationCacheRequest MakeRequest(TreeScope scope, int[]? props = null,
        AutomationElementMode mode = AutomationElementMode.AutomationElementMode_Full)
    {
        var r = _uia.CreateCacheRequest();
        foreach (var p in props ?? Props) r.AddProperty(p);
        r.TreeScope = scope;
        r.TreeFilter = _uia.ControlViewCondition;
        r.AutomationElementMode = mode;
        return r;
    }

    // ---- Budget ------------------------------------------------------------------------------------------------

    /// <summary>UIA work per target process, shared by every caller of this service (see <see cref="UiaBudget"/>).</summary>
    public UiaBudget Budget { get; } = new(() => Environment.TickCount64);

    /// <summary>Process name by pid, to tell Electron from Chromium browsers in the budget; set by the host.</summary>
    public Func<uint, string>? ProcessName { get; set; }

    /// <summary>
    /// How long a non-urgent poll that read these windows waits before reading again: until their processes' shared
    /// budget is back at zero, and 2 s after the user's last keystroke if one of them is in front; at most until
    /// <see cref="PollPlan.FloorMs"/> after <paramref name="lastCheck"/>.
    /// </summary>
    public long PollDelayMs(IReadOnlyCollection<nint> read, long lastCheck, long lastKeyTick)
    {
        if (read.Count == 0) return 0;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint fg);
        long budget = 0;
        bool typedThere = false;
        foreach (var h in read)
        {
            long pid = Owner(h);
            budget = Math.Max(budget, Budget.DelayMs(pid));
            typedThere |= pid != 0 && pid == fg;
        }
        return PollPlan.DelayMs(budget, Environment.TickCount64, lastCheck, typedThere ? lastKeyTick : null);
    }

    /// <summary>
    /// Set by a poll-based wait around its check, on the checking thread: those reads run into debt and the next check
    /// waits for it. Every other read is urgent (see <see cref="UiaBudget.Charge"/>).
    /// </summary>
    [ThreadStatic] public static bool Polling;

    /// <summary>Raised with the window and its owner pid before every metered read: the host samples an app before UCA first reads it.</summary>
    public Action<nint, long>? Touching { get; set; }

    /// <summary>Charges the enclosing read to the window's process when disposed: <c>using var meter = Meter(hwnd);</c></summary>
    Metered Meter(nint hwnd)
    {
        Touching?.Invoke(hwnd, Owner(hwnd));
        return new(this, hwnd, Stopwatch.GetTimestamp());
    }

    readonly struct Metered(UiaService uia, nint hwnd, long start) : IDisposable
    {
        public void Dispose()
        {
            long pid = Owner(hwnd);
            if (pid == 0) return;
            var cls = Native.ClassName(hwnd);
            var app = cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) ? uia.ProcessName?.Invoke((uint)pid) : null;
            uia.Budget.Charge(pid, AppClasses.Classify(app, cls), (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, urgent: !Polling);
        }
    }

    // ---- Snapshots ---------------------------------------------------------------------------------------------

    /// <summary>Whole control-view subtree of a window (or of an element) in one cached round trip.</summary>
    public ElementNode Snapshot(nint hwnd, int? rootElementId = null, int maxNodes = 6000) => _exec.Run(hwnd, "snapshot", () =>
    {
        using var meter = Meter(hwnd);
        var reg = Registry(hwnd);
        IUIAutomationElement root;
        try
        {
            root = rootElementId is int rid
                ? Live(Resolve(hwnd, rid)).BuildUpdatedCache(_subtreeReq)
                : _uia.ElementFromHandleBuildCache(hwnd, _subtreeReq);
        }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, $"snapshot of window"); }

        var read = new List<Seen>();
        int budget = maxNodes;
        var node = Convert(root, null, read, ref budget, withChildren: true);
        reg.Commit(read, trim: true);
        return node;
    });

    // Keyed by (HWND, owner PID): a handle value reused by another app starts over instead of inheriting the plan.
    readonly ReuseSafeCache<nint, (WalkPlan Plan, long FullMs)> _walks = new(64);
    readonly ReuseSafeCache<nint, SettleRead> _settled = new(64); // Chromium/Electron: the last settled read

    static long Owner(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    /// <summary>After a read: the window still exists with the same owner, so a Forget did not run meanwhile.</summary>
    static bool StillOwned(nint hwnd, long pid) => pid != 0 && Owner(hwnd) == pid;

    static bool Alive(nint hwnd) => Native.IsWindow(hwnd);

    /// <summary>The window was destroyed: drop what was learned about it.</summary>
    public void Forget(nint hwnd)
    {
        _walks.Forget(hwnd);
        _settled.Forget(hwnd);
    }

    /// <summary>
    /// Picks the faster strategy per window: one cached round trip for the whole tree is best for most apps; huge
    /// trees that are mostly invisible (Telegram's 35 000 px chat list) are faster walked level by level,
    /// descending only into what intersects the window. First sight returns its full read; a big slow tree is
    /// measured against the visible walk on the next read, so first contact never pays for three reads.
    /// </summary>
    public ElementNode SnapshotAuto(nint hwnd, Rect viewport) => _exec.Run(hwnd, "snapshot", () => SnapshotAuto(hwnd, viewport, out _));

    ElementNode SnapshotAuto(nint hwnd, Rect viewport, out bool visible)
    {
        long pid = Owner(hwnd);
        visible = true;
        if (!_walks.TryGet(hwnd, pid, out var walk))
        {
            if (Native.ClassName(hwnd).StartsWith("Qt", StringComparison.Ordinal))
            {
                // Qt answers UI Automation on its UI thread: a full read of a huge tree visibly freezes the app
                // (Telegram). Walk only what is on screen, and never probe with a full read.
                _walks.Set(hwnd, pid, (WalkPlan.Visible, 0), Alive);
                return SnapshotBounded(hwnd, 3000, viewport);
            }
            var sw = Stopwatch.StartNew();
            var full = Snapshot(hwnd);
            if (StillOwned(hwnd, pid))
                _walks.Set(hwnd, pid, (SnapshotPolicy.AfterFirstRead(sw.ElapsedMilliseconds, Count(full)), sw.ElapsedMilliseconds), Alive);
            visible = false;
            return full;
        }
        if (walk.Plan == WalkPlan.Visible) return SnapshotBounded(hwnd, 6000, viewport);
        visible = false;
        if (walk.Plan == WalkPlan.Full) return Snapshot(hwnd);

        var probe = Stopwatch.StartNew();
        var vis = SnapshotBounded(hwnd, 6000, viewport);
        var plan = SnapshotPolicy.AfterProbe(walk.FullMs, probe.ElapsedMilliseconds);
        if (StillOwned(hwnd, pid)) _walks.Set(hwnd, pid, (plan, walk.FullMs), Alive);
        visible = plan == WalkPlan.Visible;
        return visible ? vis : Snapshot(hwnd); // re-read so the element registry matches the tree we return
    }

    /// <summary>
    /// Snapshot that copes with Chromium/Electron lazily building their accessibility tree on first UIA contact:
    /// a suspiciously small tree is re-read a few times. A settled window is remembered with its node count, so
    /// re-observing it does not sleep, unless its tree fell below a quarter of that count: Chromium's
    /// AutoDisableAccessibility tore it down, and it is rebuilt like on first contact. Full reads and visible
    /// walks are compared only with their own kind (see <see cref="SnapshotPolicy.Settle"/>).
    /// </summary>
    public ElementNode SnapshotSettled(nint hwnd, string windowClass, Rect? viewport = null) => _exec.Run(hwnd, "snapshot", () =>
    {
        long pid = Owner(hwnd);
        bool visible = false;
        var root = viewport is { } v ? SnapshotAuto(hwnd, v, out visible) : Snapshot(hwnd);
        if (!windowClass.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)) return root;
        SettleRead? settled = _settled.TryGet(hwnd, pid, out var s) ? s : null;
        var (tree, remember) = SnapshotPolicy.Settle<(ElementNode Root, bool Visible)>(settled, (root, visible),
            t => new SettleRead(Count(t.Root), t.Visible), () => (Snapshot(hwnd), false), () => Thread.Sleep(250));
        if (remember is { } r && StillOwned(hwnd, pid)) _settled.Set(hwnd, pid, r, Alive);
        return tree.Root;
    });

    /// <summary>
    /// P3.T11: the items of every taskbar (Shell_TrayWnd, and Shell_SecondaryTrayWnd on the other monitors) as class,
    /// automation id and name: one lean round trip each, no element kept, nothing invoked. The count is of taskbars found.
    /// </summary>
    public (List<SystemUi.Item> Items, int Taskbars) TaskbarItems()
    {
        var bars = new List<nint>();
        Native.EnumWindows((h, _) =>
        {
            if (Native.ClassName(h) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") bars.Add(h);
            return true;
        }, 0);
        var items = new List<SystemUi.Item>();
        foreach (var h in bars)
            items.AddRange(_exec.Run(h, "taskbar", () =>
            {
                try
                {
                    var arr = _uia.ElementFromHandle(h).FindAllBuildCache(TreeScope.TreeScope_Descendants, _uia.ControlViewCondition, _leanReq);
                    var list = new List<SystemUi.Item>(arr?.Length ?? 0);
                    for (int i = 0; arr is not null && i < arr.Length; i++)
                    {
                        var e = arr.GetElement(i);
                        list.Add(new(e.CachedClassName ?? "", e.CachedAutomationId ?? "", e.CachedName ?? ""));
                    }
                    return list;
                }
                catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "taskbar"); }
            }));
        return (items, bars.Count);
    }

    /// <summary>Rects of the window's root element and its children (one round trip, nothing registered).</summary>
    public IReadOnlyList<Rect> RootRects(nint hwnd)
    {
        IUIAutomationElement root;
        try { root = _uia.ElementFromHandleBuildCache(hwnd, _childrenReq); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "snapshot of window"); }
        var list = new List<Rect>();
        void Add(IUIAutomationElement e)
        {
            var r = e.CachedBoundingRectangle;
            list.Add(new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top));
        }
        Add(root);
        try
        {
            var kids = root.GetCachedChildren();
            for (int i = 0; kids is not null && i < kids.Length; i++) Add(kids.GetElement(i));
        }
        catch (Exception ex) when (IsUia(ex)) { /* the root's own rect is still evidence */ }
        return list;
    }

    /// <summary>
    /// P3.T7: a browser window's own UI, for a window whose page the extension reads: every page document is a leaf
    /// (<see cref="BrowserUia.ChromeLeaf"/>), so the page's subtree costs no round trip at all. Not remembered as a
    /// settled or full read: those caches judge whole trees.
    /// </summary>
    public ElementNode SnapshotChrome(nint hwnd, Rect? viewport) => SnapshotBounded(hwnd, 1500, viewport, BrowserUia.ChromeLeaf);

    /// <summary>Alternative for huge trees: breadth-first, one round trip per container, stops at a node budget.</summary>
    /// <param name="leaf">Nodes read but not entered.</param>
    public ElementNode SnapshotBounded(nint hwnd, int maxNodes, Rect? viewport = null, Func<ElementNode, bool>? leaf = null) => _exec.Run(hwnd, "snapshot", () =>
    {
        using var meter = Meter(hwnd);
        var reg = Registry(hwnd);
        IUIAutomationElement root;
        try { root = _uia.ElementFromHandleBuildCache(hwnd, _childrenReq); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "snapshot of window"); }
        var read = new List<Seen>();
        var rootNode = BoundedWalk.Run(root, maxNodes, viewport, (el, isRoot) =>
        {
            if (KeyedExecutor.CurrentExpired) return null; // the caller got APP_HUNG: stop round trips, free the thread
            try { return Items(isRoot ? el.GetCachedChildren() : el.BuildUpdatedCache(_childrenReq).GetCachedChildren()); }
            catch (Exception uiaEx) when (IsUia(uiaEx)) { return null; }
        }, (el, parent) =>
        {
            int ignored = 0; // the walk keeps its own budget
            return Convert(el, parent, read, ref ignored, withChildren: false);
        }, leaf);
        reg.Commit(read, trim: true);
        return rootNode;
    });

    static List<IUIAutomationElement>? Items(IUIAutomationElementArray? a)
    {
        if (a is null) return null;
        var list = new List<IUIAutomationElement>(a.Length);
        for (int i = 0; i < a.Length; i++) list.Add(a.GetElement(i));
        return list;
    }

    /// <summary>Reads el (cached properties only, no round trip) into a node; read collects it for the registry.</summary>
    ElementNode Convert(IUIAutomationElement el, ElementNode? parent, List<Seen> read, ref int budget, bool withChildren)
    {
        budget--;
        var node = new ElementNode { Parent = parent };
        Fill(el, node);
        read.Add(new Seen(RuntimeKey(el), el, node));

        if (withChildren && budget > 0)
        {
            IUIAutomationElementArray? kids = null;
            try { kids = el.GetCachedChildren(); } catch (Exception uiaEx) when (IsUia(uiaEx)) { }
            if (kids is not null)
            {
                for (int i = 0; i < kids.Length && budget > 0; i++)
                    node.Children.Add(Convert(kids.GetElement(i), node, read, ref budget, true));
            }
        }
        return node;
    }

    void Fill(IUIAutomationElement el, ElementNode n)
    {
        n.Role = RoleOf(el.CachedControlType);
        n.Name = el.CachedName ?? "";
        var aid = el.CachedAutomationId;
        n.AutomationId = string.IsNullOrEmpty(aid) ? null : aid;
        var cls = el.CachedClassName;
        n.ClassName = string.IsNullOrEmpty(cls) ? null : cls;
        var r = el.CachedBoundingRectangle;
        n.Bounds = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);

        var f = ElementFlags.None;
        if (el.CachedIsEnabled == 0) f |= ElementFlags.Disabled;
        if (el.CachedHasKeyboardFocus != 0) f |= ElementFlags.Focused;
        if (el.CachedIsOffscreen != 0) f |= ElementFlags.Offscreen;
        if (el.CachedIsPassword != 0) f |= ElementFlags.Password;
        if (el.CachedIsKeyboardFocusable != 0) f |= ElementFlags.Focusable;
        if (Bool(el, P_CanInvoke)) f |= ElementFlags.CanInvoke;
        if (Bool(el, P_CanScroll)) f |= ElementFlags.CanScroll;
        if (Bool(el, P_CanSelectItem))
        {
            f |= ElementFlags.CanSelect;
            if (Bool(el, P_IsSelected)) f |= ElementFlags.Selected;
        }
        if (Bool(el, P_CanToggle))
        {
            f |= ElementFlags.CanToggle;
            f |= Int(el, P_ToggleState) switch { 1 => ElementFlags.On, 2 => ElementFlags.Mixed, _ => ElementFlags.Off };
        }
        if (Bool(el, P_CanExpand))
        {
            var st = Int(el, P_ExpandState);
            if (st != 3) // 3 = LeafNode: nothing to expand
            {
                f |= ElementFlags.CanExpand;
                f |= st is 1 or 2 ? ElementFlags.Expanded : ElementFlags.Collapsed;
            }
        }
        if (Bool(el, P_CanValue))
        {
            f |= ElementFlags.CanValue;
            if (Bool(el, P_ValueReadOnly)) f |= ElementFlags.ReadOnly;
            if ((f & ElementFlags.Password) == 0 && el.GetCachedPropertyValue(P_Value) is string v && v.Length > 0) n.Value = v;
        }
        n.Flags = f;
    }

    bool Bool(IUIAutomationElement el, int prop)
    {
        var v = el.GetCachedPropertyValue(prop);
        return v is bool b ? b : v is int i && i != 0;
    }

    int Int(IUIAutomationElement el, int prop) => el.GetCachedPropertyValue(prop) is int i ? i : -1;

    static string RuntimeKey(IUIAutomationElement el)
    {
        try
        {
            if (el.GetCachedPropertyValue(P_RuntimeId) is int[] ids) return string.Join('.', ids);
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { }
        return "x" + Guid.NewGuid().ToString("N");
    }

    /// <summary>When each window's elements were last used (Registry): the idle ones get their handles released.</summary>
    readonly Dictionary<long, long> _lastUse = [];

    /// <summary>Windows idle this long give their element handles back (<see cref="ElementRegistry{TEl}.Release"/>).</summary>
    public const int ReleaseIdleMs = 120_000;

    /// <summary>Releases the element handles of windows not used for <see cref="ReleaseIdleMs"/>; returns how many.</summary>
    public int ReleaseIdle()
    {
        List<WindowElements> idle;
        long now = Environment.TickCount64;
        lock (_lock)
            idle = [.. _windows.Where(kv => now - _lastUse.GetValueOrDefault(kv.Key) >= ReleaseIdleMs).Select(kv => kv.Value)];
        int released = idle.Sum(r => r.Release());
        // Dropping the managed references frees nothing in the provider until the RCWs are collected.
        if (released > 2000) GC.Collect(2, GCCollectionMode.Forced, blocking: false);
        return released;
    }

    WindowElements Registry(nint hwnd)
    {
        lock (_lock)
        {
            _lastUse[hwnd] = Environment.TickCount64;
            if (!_windows.TryGetValue(hwnd, out var reg))
            {
                if (_windows.Count > 64) // forget closed windows
                    foreach (var k in _windows.Keys.Where(k => !Native.IsWindow((nint)k)).ToList()) { _windows.Remove(k); _lastUse.Remove(k); }
                _windows[hwnd] = reg = new WindowElements();
            }
            return reg;
        }
    }

    // ---- Search & resolution -----------------------------------------------------------------------------------

    /// <summary>Provider-side search (exact/substring/case-insensitive), then client-side filter for ^ and regex.</summary>
    public List<ElementNode> Find(nint hwnd, Selector sel, int? withinId = null, int limit = 50) => _exec.Run(hwnd, "find", () =>
    {
        using var meter = Meter(hwnd);
        var reg = Registry(hwnd);
        IUIAutomationElement scope;
        try { scope = withinId is int w ? Live(Resolve(hwnd, w)) : _uia.ElementFromHandle(hwnd); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "find"); }

        var cond = Condition(sel, out _);
        IUIAutomationElementArray? arr;
        try { arr = scope.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, _elementReq); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "find"); }

        var result = new List<ElementNode>();
        var read = new List<Seen>();
        int budget = int.MaxValue;
        for (int i = 0; arr is not null && i < arr.Length && result.Count < limit; i++)
        {
            var node = Convert(arr.GetElement(i), null, read, ref budget, withChildren: false);
            if (sel.Matches(node)) result.Add(node);
        }
        reg.Commit(read, trim: false);
        return result;
    });

    /// <summary>
    /// Provider-side conditions for a selector. A name~, name^ or the literal a name/ regex requires becomes a
    /// case-insensitive MatchSubstring condition. <paramref name="decides"/>: no filter is left for the client, so the
    /// provider's first hit is a match.
    /// </summary>
    IUIAutomationCondition Condition(Selector sel, out bool decides)
    {
        decides = sel.ProviderDecidesName;
        var conds = new List<IUIAutomationCondition> { _uia.ControlViewCondition };
        if (sel.Role is not null)
        {
            if (ControlTypeOf(sel.Role) is int ct) conds.Add(_uia.CreatePropertyCondition(P_ControlType, ct));
            else decides = false;
        }
        if (sel.Name is not null) conds.Add(_uia.CreatePropertyConditionEx(P_Name, sel.Name, PropertyConditionFlags.PropertyConditionFlags_IgnoreCase));
        else if (sel.NameSubstring is { } sub)
            conds.Add(_uia.CreatePropertyConditionEx(P_Name, sub, (PropertyConditionFlags)3)); // IgnoreCase | MatchSubstring
        if (sel.Id is not null) conds.Add(_uia.CreatePropertyCondition(P_AutomationId, sel.Id));
        if (sel.Class is not null) conds.Add(_uia.CreatePropertyCondition(P_ClassName, sel.Class));
        return conds.Count == 1 ? conds[0] : _uia.CreateAndConditionFromArray([.. conds]);
    }

    /// <summary>
    /// Search for waits: a lean request (6 properties, no element references) instead of the full one, and FindFirst
    /// when one match is enough and the provider alone decides it. Qt answers on its UI thread, so every property per
    /// element is felt there. The nodes are not registered (no eN, no flags): evidence, never something to act on.
    /// Always from the window root: scoping a regex wait to its list container needs the P1.T3 condition spec (follow-up).
    /// </summary>
    public List<ElementNode> FindLean(nint hwnd, Selector sel, int limit = 1) => _exec.Run(hwnd, "find", () =>
    {
        using var meter = Meter(hwnd);
        var cond = Condition(sel, out bool decides);
        var result = new List<ElementNode>();
        try
        {
            var scope = _uia.ElementFromHandle(hwnd);
            if (limit == 1 && decides)
            {
                if (scope.FindFirstBuildCache(TreeScope.TreeScope_Descendants, cond, _leanReq) is { } one && LeanNode(one) is var n
                    && sel.Matches(n)) result.Add(n);
                return result;
            }
            var arr = scope.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, _leanReq);
            for (int i = 0; arr is not null && i < arr.Length && result.Count < limit; i++)
                if (LeanNode(arr.GetElement(i)) is var node && sel.Matches(node)) result.Add(node);
            return result;
        }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "find"); }
    });

    static ElementNode LeanNode(IUIAutomationElement el)
    {
        var r = el.CachedBoundingRectangle;
        var aid = el.CachedAutomationId;
        var cls = el.CachedClassName;
        return new ElementNode
        {
            Role = RoleOf(el.CachedControlType),
            Name = el.CachedName ?? "",
            AutomationId = string.IsNullOrEmpty(aid) ? null : aid,
            ClassName = string.IsNullOrEmpty(cls) ? null : cls,
            Bounds = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top),
        };
    }

    /// <summary>
    /// Elements of a window's own UI that <paramref name="match"/> accepts, never looking inside a document: for a
    /// browser, its chrome without the page, so no page element can be returned and a heavy page costs nothing.
    /// Breadth-first, one round trip per container, at most <paramref name="maxNodes"/> nodes. Documents themselves
    /// are offered to <paramref name="match"/>, but not entered; leaves and tab items are not entered either.
    /// </summary>
    public List<ElementNode> FindOutsideDocuments(nint hwnd, Func<ElementNode, bool> match, int maxNodes = 400) => _exec.Run(hwnd, "find", () =>
    {
        using var meter = Meter(hwnd);
        var reg = Registry(hwnd);
        IUIAutomationElement root;
        try { root = _uia.ElementFromHandleBuildCache(hwnd, _childrenReq); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, "find"); }
        var result = new List<ElementNode>();
        var read = new List<Seen>();
        int budget = maxNodes;
        var queue = new Queue<IUIAutomationElement>();
        queue.Enqueue(root);
        bool first = true;
        while (queue.Count > 0 && budget > 0)
        {
            var el = queue.Dequeue();
            IUIAutomationElementArray? kids;
            try { kids = first ? el.GetCachedChildren() : el.BuildUpdatedCache(_childrenReq).GetCachedChildren(); }
            catch (Exception uiaEx) when (IsUia(uiaEx)) { kids = null; }
            first = false;
            for (int i = 0; kids is not null && i < kids.Length && budget > 0; i++)
            {
                var k = kids.GetElement(i);
                var kn = Convert(k, null, read, ref budget, withChildren: false);
                if (match(kn)) result.Add(kn);
                if (kn.Role is not ("doc" or "edit" or "button" or "tabitem" or "text" or "image" or "separator" or "thumb" or "scrollbar"))
                    queue.Enqueue(k);
            }
        }
        reg.Commit(read, trim: false);
        return result;
    });

    /// <summary>
    /// An OCR line gets its eN from the window's registry (one id space per window) under a synthetic key. No UI
    /// Automation element stands behind it: Resolve hands it back as is, and the caller re-reads its pixels.
    /// </summary>
    public void RegisterOcr(nint hwnd, string key, ElementNode node) => Registry(hwnd).Register(key, null!, node);

    /// <summary>The live element of eN, refusing an OCR line (no subtree, patterns or text behind it).</summary>
    static IUIAutomationElement Live(Entry e) => e.Node.Src == ElementSource.Ocr
        ? throw new UcaException(ErrorCodes.BadArgs, $"e{e.Node.Id} is text read by OCR: it has no subtree or text pattern; act on it, or observe its window")
        : e.El ?? throw new UcaException(ErrorCodes.StaleRef, $"e{e.Node.Id} was let go while its window was idle and not found again; observe again");

    /// <summary>Returns a live element for eN, rebinding transparently if the element was re-created.</summary>
    public Entry Resolve(nint hwnd, int id) => _exec.Run(hwnd, "resolve", () =>
    {
        var reg = Registry(hwnd);
        var e = reg.Get(id);
        if (e is null) throw new UcaException(ErrorCodes.StaleRef, $"e{id} is unknown in this window; call observe");
        if (e.Node.Src == ElementSource.Ocr) return e;
        // Released while the window was idle: found again by a bounded snapshot (its RuntimeId keeps its id).
        if (e.El is not { } el) return Reacquire(hwnd, reg, id, e);
        try
        {
            var fresh = el.BuildUpdatedCache(_elementReq);
            reg.Refresh(e, fresh, n => Fill(fresh, n));
            return e;
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80040201)
        {
            return Rebind(hwnd, reg, id, e);
        }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, $"e{id}"); }
    });

    /// <summary>Restored rect of a minimized window (set by the host: WindowService.RestoredBounds, maximized and work
    /// area accounted for).</summary>
    public Func<nint, Rect?>? RestoredBounds { get; set; }

    /// <summary>
    /// Where a window's content can be read: its bounds; for a minimized one both places a provider may report it (the
    /// restored rect, or the restored size at -32000), since the iconic stub rect says nothing about it.
    /// </summary>
    Rect ContentViewport(nint hwnd)
    {
        if (!Native.IsIconic(hwnd)) return WindowService.Bounds(hwnd);
        var r = RestoredBounds?.Invoke(hwnd) ?? new Rect(0, 0, 4000, 3000);
        int x0 = Math.Min(QuietRead.IconicOrigin, r.X), y0 = Math.Min(QuietRead.IconicOrigin, r.Y);
        int x1 = Math.Max(QuietRead.IconicOrigin + r.W, r.Right), y1 = Math.Max(QuietRead.IconicOrigin + r.H, r.Bottom);
        return new Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>How recent a read must be for its elements to be offered as near matches.</summary>
    public const int KnownMaxAgeMs = 120_000;

    /// <summary>
    /// What this window showed lately (reads within <see cref="KnownMaxAgeMs"/>, live handles), optionally of one role and
    /// inside one element's bounds: no UIA call.
    /// </summary>
    public List<ElementNode> KnownNodes(nint hwnd, string? role, int? within = null)
    {
        var reg = Registry(hwnd);
        Rect? scope = within is int w && reg.Get(w) is { } we && !we.Node.Bounds.IsEmpty ? we.Node.Bounds : null;
        return [.. reg.Nodes(KnownMaxAgeMs).Where(n => (role is null || n.Role == role) && (scope is not { } sc || sc.Contains(n.Bounds)))];
    }

    /// <summary>
    /// A ref whose handle was released: one bounded snapshot, as an observe reads the window (no unbounded search of a
    /// 20k-node Chromium tree), registers what is still there under the same ids. The caller's entry gets the fresh
    /// handle too, so a target resolved earlier in the same act keeps working. Not seen: STALE_REF.
    /// </summary>
    Entry Reacquire(nint hwnd, WindowElements reg, int id, Entry e)
    {
        SnapshotAuto(hwnd, ContentViewport(hwnd)); // the read observe takes: bounded, and never a full Qt walk
        if (reg.Get(id) is not { El: { } el } fresh)
            throw new UcaException(ErrorCodes.StaleRef, $"e{id} {e.Node.Role} \"{Format.Clip(e.Node.Name, 40)}\" is not in the window's view any more; observe again");
        if (!ReferenceEquals(fresh, e)) reg.Refresh(e, el, n => Fill(el, n));
        return fresh;
    }

    Entry Rebind(nint hwnd, WindowElements reg, int id, Entry old)
    {
        var n = old.Node;
        var sel = new Selector { Role = n.Role, Name = n.Name.Length > 0 ? n.Name : null, Id = n.AutomationId };
        if (sel.Name is null && sel.Id is null)
            throw new UcaException(ErrorCodes.StaleRef, $"e{id} ({n.Role}) disappeared; call observe");
        var hits = Find(hwnd, sel, limit: 3);
        if (hits.Count != 1)
            throw new UcaException(ErrorCodes.StaleRef, $"e{id} {n.Role} \"{Format.Clip(n.Name, 40)}\" disappeared ({hits.Count} similar now); call observe");
        return reg.Rebind(id, hits[0].Id);
    }

    /// <summary>The element at a screen point (name/role for classifying clicks by coordinates).</summary>
    public ElementNode? ElementAt(int x, int y)
    {
        try
        {
            var el = _uia.ElementFromPointBuildCache(new tagPOINT { x = x, y = y }, _elementReq);
            var node = new ElementNode();
            Fill(el, node);
            // Unnamed leaves (icons inside a button) take the name of the nearest named ancestor.
            var walker = _uia.ControlViewWalker;
            for (var p = el; node.Name.Length == 0 && p is not null; )
            {
                try { p = walker.GetParentElementBuildCache(p, _elementReq); } catch (Exception uiaEx) when (IsUia(uiaEx)) { break; }
                if (p is null) break;
                var pn = new ElementNode();
                Fill(p, pn);
                if (pn.Role == "window") break;
                if (pn.Name.Length > 0) { node.Name = pn.Name; node.Role = pn.Role; }
            }
            return node;
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { return null; }
    }

    /// <summary>
    /// The element under a screen point inside one window, also while other windows cover it (ElementFromPoint would
    /// return theirs). Walks down the children that contain the point, later siblings first (they paint on top); a
    /// sibling that leads nowhere useful (Slack lays an empty pane over its page) yields to the next one.
    /// Returns the innermost element on that path that <paramref name="prefer"/> accepts, else the innermost named one.
    /// </summary>
    public Entry? ElementAtIn(nint hwnd, int x, int y, Func<ElementNode, bool> prefer) => _exec.Run<Entry?>(hwnd, "point lookup", () =>
    {
        var reg = Registry(hwnd);
        var path = new List<IUIAutomationElement>();
        int budget = 300; // containers visited; zero-size wrappers make this a search, not a single descent
        bool Inside(IUIAutomationElement el)
        {
            var r = el.CachedBoundingRectangle;
            return x >= r.left && x < r.right && y >= r.top && y < r.bottom;
        }
        bool Preferred(IUIAutomationElement el)
        {
            var n = new ElementNode();
            Fill(el, n);
            return prefer(n);
        }
        // 2 = the path holds an element prefer accepts, 1 = only plain elements, 0 = nothing under the point.
        int Descend(IUIAutomationElement el, bool cached)
        {
            if (--budget < 0) return 0;
            IUIAutomationElementArray? kids;
            try { kids = cached ? el.GetCachedChildren() : el.FindAllBuildCache(TreeScope.TreeScope_Children, _uia.ControlViewCondition, _elementReq); }
            catch (Exception uiaEx) when (IsUia(uiaEx)) { return 0; }
            int start = path.Count;
            List<IUIAutomationElement>? plain = null;
            for (int i = (kids?.Length ?? 0) - 1; i >= 0; i--)
            {
                var k = kids!.GetElement(i);
                var r = k.CachedBoundingRectangle;
                bool empty = r.right <= r.left || r.bottom <= r.top;
                if (!empty && !Inside(k)) continue;
                path.Add(k);
                int got = Descend(k, false);
                if (got == 0 && !empty) got = 1;
                if (got == 1 && Preferred(k)) got = 2; // deeper levels already checked their own part
                if (got == 2) return 2;
                if (got == 1) plain ??= path.GetRange(start, path.Count - start);
                path.RemoveRange(start, path.Count - start);
            }
            if (plain is null) return 0;
            path.AddRange(plain); // nothing actionable under the point: the topmost plain element
            return 1;
        }
        try { Descend(_uia.ElementFromHandleBuildCache(hwnd, _childrenReq), true); }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { return null; }
        if (path.Count == 0) return null;
        var read = new List<Seen>();
        int b = int.MaxValue;
        foreach (var el in path) Convert(el, null, read, ref b, withChildren: false);
        var entries = reg.Commit(read, trim: false);
        return entries.LastOrDefault(e => prefer(e.Node)) ?? entries.LastOrDefault(e => e.Node.Name.Length > 0) ?? entries[^1];
    });

    /// <summary>Where the keyboard focus is right now relative to the element (live, not the snapshot's flag).</summary>
    public FocusPlace FocusOf(Entry e)
    {
        if (e.El is not { } el || e.Node.Src == ElementSource.Ocr) return FocusPlace.Unknown;
        try
        {
            if (el.CurrentHasKeyboardFocus != 0) return FocusPlace.Inside;
            var f = _uia.GetFocusedElement();
            if (f is null) return FocusPlace.Unknown;
            if (_uia.CompareElements(el, f) != 0) return FocusPlace.Inside;
            var role = e.Node.Role;
            // An open combo's list: aria-activedescendant puts the focus on the option in its popup. Only while it is
            // expanded: a closed combo with the focus on some list elsewhere (a dialog's file list) is not focused.
            if (role == "combo" && RoleOf(f.CurrentControlType) is "item" or "listitem" or "list"
                && el.GetCurrentPattern(Pat_ExpandCollapse) is IUIAutomationExpandCollapsePattern ec
                && ec.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Expanded)
                return FocusPlace.Inside;
            var walker = _uia.RawViewWalker;
            // Inside the target counts (a combo's edit, an editor's text, a list's focused item for key Down), except in
            // a pane, group or window: the keys would go to whichever field there holds the focus.
            if (role is not ("pane" or "group" or "window" or "custom"))
                for (var (x, i) = (walker.GetParentElement(f), 0); x is not null && i < 32; x = walker.GetParentElement(x), i++)
                    if (_uia.CompareElements(el, x) != 0) return FocusPlace.Inside;
            for (var (x, i) = (walker.GetParentElement(el), 0); x is not null && i < 32; x = walker.GetParentElement(x), i++)
                if (_uia.CompareElements(x, f) != 0) return FocusPlace.Container;
            return FocusPlace.Elsewhere;
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { return FocusPlace.Unknown; }
    }

    public ElementNode? FocusedElement(out nint hwnd)
    {
        hwnd = 0;
        try
        {
            var el = _uia.GetFocusedElementBuildCache(_elementReq);
            var node = new ElementNode();
            Fill(el, node);
            return node;
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { return null; }
    }

    // ---- Actions -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Invoke can block until a modal dialog it opened closes (WinForms, some Win32 proxies),
    /// so it runs off-thread; a timeout means "probably done, UI is busy".
    /// </summary>
    public bool Invoke(Entry e, int timeoutMs = 1500)
    {
        var p = Pattern<IUIAutomationInvokePattern>(e, Pat_Invoke);
        var t = Task.Run(() => p.Invoke());
        try
        {
            if (t.Wait(timeoutMs)) return true;
            return false;
        }
        // A provider timeout is "probably done, UI is busy" too: reporting it as retryable would invoke twice.
        catch (AggregateException ae) when (ae.InnerException is TimeoutException) { return false; }
        catch (AggregateException ae) when (ae.InnerException is { } ce && IsUia(ce)) { throw Map(ce, $"invoke e{e.Node.Id}"); }
    }

    public void SetValue(Entry e, string value)
    {
        try { Pattern<IUIAutomationValuePattern>(e, Pat_Value).SetValue(value); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, $"set_value e{e.Node.Id}"); }
    }

    public string? CurrentValue(Entry e)
    {
        if (e.Node.Src == ElementSource.Ocr) return null; // its text is its Name
        try { return Live(e).GetCurrentPropertyValue(P_Value) as string; }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { return null; }
    }

    const int Pat_LegacyIAccessible = 10018;

    /// <summary>The MSAA default action's verb (localized: "Press", "Нажать"), or null without one.</summary>
    public string? DefaultAction(Entry e)
    {
        if (e.Node.Src == ElementSource.Ocr) return null;
        try
        {
            return Live(e).GetCurrentPattern(Pat_LegacyIAccessible) is IUIAutomationLegacyIAccessiblePattern p
                && p.CurrentDefaultAction is { Length: > 0 } verb ? verb : null;
        }
        catch (Exception ex) when (IsUia(ex)) { return null; }
    }

    /// <summary>
    /// IAccessible::accDoDefaultAction through the MSAA bridge: a press without the mouse. False when it did not return
    /// in time (a modal dialog it opened blocks the call), like <see cref="Invoke"/>: never retried.
    /// </summary>
    public bool DoDefaultAction(Entry e, int timeoutMs = 1500)
    {
        var p = Pattern<IUIAutomationLegacyIAccessiblePattern>(e, Pat_LegacyIAccessible);
        var t = Task.Run(() => p.DoDefaultAction());
        try { return t.Wait(timeoutMs); }
        catch (AggregateException ae) when (ae.InnerException is TimeoutException) { return false; }
        catch (AggregateException ae) when (ae.InnerException is { } ce && IsUia(ce)) { throw Map(ce, $"default action e{e.Node.Id}"); }
    }

    public void Toggle(Entry e) => Do(e, () => Pattern<IUIAutomationTogglePattern>(e, Pat_Toggle).Toggle(), "toggle");
    public void Expand(Entry e) => Do(e, () => Pattern<IUIAutomationExpandCollapsePattern>(e, Pat_ExpandCollapse).Expand(), "expand");
    public void Collapse(Entry e) => Do(e, () => Pattern<IUIAutomationExpandCollapsePattern>(e, Pat_ExpandCollapse).Collapse(), "collapse");
    public void Select(Entry e) => Do(e, () => Pattern<IUIAutomationSelectionItemPattern>(e, Pat_SelectionItem).Select(), "select");
    public void Focus(Entry e) => Do(e, () => Live(e).SetFocus(), "focus");

    public bool TryScrollIntoView(Entry e)
    {
        try
        {
            if (Live(e).GetCurrentPattern(Pat_ScrollItem) is IUIAutomationScrollItemPattern p) { p.ScrollIntoView(); return true; }
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { }
        return false;
    }

    /// <summary>
    /// Scrolls when the element can move that way. Scrolled: at least one step moved (a provider refusing a later one,
    /// UIA_E_INVALIDOPERATION as InvalidOperationException, ends it there: never scrolled twice). AtEnd: it scrolls that
    /// way but is at its end. None: it cannot, or refused at once, for the caller to try further up or the wheel.
    /// </summary>
    public ScrollResult TryScrollBy(Entry e, int dy, int dx)
    {
        try
        {
            if (Live(e).GetCurrentPattern(Pat_Scroll) is not IUIAutomationScrollPattern p) return ScrollResult.None;
            double vp = p.CurrentVerticalScrollPercent, hp = p.CurrentHorizontalScrollPercent;
            if (dy != 0 && (p.CurrentVerticallyScrollable == 0 || vp < 0)) return ScrollResult.None;
            if (dx != 0 && (p.CurrentHorizontallyScrollable == 0 || hp < 0)) return ScrollResult.None;
            bool vEnd = dy == 0 || (dy > 0 ? vp >= 100 : vp <= 0), hEnd = dx == 0 || (dx > 0 ? hp >= 100 : hp <= 0);
            if (vEnd && hEnd) return ScrollResult.AtEnd;
            var v = dy > 0 ? ScrollAmount.ScrollAmount_SmallIncrement : dy < 0 ? ScrollAmount.ScrollAmount_SmallDecrement : ScrollAmount.ScrollAmount_NoAmount;
            var h = dx > 0 ? ScrollAmount.ScrollAmount_SmallIncrement : dx < 0 ? ScrollAmount.ScrollAmount_SmallDecrement : ScrollAmount.ScrollAmount_NoAmount;
            int done = 0;
            for (int i = 0; i < Math.Max(Math.Abs(dy), Math.Abs(dx)); i++)
            {
                try { p.Scroll(i < Math.Abs(dx) ? h : ScrollAmount.ScrollAmount_NoAmount, i < Math.Abs(dy) ? v : ScrollAmount.ScrollAmount_NoAmount); }
                catch (Exception ex) when (ex is InvalidOperationException || IsUia(ex)) { break; }
                done++;
            }
            return done > 0 ? ScrollResult.Scrolled : ScrollResult.None;
        }
        catch (Exception ex) when (ex is UcaException or InvalidOperationException || IsUia(ex)) { return ScrollResult.None; }
    }

    public (int X, int Y)? ClickablePoint(Entry e)
    {
        try
        {
            if (Live(e).GetClickablePoint(out var pt) != 0) return (pt.x, pt.y);
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { }
        return null;
    }

    /// <summary>Text content via TextPattern (editors, documents), falling back to Value and Name.</summary>
    public string ReadText(Entry e, int max)
    {
        try
        {
            if (Live(e).GetCurrentPattern(Pat_Text) is IUIAutomationTextPattern tp)
                return tp.DocumentRange.GetText(max) ?? "";
        }
        catch (Exception uiaEx) when (IsUia(uiaEx)) { }
        return CurrentValue(e) ?? e.Node.Name;
    }

    /// <summary>
    /// Only the on-screen part of a document/editor (TextPattern visible ranges): a long chat or page costs what the
    /// window shows, not its whole history. Null when the element is gone, is a password field or has no TextPattern.
    /// </summary>
    public string? ReadVisibleText(nint hwnd, int id, int max)
    {
        if (Registry(hwnd).Get(id) is not { El: { } el } e || e.Node.Has(ElementFlags.Password) || e.Node.Src == ElementSource.Ocr) return null;
        try
        {
            if (el.GetCurrentPattern(Pat_Text) is not IUIAutomationTextPattern tp) return null;
            var ranges = tp.GetVisibleRanges();
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < ranges.Length && sb.Length < max; i++)
            {
                var t = ranges.GetElement(i).GetText(max - sb.Length);
                if (string.IsNullOrEmpty(t)) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t);
            }
            return sb.ToString();
        }
        catch (Exception ex) when (IsUia(ex)) { return null; }
    }

    T Pattern<T>(Entry e, int id) where T : class
    {
        object? p;
        try { p = Live(e).GetCurrentPattern(id); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, $"e{e.Node.Id}"); }
        return p as T ?? throw new UcaException(ErrorCodes.NotInteractable, $"e{e.Node.Id} {e.Node.Role} does not support {typeof(T).Name[13..^7]}");
    }

    static void Do(Entry e, Action a, string what)
    {
        try { a(); }
        catch (Exception ex) when (IsUia(ex)) { throw Map(ex, $"{what} e{e.Node.Id}"); }
    }

    /// <summary>
    /// Failures of a cross-process UIA call. The CLR turns UIA_E_TIMEOUT (0x80131505) into TimeoutException and
    /// E_ACCESSDENIED into UnauthorizedAccessException, not COMException: all three are UIA errors here.
    /// </summary>
    static bool IsUia(Exception ex) => ex is COMException or TimeoutException or UnauthorizedAccessException;

    static UcaException Map(Exception ex, string what) => (uint)ex.HResult switch
    {
        0x80040201 => new UcaException(ErrorCodes.StaleRef, $"{what}: element no longer exists; call observe"),
        0x80040200 => new UcaException(ErrorCodes.NotInteractable, $"{what}: element is disabled"),
        0x80131505 => new UcaException(ErrorCodes.AppHung, $"{what}: app did not answer UI Automation in time (it may still do it: observe before retrying)", retryable: true),
        0x80070005 => new UcaException(ErrorCodes.ElevatedTarget, $"{what}: access denied (app runs as administrator?)"),
        _ => new UcaException(ErrorCodes.ActionFailed, $"{what}: UIA error 0x{ex.HResult:X8} {ex.Message}"),
    };

    // ---- Control types -----------------------------------------------------------------------------------------

    static readonly string[] RoleNames =
    [
        "button", "calendar", "check", "combo", "edit", "link", "image", "item", "list", "menu", "menubar", "menuitem",
        "progress", "radio", "scrollbar", "slider", "spinner", "status", "tab", "tabitem", "text", "toolbar", "tooltip",
        "tree", "treeitem", "custom", "group", "thumb", "grid", "row", "doc", "split", "window", "pane", "header",
        "headeritem", "table", "titlebar", "separator", "zoom", "appbar",
    ];

    static string RoleOf(int controlType)
    {
        int i = controlType - 50000;
        return i >= 0 && i < RoleNames.Length ? RoleNames[i] : "custom";
    }

    static int? ControlTypeOf(string role)
    {
        int i = Array.IndexOf(RoleNames, role);
        return i >= 0 ? 50000 + i : null;
    }

    // ---- Diagnostics -------------------------------------------------------------------------------------------

    public static int Count(ElementNode n) => 1 + n.Children.Sum(Count);

    public static long Ms(Stopwatch sw) => sw.ElapsedMilliseconds;
}
