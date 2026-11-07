using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Uca.Core;
using Uca.Windows;
using UiaEntry = Uca.Core.ElementRegistry<Interop.UIAutomationClient.IUIAutomationElement>.Entry;

namespace Uca.Host;

public sealed partial class Agent
{
    static readonly HashSet<string> InputActions =
    [
        "click", "double_click", "right_click", "hover", "type", "set_value", "key", "toggle", "expand", "collapse",
        "select", "focus", "invoke", "scroll", "drag", "window", "launch", "navigate", "tab", "eval",
    ];

    // ---- act ---------------------------------------------------------------------------------------------------

    public async Task<string> Act(Session s, JsonElement a, CancellationToken ct)
    {
        try
        {
            var line = await ActCore(s, a, leaseHeld: false, ct);
            return line + "\n" + await Effects(s, ct) + SafeDelta(s);
        }
        finally { MinimizeRestored(); } // after the effects were read: a minimized window shows none
    }

    /// <param name="acted">A plan step's recorder: told the target and risk once the action was done.</param>
    /// <param name="noView">A retry attempt: a failure gets no fresh view (the attempt's output is not shown).</param>
    async Task<string> ActCore(Session s, JsonElement a, bool leaseHeld, CancellationToken ct, Action<Target, Risk>? acted = null, bool noView = false)
    {
        var sw = Stopwatch.StartNew();
        var action = A.Str(a, "action") ?? throw new UcaException(ErrorCodes.BadArgs, "action is required");
        if (!InputActions.Contains(action)) throw new UcaException(ErrorCodes.BadArgs, $"unknown action '{action}'");
        if (Ui.ControlDisabled)
            throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");

        if (!leaseHeld && !await _lease.WaitAsync(TimeSpan.FromSeconds(20), ct))
            throw new UcaException(ErrorCodes.Busy, "another UCA action is running", retryable: true);
        if (!leaseHeld) { NoteUserWindow(); _userStopped = false; }
        string label = action;
        string? app = null, title = null; // title: the window's or tab's, for the tray's recent actions (P2.T17)
        string? failed = "ошибка"; // null once the action succeeded
        var risk = Risk.R1;
        nint resolved = 0; // the window the step was found to be on, for a fresh view on failure
        Ui.SetBusy(true);
        (_approved, _approvedOnFocus, _recheck) = (null, false, null);
        try
        {
            var target = A.Str(a, "target");
            bool tabTarget = IsTabRef(target, out var tabRef);
            // navigate on a browser window: through its extension tab when one covers it, else its address field.
            bool windowNav = false;
            if (action == "navigate" && !tabTarget && target is not null && Ref.TryParse(target, out var wr) && wr.Scope == 'w')
            {
                if (Windows.Describe(Windows.HandleOf(wr.ScopeRef)) is { } bw && CoveringTab(bw) is { } covering)
                    (target, tabRef, tabTarget) = (covering.Ref, Ref.Parse(covering.Ref), true);
                else windowNav = true;
            }
            if (tabTarget || !windowNav && action is "navigate" or "tab" or "eval")
            {
                label = target ?? action;
                s.LastActWindow = 0;
                if (target is not null) s.LastActTab = tabRef.ScopeId; // without a target ActBrowser picks the tab (and may reuse this one)
                if (target is not null) try { var tab = Browser.Tab(tabRef.ScopeId); app = $"{tab.Browser}:{HostOf(tab.Url)}"; title = tab.Title; } catch (UcaException) { }
                Ui.SetCurrent(action, app);
                var (bvia, bextra, brisk) = await ActBrowser(s, action, a, target is null ? null : tabRef, ct);
                risk = brisk;
                if (A.Obj(a, "expect") is { } bexp) { await WaitFor(s, bexp, ExpectMs(a), ct, firstMiss: ClosePlanQuiet); bextra += " expect=ok"; }
                Log(s, "act", label, sw, extra: new() { ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["via"] = bvia });
                failed = null;
                return $"ok {action} {label} via={bvia} {sw.ElapsedMilliseconds}ms{bextra}";
            }
            var t = Resolve(s, action, a);
            resolved = t.Hwnd;
            label = t.Label;
            app = t.Window?.App;
            title = t.Window?.Title;
            (_stepWindow, _stepPid) = (t.Hwnd, t.Window?.Pid ?? 0); // what a plan burst joins by (P2.T19)
            Ui.SetCurrent(action, app);
            NoteWindow(t.Window);
            Ui.WatchElements(t.Window); // Chromium/Firefox: its element events settle the effects (P1.T19/T7)
            _snapshots.Drop(t.Hwnd); // its next observe reads it live (P2.T7)
            s.LastActWindow = t.Hwnd;
            s.LastActElement = (t.Picked ?? t.Element)?.Node.Id ?? 0; // where a window's surroundings are read from (P1.T7)
            s.LastActTab = 0;
            if (t.Element?.Node.Has(ElementFlags.Password) == true) s.Secret = true;
            if (RiskClassifier.BlindPress(action, t.Element is not null, t.Point is not null))
                throw new UcaException(ErrorCodes.BadArgs,
                    $"{action} on a bare window would press its centre unjudged; use an element ref (observe {t.Window?.Id}) or at:[x,y]");
            // A drag that ends on the element it started from is a press+release on it: judge it as a click.
            risk = await Gate(s, action == "drag" && DragEndsOnSource(a, t) ? "click" : action, a, t, ct);
            // The user may have taken minutes to answer: pixels the dialog described are read again before acting.
            if (risk == Risk.R3 && t.OcrId is int oid) t = OcrStillApproved(t, oid);
            if (_approved is { } ok)
            {
                Recheck(ok, t); // the background (pattern) paths act right away
                _recheck = () => { Recheck(ok, t); return Task.CompletedTask; }; // a burst first waits for the user to go idle
            }
            long actStart = Environment.TickCount64, signalBefore = Ui.Elements.LastSignalIn(t.Hwnd);
            var (via, extra) = await Perform(s, action, a, t, risk, ct);
            s.ActedAt = Environment.TickCount64; // what the effects' settle clock counts from
            s.SettlePlain = SettleClock.Streaming(signalBefore, actStart); // its events were already flowing: no tell
            acted?.Invoke(t, risk);
            if (_userStopped) extra += " (the user pressed Esc during this step: stop and ask them)";
            if (A.Obj(a, "expect") is { } exp)
            {
                await WaitFor(s, exp, ExpectMs(a), ct, firstMiss: ClosePlanQuiet); // under the lease either way
                extra += " expect=ok";
            }
            Log(s, "act", label, sw, extra: new() { ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["via"] = via });
            failed = null;
            return $"ok {action} {label} via={via} {sw.ElapsedMilliseconds}ms{extra}";
        }
        catch (OperationCanceledException)
        {
            failed = "CANCELLED";
            throw;
        }
        catch (UcaException ex)
        {
            ClosePlan(null); // before the fresh view below: nothing more runs while a plan burst holds the user's input
            failed = ex.Code;
            Log(s, "act", label, sw, ok: false, code: ex.Code, extra: new()
            {
                ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(),
                ["msg"] = Format.Clip(JournalRedact.Text(ex.Message, JournalRedact.HiddenIn(a.GetRawText()), s.Secret), 300),
            });
            // A ref that went stale: the window as it is, so the agent retries from there instead of a second observe (P1.T8).
            if (ex.Code == ErrorCodes.StaleRef && ex.View is null && !noView && FreshView(s, action, a, resolved) is { } view)
                throw ex.WithView(view);
            throw;
        }
        finally
        {
            _recheck = null;
            // An act that reached no burst of its own (a pattern call, a field) keeps the plan's open only for a next step
            // that joins it there (P2.T19).
            if (Plan.Current is not null && !KeepFor(_stepPid)) ClosePlan(null);
            (_stepWindow, _stepPid) = (0, 0);
            Input.EndAction();
            Ui.Recent.Add(new(DateTime.Now, action, app, title, Ok: failed is null, Code: failed));
            Ui.SetBusy(false);
            if (!leaseHeld)
            {
                NoteUserWindow(end: true);
                _lease.Release();
            }
        }
    }

    static int ExpectMs(JsonElement a) => Math.Clamp(A.Int(a, "timeoutMs") ?? 5000, 0, 300_000);

    Target Resolve(Session s, string action, JsonElement a)
    {
        var t = ResolveCore(s, action, a);
        if (t.Element is not null) s.RefWindows.TryAdd(t.Hwnd, 0); // its eN is in this result's label
        if (t.Element is { } fe && IsField(fe.Node))
        {
            if (InnerField(t.Hwnd, fe) is { } inner) t = t with { Element = inner, Picked = fe, Label = $"{t.Label} → inner e{inner.Node.Id}" };
            s.Field = (t.Hwnd, t.Element!.Node.Id);
        }
        else if (t.Element is not null || t.Point is not null) s.Field = default;
        return t;
    }

    const int FreshViewLines = 15;

    /// <summary>
    /// The step's window read now: the stale element's surroundings when it is still there, else the window's head, at
    /// most 15 lines as refs valid in this session (an error stays near its ~300-token budget). Its window is the one
    /// the step resolved to, or the one its ref or selector names; never a guess (browser actions, capture refs). Once
    /// per window per tool call. The window's baseline is kept (the agent saw only these lines); a window without one
    /// gets this read. Null when there is nothing safe to read (gone, minimized, hidden, hung, elevated, UCA's own).
    /// </summary>
    string? FreshView(Session s, string action, JsonElement a, nint resolved)
    {
        try
        {
            if (action is "navigate" or "tab" or "eval" or "launch") return null;
            var target = A.Str(a, "target");
            nint hwnd = resolved;
            int elem = 0;
            if (target is not null && Ref.TryParse(target, out var r))
            {
                if (r.Scope != 'w') return null; // a tab or a capture: no desktop window to read
                if (hwnd == 0) hwnd = Windows.HandleOf(r.ScopeRef);
                if (r.Item == 'e') elem = r.ItemId;
            }
            else if (hwnd == 0 && A.Obj(a, "window") is { } w && WindowSelector.FromJson(w) is { } sel) hwnd = (nint)FindWindow(sel).Handle;
            if (hwnd == 0 || Windows.Describe(hwnd) is not { } info || info.Has(WindowFlags.Minimized) || info.Has(WindowFlags.Elevated)
                || info.Has(WindowFlags.Hidden) || WindowService.IsOwn(hwnd) || Windows.IsHung(hwnd)) return null;
            if (!NoteViewed(hwnd)) return null;
            // Settled: a Chromium window whose tree was just torn down (a usual cause of a stale ref) is read whole again.
            var root = Uia.SnapshotSettled(hwnd, info.ClassName, info.Bounds);
            if (s.WinLines.ContainsKey(hwnd)) s.RefWindows.TryAdd(hwnd, 0);
            else RememberWindow(s, hwnd, root, info);
            var text = Format.Tree(Format.Around(root, elem), new TreeOptions(MaxItems: FreshViewLines, Viewport: info.Bounds)).Text;
            return text.Length == 0 ? null : $"{info.Id} now:\n" + Format.Untrusted("ui", text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; } // never masks the step's own error
    }

    /// <summary>
    /// A text field wrapping another one (Telegram's InputField around its editor): the wrapper silently ignores
    /// SetValue, so typing would fall back to the slow clipboard burst. The inner field does the editing.
    /// </summary>
    UiaEntry? InnerField(nint hwnd, UiaEntry e)
    {
        var inner = Uia.Find(hwnd, new Selector { Role = "edit" }, e.Node.Id, limit: 5).LastOrDefault(IsField);
        return inner is null ? null : Uia.Resolve(hwnd, inner.Id);
    }

    Target ResolveCore(Session s, string action, JsonElement a)
    {
        if (action == "launch")
        {
            // Outside any burst: a Start-menu lookup may take seconds, and the gate must judge this very plan.
            var app = A.Str(a, "app") ?? throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
            var plan = Windows.ResolveLaunch(app, A.Str(a, "args"));
            var label = plan.Entry is { } entry && entry != app ? $"\"{app}\" → \"{entry}\"" : $"\"{app}\"";
            return new Target(0, null, null, null, label) { Launch = plan };
        }

        var target = A.Str(a, "target");
        var winSel = A.Obj(a, "window") is { } w ? WindowSelector.FromJson(w) : null;
        var query = A.Obj(a, "query") is { } q ? Selector.FromJson(q) : null;
        var at = A.Ints(a, "at");

        // Capture-relative targets: c7 + at, or OCR line c7.o3.
        if (target is not null && target.StartsWith('c') && Ref.TryParse(target, out var cr) && cr.Scope == 'c')
        {
            var cap = Capture.Get(cr.ScopeId);
            Windows.Displays.Check(cap.Display, $"c{cap.Id}");
            (int X, int Y) p;
            string? ocrText = null;
            if (cr.Item == 'o')
            {
                var line = cap.Lines.FirstOrDefault(l => l.Id == cr.ItemId)
                           ?? throw new UcaException(ErrorCodes.StaleRef, $"{target} not found (capture with ocr:true)");
                p = line.Bounds.Center;
                ocrText = line.Text;
            }
            else if (at is { Length: 2 }) p = cap.ToScreen(at[0], at[1]);
            else throw new UcaException(ErrorCodes.BadArgs, $"{target} needs at:[x,y] (image pixels) or an OCR ref like {target}.o1");
            // A window capture keeps its window: the point belongs to it even if another window covers it now, and
            // follows it if it moved since the capture.
            (nint, Rect)? anchor = null;
            if (cap.Hwnd != 0)
            {
                var live = WindowService.LiveBounds(cap.Hwnd);
                p = Displays.Follow(p, cap.WindowBounds, live, $"c{cap.Id}"); // refuses a closed or minimized window
                anchor = (cap.Hwnd, live.GetValueOrDefault());
            }
            var hw = cap.Hwnd != 0 ? cap.Hwnd : WindowService.WindowAt(p.X, p.Y);
            var hwInfo = Windows.Describe(hw);
            NotOwnWindow(hwInfo);
            if (action != "read") { VirtualDesktops.RefuseAct(hwInfo); TrayWindows.RefuseAct(hwInfo); }
            return PointTarget(action, a, hw, hwInfo, p, $"{target}@({p.X},{p.Y})") with { PointText = ocrText, Display = cap.Display, Anchor = anchor };
        }

        nint hwnd;
        int? elem;
        if (target is null && winSel is null && query is null && at is null)
        {
            // Keys/text go to the window this session works with, never to whatever happens to have focus; into the
            // text field it picked last, if any.
            hwnd = SessionWindow(s);
            elem = null;
            if (s.Field.Hwnd == hwnd)
                try { elem = Uia.Resolve(hwnd, s.Field.Id).Node.Id; }
                catch (UcaException) { s.Field = default; }
        }
        else (hwnd, elem) = ResolveScope(s, target, winSel);

        var info = Windows.Describe(hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, "window closed");
        if (info.Has(WindowFlags.Elevated))
            throw new UcaException(ErrorCodes.ElevatedTarget, $"{info.Id} {info.App} runs as administrator; UCA cannot control it (by design)");
        NotOwnWindow(info);
        if (action != "read") { VirtualDesktops.RefuseAct(info); TrayWindows.RefuseAct(info); } // plan read steps resolve through here too
        else TrayWindows.RefuseRead(info);

        if (query is not null)
        {
            var hits = Uia.Find(hwnd, query, elem, limit: 20);
            if (hits.Count == 0 && query.Nth is null) NotFoundWithNearest(hwnd, query, elem, info);
            var hit = query.PickOne(hits, info.Id);
            elem = hit.Id;
        }

        if (elem is int eid)
        {
            var e = Uia.Resolve(hwnd, eid);
            // An OCR line is pixels: re-read before acting, then a click at its fresh spot. Its label carries no text
            // (labels reach the journal); the gate still judges that text.
            if (e.Node.Src == ElementSource.Ocr && action != "read")
            {
                var (p, seen) = VerifyOcr(hwnd, info, eid);
                return PointTarget(action, a, hwnd, info, p, $"{info.Id}.e{eid} ocr@({p.X - info.Bounds.X},{p.Y - info.Bounds.Y})")
                    with { PointText = seen, OcrId = eid, Display = Windows.Displays.Current().Version, Anchor = (hwnd, info.Bounds) };
            }
            var lbl = e.Node.Src == ElementSource.Ocr ? $"{info.Id}.e{eid} ocr"
                : $"{info.Id}.e{eid} {e.Node.Role} \"{Format.Clip(e.Node.Name, 40)}\"" + (e.Rebound ? " (rebound)" : "");
            e.Rebound = false;
            return new Target(hwnd, info, e, null, lbl);
        }
        if (at is { Length: 2 })
        {
            var p = (info.Bounds.X + at[0], info.Bounds.Y + at[1]);
            return PointTarget(action, a, hwnd, info, p, $"{info.Id}@({at[0]},{at[1]})")
                with { Display = Windows.Displays.Current().Version, Anchor = (hwnd, info.Bounds) };
        }
        return new Target(hwnd, info, null, null, $"{info.Id} \"{Format.Clip(info.Title, 40)}\"");
    }

    /// <summary>
    /// A point is matched to the UI Automation element under it in its window (works while covered). A button or a
    /// text field there is then handled like its ref: in the background, without the real cursor.
    /// </summary>
    Target PointTarget(string action, JsonElement a, nint hwnd, WindowInfo? info, (int X, int Y) p, string label)
    {
        // Always ask what is under the point: method:"input" only decides how to act, never whether to check. A hung
        // app is not asked (each UIA call would wait seconds); the action itself then fails as APP_HUNG.
        var hit = hwnd != 0 && info is not null && !info.Has(WindowFlags.Elevated) && !Windows.IsHung(hwnd)
            ? Uia.ElementAtIn(hwnd, p.X, p.Y, n => ClicksInBackground(n) || IsField(n)) : null;
        if (A.Str(a, "method") != "input" && hit is { } h
            && (action == "click" && ClicksInBackground(h.Node) || action is "click" or "focus" or "type" or "set_value" && IsField(h.Node)))
            return new Target(hwnd, info, h, p, $"{label} → {info!.Id}.e{h.Node.Id} {h.Node.Role} \"{Format.Clip(h.Node.Name, 40)}\"");
        return new Target(hwnd, info, null, p, label) { AtPoint = hit?.Node };
    }

    /// <summary>UCA's own windows (the confirmation and policy dialogs) are never targets: not even moved or resized.</summary>
    static void NotOwnWindow(WindowInfo? info)
    {
        if (info is not null && info.Pid == Environment.ProcessId)
            throw new UcaException(ErrorCodes.NotInteractable, $"{info.Id} is UCA's own window; only the user acts on it");
    }

    /// <summary>A drag whose destination lies on its own source element (or within a few pixels of its point).</summary>
    bool DragEndsOnSource(JsonElement a, Target t)
    {
        try
        {
            var to = DragDestination(a, t);
            if (t.Element is { Node.Bounds: { IsEmpty: false } b }) return b.Contains(to.X, to.Y);
            return t.Point is { } p && Math.Abs(p.X - to.X) + Math.Abs(p.Y - to.Y) <= 8;
        }
        catch (UcaException) { return false; } // a bad destination fails later with its own message
    }

    /// <summary>Clicks that Perform runs through a pattern (keep in sync with its background cases).</summary>
    internal static bool ClicksInBackground(ElementNode n) =>
        n.Has(ElementFlags.CanInvoke) && n.Role is "button" or "menuitem" or "link" or "split"
        || n.Has(ElementFlags.CanToggle) && n.Role is "check" or "radio"
        || n.Has(ElementFlags.CanSelect) && n.Role is "tabitem" or "radio";

    internal static bool IsField(ElementNode n) =>
        n.Role == "edit" && n.Has(ElementFlags.CanValue) && !n.Has(ElementFlags.ReadOnly) && !n.Has(ElementFlags.Password);

    /// <summary>Risk check; R3 blocks until the user physically clicks "Разрешить".</summary>
    async Task<Risk> Gate(Session s, string action, JsonElement a, Target t, CancellationToken ct)
    {
        if (action == "launch")
        {
            // Judge what will really start (the resolved file, script, link or Start-menu entry), not the name typed.
            var plan = t.Launch ?? throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
            return await Confirm(plan.Context(), t.Label, null, ct);
        }
        // The focused element counts only if it is in the target window; otherwise it is the user's own (the target's
        // focus is checked again inside the burst, once its window is in front: GuardFocus).
        var focused = t.Element is null && action is "type" or "key" && t.Hwnd != 0 && WindowService.Foreground() == t.Hwnd
            ? Uia.FocusedElement(out _) : null;
        // A screen point has no name of its own: ask UI Automation what is under it, so a "Send" button clicked by
        // coordinates is still recognised as sending. An OCR line adds the text seen there, which may only raise the risk.
        var atPoint = t.Element is null && t.Point is not null ? t.AtPoint : null;
        var pointName = atPoint?.Name ?? "";
        var ctx = new ActionContext
        {
            Action = action,
            App = t.Window?.App,
            WindowTitle = t.Window?.Title,
            Host = HostOfWindow(t.Window),
            Role = t.Element?.Node.Role ?? atPoint?.Role ?? focused?.Role,
            Name = t.Element?.Node.Name ?? (t.Point is not null ? pointName : focused?.Name),
            Keys = A.Str(a, "keys"),
            Text = A.Str(a, "text") ?? A.Str(a, "value"),
            Op = A.Str(a, "op"),
            TargetIsPassword = (t.Element?.Node ?? atPoint ?? focused)?.Has(ElementFlags.Password) ?? false,
            ByPoint = t.Element is null && t.Point is not null,
            OcrText = t.PointText,
        };
        if (ctx.TargetIsPassword && action is "type" or "set_value") s.Secret = true;
        var risk = await Confirm(ctx, t.Label, focused?.Value, ct, TabOfWindow(t.Window)?.Url);
        _approvedOnFocus = _approved is not null && focused is not null && t.Point is null; // a point names its own target
        // An Enter into a page field submits its form through the form's button: judged like a click on it, as in tabs
        // (JudgeSubmit). Known only where the extension shows the window; without it the form is not visible here.
        if (PressesEnter(action, ctx) && TabOfWindow(t.Window) is { } wtab && await SubmitOfWindowField(wtab, t, ct) is { } submit)
            JudgeSubmit(ctx, submit, t.Label, risk == Risk.R3 ? RiskClassifier.Classify(ctx).Kind : null);
        return risk;
    }

    static bool PressesEnter(string action, ActionContext c) =>
        action == "type" && (c.Text ?? "").Contains('\n')
        || action == "key" && KeySyntax.Parse(c.Keys ?? "").Any(k => k.Key == "enter");

    /// <summary>
    /// The button an Enter typed through UI Automation into a browser window's page would press, asked of the extension
    /// tab that shows it: the focused element's for keys, else the one page field of the target's name. Null: none, or
    /// not known (a field the page holds twice, the browser's own address field, no answer).
    /// </summary>
    async Task<string?> SubmitOfWindowField(TabInfo tab, Target t, CancellationToken ct)
    {
        int tabRef = int.Parse(tab.Ref[1..]);
        try
        {
            // The tab matched by title must be this window's page (its address field names the tab's host), as for observe.
            if (t.Window is null || BrowserUia.HostOf(BrowserChromeOf(t.Window).Bar) is not { } host || host != BrowserUia.HostFromAddress(tab.Url))
                return null;
            if (t.Element is null)
            {
                // Keys go to the browser's focus: the address field (a URL typed there) is no page field.
                if (WindowService.Foreground() == t.Hwnd && Uia.FocusedElement(out _) is { } uf && BrowserUia.IsAddressBar(uf)) return null;
                return A.Str(await Browser.Page(tabRef, "focused", new { }, ct, BurstPageMs), "submit");
            }
            if (t.Element.Node.Role != "edit" || t.Element.Node.Name.Length == 0) return null;
            var found = await Browser.Page(tabRef, "find", new { sel = new { role = "edit", name = t.Element.Node.Name }, max = 3 }, ct, BurstPageMs);
            var ids = A.Get(found, "ids") is { ValueKind: JsonValueKind.Array } arr ? arr.EnumerateArray().Select(x => x.GetInt32()).ToList() : [];
            if (ids.Count != 1) return null;
            return A.Str(await Browser.Page(tabRef, "describe", new { id = ids[0] }, ct, BurstPageMs), "submit");
        }
        catch (UcaException) { return null; }
    }

    /// <summary>The context the user approved in the dialog during the current act (null: none was shown). One act runs at a time (_lease).</summary>
    ActionContext? _approved;
    string? _approvedUrl;
    /// <summary>The approval named the element that had the focus: the burst checks it still has it (GuardFocus).</summary>
    bool _approvedOnFocus;
    /// <summary>
    /// The re-check of an approved act, run again by ForegroundAsync after its wait for the user to go idle (up to 90 s,
    /// and the approving click itself is activity): the chat or tab may have been switched meanwhile.
    /// </summary>
    Func<Task>? _recheck;

    /// <summary>
    /// Right before Perform, after a dialog: the window, its page and the element are read again and must still be
    /// what the user approved. A new message may have switched the chat while they decided; then nothing is done.
    /// </summary>
    void Recheck(ActionContext ok, Target t)
    {
        if (t.Launch is not null || t.Hwnd == 0) return; // a launch runs the very plan the dialog showed: nothing on screen to re-read
        var where = t.Window?.Id ?? t.Label;
        if (Windows.Describe(t.Hwnd) is not { } w) { ThrowIfStale("the window closed", where); return; }
        var tab = TabOfWindow(w);
        // Host asked the same way as the gate did: without the extension it comes from the address field (UIA).
        var now = ok with { App = w.App, WindowTitle = w.Title, Host = HostOfWindow(w) };
        if (t.Element is { } e)
        {
            var n = Uia.Resolve(t.Hwnd, e.Node.Id).Node; // refreshes the cached name; an element that is gone is STALE_REF
            now = now with { Role = n.Role, Name = n.Name, TargetIsPassword = n.Has(ElementFlags.Password) };
        }
        else if (t.Point is { } p && t.AtPoint is not null)
        {
            // Asked the same way as the gate did (PointTarget); OCR text comes from the capture and cannot be re-read.
            var n = Uia.ElementAtIn(t.Hwnd, p.X, p.Y, x => ClicksInBackground(x) || IsField(x))?.Node;
            now = now with
            {
                Role = n?.Role, Name = string.Join(' ', new[] { n?.Name, t.PointText }.Where(x => !string.IsNullOrWhiteSpace(x))),
                TargetIsPassword = n?.Has(ElementFlags.Password) ?? false,
            };
        }
        ThrowIfStale(ConfirmContext.Stale(ok, now, _approvedUrl, tab?.Url), where);
    }

    static void ThrowIfStale(string? why, string where)
    {
        if (why is null) return;
        throw new UcaException(ErrorCodes.ConfirmationStale,
            $"approved, but in {where} {why} while the user was deciding; nothing was done. Observe again, then repeat the action to ask the user anew");
    }

    /// <summary>
    /// Keys or text sent without a named element go to whatever has the focus once the target window is in front.
    /// The gate could not see that element beforehand (another window was active), so it is judged here, inside the
    /// burst, right before the input: if it turns out to need the user's OK that was not given, nothing is sent.
    /// </summary>
    /// <param name="focusMoved">Earlier keys (Tab, arrows) moved the focus: even a targeted element no longer has it.</param>
    void GuardFocus(Session s, Target t, string action, string? keys, string? text, Risk approved, bool focusMoved = false)
    {
        if (approved == Risk.R3)
        {
            // Approved on the element that had the focus then: it must still have it, or the keys go somewhere unseen.
            // An unreadable focus counts as changed.
            if (_approved is { } ok && _approvedOnFocus && !focusMoved)
                ThrowIfStale(Uia.FocusedElement(out _) is { } now
                        ? ConfirmContext.Stale(ok, ok with { Role = now.Role, Name = now.Name, TargetIsPassword = now.Has(ElementFlags.Password) })
                        : "the focused element could not be read",
                    t.Window?.Id ?? t.Label);
            return;
        }
        if (t.Element is not null && !focusMoved) return;
        if (Uia.FocusedElement(out _) is not { } f) return;
        var ctx = new ActionContext
        {
            Action = action, App = t.Window?.App, WindowTitle = t.Window?.Title, Host = HostOfWindow(t.Window),
            Role = f.Role, Name = f.Name, Keys = keys, Text = text, TargetIsPassword = f.Has(ElementFlags.Password),
        };
        if (ctx.TargetIsPassword && action is "type" or "set_value") s.Secret = true; // its text must not reach the journal
        var v = RiskClassifier.Classify(ctx);
        if (v.Risk < Risk.R3 || AllowedByPolicy(ctx, v)) return;
        throw new UcaException(ErrorCodes.FocusLost,
            $"the focus in {t.Window?.Id} is on {f.Role} \"{Format.Clip(f.Name, 40)}\" ({v.Reason}); nothing more was sent. " +
            "Target that element explicitly (observe, then wN.eM) so the user can confirm");
    }

    /// <summary>A user-approved rule lifts the confirmation; every such action is journaled.</summary>
    bool AllowedByPolicy(ActionContext ctx, Verdict verdict)
    {
        if (Policy.Active.Match(ctx, verdict.Kind) is not { } rule) return false;
        Journal.Write(new()
        {
            // The window's title and the reason's quoted names are on-screen text: hashed (the rule is the user's own).
            ["kind"] = "policy_allow", ["action"] = ctx.Action, ["app"] = ctx.Host ?? ctx.App, ["title"] = JournalRedact.Name(ctx.WindowTitle),
            ["what"] = verdict.Kind, ["reason"] = JournalRedact.Text(verdict.Reason), ["rule"] = rule.ToString(),
        });
        return true;
    }

    /// <summary>
    /// Risk check. R3 runs without asking only if a user-approved policy rule names this kind of action in this
    /// app/site (journaled); otherwise it blocks until the user physically clicks "Разрешить" (5 min, then refusal).
    /// A cancelled call closes its dialog as a refusal.
    /// </summary>
    /// <param name="url">The page shown, when known: its address goes into the dialog and is compared again before acting.</param>
    async Task<Risk> Confirm(ActionContext ctx, string label, string? fieldValue, CancellationToken ct, string? url = null)
    {
        var verdict = RiskClassifier.Classify(ctx);
        var (risk, reason) = (verdict.Risk, verdict.Reason);
        if (risk < Risk.R3) return risk;
        if (AllowedByPolicy(ctx, verdict)) return Risk.R3;

        var details = new StringBuilder();
        if (ctx.Launch is not null) details.Append("Запуск: ").Append(Format.Clip(ctx.Launch, 120)).Append('\n');
        else details.Append("Приложение: ").Append(ctx.App).Append(" — «").Append(Format.Clip(ctx.WindowTitle, 100)).Append("»\n");
        if (ctx.Host is not null) details.Append("Сайт: ").Append(ctx.Host).Append('\n');
        if (ConfirmContext.Address(url) is { } addr) details.Append("Адрес: ").Append(Format.Clip(addr, 120)).Append('\n');
        details.Append("Цель: ").Append(label).Append('\n');
        if (ctx.OcrText is { Length: > 0 } seen) details.Append("Текст там (распознан OCR): «").Append(Format.Clip(seen, 120)).Append("»\n");
        details.Append("Почему спрашиваю: ").Append(reason).Append('\n');
        if (ctx.Text is { Length: > 0 } txt)
        {
            var caption = ctx.Action switch { "eval" => "Код", "launch" => "Аргументы", _ => "Текст" };
            // The whole thing the user approves, line breaks kept: a harmless first line must not hide the rest.
            var shown = ctx.TargetIsPassword ? $"(пароль, {txt.Length} симв. — не показан)" : Format.ClipBlock(txt, ctx.Action == "eval" ? 1500 : 600);
            details.Append(caption).Append(": «").Append(shown).Append("»\n");
        }
        if (ctx.Keys is not null) details.Append("Клавиши: ").Append(ctx.Keys).Append('\n');
        if (fieldValue is { Length: > 0 } fv) details.Append("В поле сейчас: «").Append(Format.ClipBlock(fv, 300, 6)).Append("»\n");
        if (ctx.Launch is null)
            details.Append(ConfirmContext.TitleIsJustTheApp(ctx.WindowTitle, ctx.App)
                ? "Открытый чат UCA не видит в заголовке окна и не сверит: проверьте получателя сами.\n"
                : "Перед действием UCA сверит окно и цель ещё раз: если они сменятся, ничего не будет сделано.\n");

        Plan.Close(); // a burst left open by the plan's last step would hold the click on "Разрешить" (P2.T19)
        var answer = await Ui.ConfirmAsync($"Агент хочет выполнить: {ctx.Action} {Format.Clip(ctx.Name ?? ctx.Keys ?? ctx.Launch ?? "", 40)}",
            details.ToString(), TimeSpan.FromMinutes(5), ct);
        ct.ThrowIfCancellationRequested(); // closed because the call was cancelled: not the user's "no"
        if (answer == true) (_approved, _approvedUrl) = (ctx, url);
        return answer switch
        {
            true => Risk.R3,
            false => throw new UcaException(ErrorCodes.ConfirmationDenied, $"user denied: {reason}"),
            null => throw new UcaException(ErrorCodes.ConfirmationTimeout, $"no answer from the user in 5 min: {reason}"),
        };
    }

    async Task<(string Via, string Extra)> Perform(Session s, string action, JsonElement a, Target t, Risk approved, CancellationToken ct)
    {
        var method = A.Str(a, "method") ?? "auto";
        bool patterns = method != "input";
        var e = t.Element;
        var n = e?.Node;

        if (t.Hwnd != 0 && action is not ("window" or "launch") && Windows.IsHung(t.Hwnd))
            throw new UcaException(ErrorCodes.AppHung, $"{t.Window?.Id} {t.Window?.App} is not responding", retryable: true);
        // Before anything can activate it: the target coming to the front from now on is UCA's doing, not the user's choice.
        if (t.Window is { } acted) Ui.Focus.NoteActed(acted.Pid);

        // ---- background: UI Automation patterns and window messages; no cursor, keyboard or focus involved ----
        switch (action)
        {
            case "window" when A.Str(a, "op") is "minimize" or "restore" or "close" or "move" or "resize":
            {
                var r = A.Ints(a, "rect");
                var op = A.Str(a, "op")!;
                void Op() => Windows.WindowOp(t.Hwnd, op, r?.ElementAtOrDefault(0), r?.ElementAtOrDefault(1),
                    r is { Length: 4 } ? r[2] : null, r is { Length: 4 } ? r[3] : null);
                // Windows leaves a window minimized while in front as the active one: the user's next keys would go into
                // it. Done like a background action instead: their keys held, their window given the focus back (only if
                // they did not pick another meanwhile), all under the shield (an Alt-path activation never meets their
                // keys). When the window was theirs (shown by the agent), the next one in the stack takes the focus.
                if (op == "minimize" && WindowService.Foreground() == t.Hwnd)
                {
                    Quietly(() => { Op(); return 0; });
                    if (WindowService.Foreground() == t.Hwnd && WindowService.NextUsable(t.Hwnd) is var next and not 0)
                    {
                        Quietly(() => { try { Windows.Activate(next, Input); } catch (UcaException) { } return 0; });
                        if (WindowService.Foreground() == next) Ui.Focus.Reset(next);
                    }
                }
                else Op();
                return ("win32", "");
            }
            case "toggle" when e is not null && n!.Has(ElementFlags.CanToggle) && patterns:
                Quietly(() => Uia.Toggle(e));
                return ("uia", " " + StateOf(t));
            case "expand" when e is not null && n!.Has(ElementFlags.CanExpand) && patterns:
                Quietly(() => Uia.Expand(e));
                return ("uia", "");
            case "collapse" when e is not null && n!.Has(ElementFlags.CanExpand) && patterns:
                Quietly(() => Uia.Collapse(e));
                return ("uia", "");
            case "select" when e is not null && n!.Has(ElementFlags.CanSelect) && patterns:
                Quietly(() => Uia.Select(e));
                return ("uia", "");
            case "invoke" when e is not null:
                return Invoked(t, () => Uia.Invoke(e));
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanInvoke)
                                && (method == "pattern" || n.Role is "button" or "menuitem" or "link" or "split"):
                return Invoked(t, () => Uia.Invoke(e));
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanToggle) && n.Role is "check" or "radio":
                Quietly(() => Uia.Toggle(e));
                return ("toggle", " " + StateOf(t));
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanSelect) && n.Role is "tabitem" or "radio":
                Quietly(() => Uia.Select(e));
                return ("select", "");
            // MSAA-only controls (no Invoke/Toggle through UI Automation): their default action is a press for these
            // roles; for others (a file item: Open) it would not be a click.
            case "click" when e is not null && patterns && n!.Role is "button" or "menuitem" or "link" or "split" or "check" or "radio"
                               && !n.Has(ElementFlags.CanInvoke) && !n.Has(ElementFlags.CanToggle) && Uia.DefaultAction(e) is not null:
                return Quietly(() => Uia.DoDefaultAction(e)) ? ("msaa", "") : ("msaa(pending)", "");
            case "click" or "focus" when e is not null && patterns && IsField(n!):
                // A text field needs no real click: Resolve remembered it; type/key with no target go there.
                return ("field", " (type/key without target go into it in the background)");
            case "set_value" when e is not null && patterns && n!.Has(ElementFlags.CanValue) && !n.Has(ElementFlags.ReadOnly):
            {
                var text = A.Str(a, "text") ?? A.Str(a, "value") ?? throw new UcaException(ErrorCodes.BadArgs, "set_value needs text");
                Quietly(() => Uia.SetValue(e, text));
                if (Uia.CurrentValue(e) is { } v && v == text) return ("value", "");
                break; // provider ignored it: fall back to real typing below
            }
            case "type" when e is not null && method is "auto" or "pattern" && IsField(n!)
                             && (A.Str(a, "text") ?? "").Replace("\r", "") is var text && !text.TrimEnd('\n').Contains('\n'):
            {
                // Form fields: append through the Value pattern. Documents/editors keep real typing (caret position matters).
                // A final \n (chat: send) becomes one Enter, typed behind the user's window.
                var body = text.TrimEnd('\n');
                var before = Uia.CurrentValue(e) ?? "";
                var expected = (A.Bool(a, "clear") ? "" : before) + body;
                Quietly(() => Uia.SetValue(e, expected));
                if (Uia.CurrentValue(e) != expected)
                {
                    if (Uia.CurrentValue(e) != before) Quietly(() => Uia.SetValue(e, before)); // half-applied: undo, then type for real
                    break;
                }
                if (body.Length == text.Length) return ("value", ValueSuffix(e));
                await Foreground(() => { FocusForTyping(t); Input.Keys(KeySyntax.Parse("Enter")); return 0; }, ct, keyboard: true, merge: true);
                return ("value+enter", ValueSuffix(e));
            }
            case "scroll" when e is not null && (A.Int(a, "dy") ?? 0) == 0 && (A.Int(a, "dx") ?? 0) == 0:
                return Uia.TryScrollIntoView(e) ? ("uia", "") : throw new UcaException(ErrorCodes.NotInteractable, "cannot scroll element into view");
            // The element, or the nearest container around it that can move that way (a message in a chat: its list),
            // scrolls in the background; otherwise (no such container, at its end, refused) the real wheel below.
            case "scroll" when e is not null && patterns && ScrollInBackground(t, e, A.Int(a, "dy") ?? 0, A.Int(a, "dx") ?? 0) is var sc && sc != ScrollResult.None:
                return ("uia", sc == ScrollResult.AtEnd ? " (already at the end: nothing moved)" : "");
        }

        // ---- foreground burst: real cursor/keyboard for a moment, then the user's window and cursor are restored ----
        switch (action)
        {
            case "navigate":
                return await NavigateWindow(t, a, ct);
            case "launch":
            {
                var plan = t.Launch ?? throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
                // The shield and hold stay until spike S9 measures whether launched windows steal focus (C8): each launch
                // is journaled, with the live foreground-lock timeout, as a sample for it.
                long idleMs = 0, ms = 0;
                bool tookFocus = false;
                var win = await Foreground(() =>
                {
                    // No input since the daemon started: the hooks' tick is a placeholder, the system knows better.
                    idleMs = Monitor.LastInputTick < 0 ? WindowService.IdleMs() : Environment.TickCount64 - Monitor.LastInputTick;
                    var sw = Stopwatch.StartNew();
                    // The wait keeps the shield up, but stops while enough of it is left to give the user's window back.
                    var w = Windows.Launch(plan, A.Int(a, "timeoutMs") ?? 15000, () => Input.Beat() > ShieldState.WrapUpMs);
                    ms = sw.ElapsedMilliseconds;
                    tookFocus = w is not null && WindowService.Foreground() == (nint)w.Handle;
                    return w;
                }, ct, shieldMs: 6000);
                Journal.Write(new()
                {
                    ["kind"] = "launch", ["app"] = plan.App, ["via"] = plan.AppsFolder ? "appsfolder" : "shell", ["window"] = win is not null,
                    ["ms"] = ms, ["tookFocus"] = tookFocus, ["front"] = win is not null && WindowService.Foreground() == (nint)win.Handle,
                    ["userIdleMs"] = idleMs, ["fgLockMs"] = WindowService.ForegroundLockTimeout(),
                });
                if (win is null) return ("shell", " (started; no window yet)");
                // An app this call worked on: its window's flashes and focus changes are this call's (flash_ours, the probe).
                NoteWindow(win);
                // The new window becomes the session's working window: later keys/text without a target go there.
                SetSessionWindow(s, (nint)win.Handle);
                var note = WindowService.Foreground() != (nint)win.Handle ? " (opened behind the user's window; window op activate to show it)" : "";
                return ("shell", note + "\n" + Format.Window(Windows.Describe((nint)win.Handle) ?? win));
            }
            case "window":
            {
                var op = A.Str(a, "op") ?? "activate";
                await Foreground(() =>
                {
                    if (op == "activate") Windows.Activate(t.Hwnd, Input);
                    else Windows.WindowOp(t.Hwnd, op, null, null, null, null);
                    return 0;
                }, ct, keepFocus: op == "activate");
                return ("win32", "");
            }
            case "focus":
                await Foreground(() =>
                {
                    Windows.Activate(t.Hwnd, Input);
                    if (e is not null) Uia.Focus(e);
                    return 0;
                }, ct, keepFocus: true);
                return (e is null ? "win32" : "uia", "");
            case "click" or "double_click" or "right_click" or "hover" or "toggle" or "expand" or "collapse" or "select" or "invoke":
                return await Foreground(() =>
                {
                    var p = PointOf(t);
                    if (t.Window?.Kind != "menu") Windows.Activate(t.Hwnd, Input);
                    if (action == "hover") Input.Move(p.X, p.Y);
                    else Input.Click(p.X, p.Y, action == "right_click" ? "right" : "left", action == "double_click" ? 2 : 1, t.Hwnd);
                    return ("mouse", "");
                }, ct, merge: true);
            case "type":
            {
                var text = A.Str(a, "text") ?? throw new UcaException(ErrorCodes.BadArgs, "type needs text");
                return await Foreground(() =>
                {
                    FocusForTyping(t);
                    GuardFocus(s, t, action, null, text, approved);
                    if (A.Bool(a, "clear")) Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                    return (EnterText(s, t, text, a, approved), ValueSuffix(e));
                }, ct, shieldMs: 4000, keyboard: true, merge: true);
            }
            case "set_value":
            {
                var text = A.Str(a, "text") ?? A.Str(a, "value") ?? throw new UcaException(ErrorCodes.BadArgs, "set_value needs text");
                return await Foreground(() =>
                {
                    FocusForTyping(t);
                    GuardFocus(s, t, action, null, text, approved);
                    Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                    return (EnterText(s, t, text, a, approved), ValueSuffix(e));
                }, ct, shieldMs: 4000, keyboard: true, merge: true);
            }
            case "key":
            {
                var keys = A.Str(a, "keys") ?? throw new UcaException(ErrorCodes.BadArgs, "key needs keys, e.g. \"Ctrl+S\"");
                var chords = KeySyntax.Parse(keys);
                return await Foreground(() =>
                {
                    if (e is not null) FocusForTyping(t);
                    else if (t.Hwnd != 0 && t.Window?.Kind != "menu") Windows.Activate(t.Hwnd, Input);
                    GuardFocus(s, t, action, keys, null, approved);
                    KeysGuarded(s, t, chords, approved);
                    return ("keys", "");
                }, ct, keyboard: true, merge: true);
            }
            case "scroll":
            {
                int dy = A.Int(a, "dy") ?? 0, dx = A.Int(a, "dx") ?? 0;
                return await Foreground(() =>
                {
                    // The wheel goes to the window under the cursor, or to the focused one when Windows routes it so
                    // ("scroll inactive windows" off): the target must be the one in front, as for a click.
                    if (t.Hwnd != 0 && t.Window?.Kind != "menu") Windows.Activate(t.Hwnd, Input);
                    var p = t.Point is not null || e is not null ? PointOf(t) : t.Window!.Bounds.Center;
                    Input.Wheel(p.X, p.Y, dy == 0 && dx == 0 ? 3 : dy, dx, t.Hwnd);
                    return ("wheel", "");
                }, ct, merge: true);
            }
            case "drag":
                return await Foreground(() =>
                {
                    var from = PointOf(t);
                    var to = DragDestination(a, t);
                    Windows.Activate(t.Hwnd, Input);
                    Input.Drag(from.X, from.Y, to.X, to.Y, t.Hwnd);
                    return ("mouse", "");
                }, ct, merge: true);
        }
        throw new UcaException(ErrorCodes.BadArgs, $"{action} needs an element target");
    }

    /// <summary>
    /// Text entry. Several words go through the clipboard (fast; immune to autocorrect races that garble fast
    /// keystrokes in WinUI editors); short text and password fields are typed. method: keys | paste forces one way.
    /// </summary>
    /// <summary>
    /// Keys where earlier ones (Tab, arrows, a first Enter) may move the focus before an Enter or Space presses whatever
    /// it reached: each such press is judged on the element that has the focus right then.
    /// </summary>
    void KeysGuarded(Session s, Target t, IReadOnlyList<KeyChord> chords, Risk approved)
    {
        if (approved == Risk.R3) { Input.Keys(chords); return; }
        var batch = new List<KeyChord>();
        bool sent = false;
        foreach (var c in chords)
        {
            bool press = c.Key is "enter" or "space";
            for (int r = 0; r < (press ? c.Repeat : 1); r++)
            {
                var one = press ? c with { Repeat = 1 } : c;
                if (press && (sent || batch.Count > 0))
                {
                    if (batch.Count > 0) { Input.Keys(batch); batch.Clear(); }
                    Thread.Sleep(40); // let the focus settle
                    GuardFocus(s, t, "key", one.ToString(), null, approved, focusMoved: true);
                }
                batch.Add(one);
                sent = true;
            }
        }
        Input.Keys(batch);
    }

    string EnterText(Session s, Target t, string text, JsonElement a, Risk approved)
    {
        var method = A.Str(a, "method") ?? "auto";
        var focused = t.Element?.Node ?? Uia.FocusedElement(out _);
        bool password = focused?.Has(ElementFlags.Password) ?? false;
        bool multiWord = text.Count(char.IsWhiteSpace) >= 2 || text.Length > 40;
        if (method == "paste" || (method is "auto" or "pattern" && multiWord && !password))
        {
            Func<bool>? pasted = null;
            bool landed = false;
            string? Value() => t.Element is { } e ? Uia.CurrentValue(e) : Uia.FocusedElement(out _)?.Value;
            if (focused?.Has(ElementFlags.CanValue) == true && PasteCheck.Tail(text) is { } tail)
            {
                // The input stays held until the text shows up: the value first, then the text pattern (rich editors).
                // Counted against what was there before: a draft or a retried paste already holding it proves nothing,
                // and putting the user's clipboard back too early would paste theirs (a password) into the target.
                string? Doc() => t.Element is { } te ? Uia.ReadText(te, 8000) : null;
                int valueBefore = PasteCheck.Count(tail, Value()), docBefore = PasteCheck.Count(tail, Doc());
                pasted = () => landed = PasteCheck.Count(tail, Value()) > valueBefore || PasteCheck.Count(tail, Doc()) > docBefore;
            }
            // The user's clipboard could not be saved (another app holds it): type instead of destroying it.
            if (ClipboardPaste.Paste(Input, text, pasted))
            {
                Dist().ClipboardSwap = true;
                // Held for the whole read-back wait: the class of mismatch, never the text, to fix the check later.
                if (pasted is not null && !landed)
                    Journal.Write(new() { ["kind"] = "paste_readback", ["app"] = t.Window?.App, ["class"] = string.IsNullOrEmpty(Value()) ? "empty" : "other" });
                return "paste";
            }
            if (method == "paste") throw new UcaException(ErrorCodes.ActionFailed, "clipboard is busy (another app holds it); retry or use method:\"keys\"", retryable: true);
        }
        int chunk = Math.Clamp(A.Int(a, "chunk") ?? 40, 1, 1000), delay = Math.Clamp(A.Int(a, "delayMs") ?? 2, 0, 1000),
            pause = Math.Clamp(A.Int(a, "wordPauseMs") ?? (multiWord ? 80 : 0), 0, 1000);
        // A typed Tab moves the focus: what follows it goes to an element nobody judged (a space presses a button there,
        // a password field takes the text). Check each one before typing into it.
        string[] parts = approved == Risk.R3 ? [text] : text.Split('\t');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                Input.Text("\t");
                Thread.Sleep(40);
                GuardFocus(s, t, "type", null, parts[i], approved, focusMoved: true);
            }
            if (parts[i].Length > 0) Input.Text(parts[i], chunk, delay, pause);
        }
        return "keys";
    }

    /// <summary>
    /// An Invoke that did not return in time is never retried (it may have run: a second one would act twice). When the
    /// target is now blocked by a dialog of its own, the click worked and opened it: said so, instead of "pending".
    /// </summary>
    (string Via, string Extra) Invoked(Target t, Func<bool> invoke)
    {
        var before = OwnedDialogs(t);
        if (Quietly(invoke, bounded: true)) return ("invoke", "");
        if (OwnedDialogs(t).FirstOrDefault(d => !before.Any(b => b.Id == d.Id)) is { } dlg)
            return ("invoke", $" (clicked; dialog open: {dlg.Id} \"{Format.Fence(Format.Clip(dlg.Title, 40))}\")");
        return ("invoke(pending)", "");
    }

    /// <summary>
    /// TARGET_NOT_FOUND carrying the closest names of the same role (P1.T8), registered refs the agent can act on at once
    /// instead of an observe and a retry. Without any close name: nothing here, the plain error follows.
    /// </summary>
    void NotFoundWithNearest(nint hwnd, Selector query, int? within, WindowInfo info)
    {
        if (NearMatch.Wanted(query) is not { } wanted) return;
        // Ranked among what this window's refs already stand for (the last reads): no second search of the app, which
        // on a big tree or a Qt UI thread costs as much as the first.
        var near = NearMatch.Rank(wanted, Uia.KnownNodes(hwnd, query.Role, within));
        // Nothing close among what was read lately (none read since a restart): one bounded read, the one observe would
        // take next anyway (never a full Qt walk), then ranked again.
        if (near.Count == 0 && !info.Has(WindowFlags.Minimized))
        {
            try { Uia.SnapshotAuto(hwnd, info.Bounds); }
            catch (UcaException) { return; }
            near = NearMatch.Rank(wanted, Uia.KnownNodes(hwnd, query.Role, within));
        }
        if (near.Count == 0) return;
        throw new UcaException(ErrorCodes.TargetNotFound, $"{query} not found in {info.Id}; closest names it has (check one is meant before acting)", retryable: true)
        {
            Context = string.Join("; ", near.Select(m => $"{info.Id}.e{m.Id} {m.Role} \"{Format.Clip(m.Name, 40)}\"")),
        };
    }

    /// <summary>
    /// Scrolls the element itself if it can move that way, else the nearest ancestor (as the snapshot read it) that can;
    /// false when none could, for the wheel to try.
    /// </summary>
    ScrollResult ScrollInBackground(Target t, UiaEntry e, int dy, int dx)
    {
        var best = ScrollResult.None;
        if (e.Node.Has(ElementFlags.CanScroll) && (best = Uia.TryScrollBy(e, dy, dx)) == ScrollResult.Scrolled) return best;
        for (var p = e.Node.Parent; p is not null; p = p.Parent)
        {
            if (!p.Has(ElementFlags.CanScroll) || p.Id <= 0) continue;
            UiaEntry box;
            try { box = Uia.Resolve(t.Hwnd, p.Id); }
            catch (UcaException) { continue; }
            var r = Uia.TryScrollBy(box, dy, dx);
            if (r == ScrollResult.Scrolled) return r;
            if (r == ScrollResult.AtEnd) best = r;
        }
        return best;
    }

    List<WindowInfo> OwnedDialogs(Target t) =>
        t.Window is { } w ? [.. Windows.List().Where(x => x.OwnerId == w.Id && x.Kind == "dialog")] : [];

    string StateOf(Target t)
    {
        try
        {
            var n = Uia.Resolve(t.Hwnd, t.Element!.Node.Id).Node;
            return n.Has(ElementFlags.On) ? "on" : n.Has(ElementFlags.Mixed) ? "mixed" : "off";
        }
        catch (UcaException) { return ""; }
    }

    string ValueSuffix(UiaEntry? e)
    {
        if (e is null || !e.Node.Has(ElementFlags.CanValue) || e.Node.Has(ElementFlags.Password)) return "";
        return Uia.CurrentValue(e) is { } v ? $" =\"{Format.Clip(v, 60)}\"" : "";
    }

    void FocusForTyping(Target t)
    {
        if (t.Hwnd != 0 && t.Window?.Kind != "menu") Windows.Activate(t.Hwnd, Input);
        if (t.Element is { } e)
        {
            // Checked live, not by the snapshot's flag: a window restores its own saved focus as it activates, possibly
            // after UCA set it (live: a Save As dialog whose activation the focus guard took back early restored the focus
            // to its address bar, and Enter went there instead of saving). Let it settle, set, check again; focus on the
            // element or inside it counts. Still on another control after ~300 ms: nothing is sent (FOCUS_LOST). On a
            // container of it, or unreadable: typed as before (some providers never report focus on the element itself).
            Thread.Sleep(40);
            long until = Environment.TickCount64 + 300;
            FocusPlace where;
            while ((where = Uia.FocusOf(e)) != FocusPlace.Inside)
            {
                if (Environment.TickCount64 >= until)
                {
                    if (where == FocusPlace.Elsewhere)
                        throw new UcaException(ErrorCodes.FocusLost, $"the focus in {t.Window?.Id} stayed on another control, not {t.Label}; nothing was typed", retryable: true);
                    break;
                }
                try { Uia.Focus(e); }
                catch (UcaException)
                {
                    var p = PointOf(t);
                    BeforeMouse(t.Hwnd);
                    Input.Click(p.X, p.Y, target: t.Hwnd);
                    return;
                }
                Input.Beat(); // the shield must outlast this
                Thread.Sleep(40);
            }
        }
        else if (t.Point is not null)
        {
            var p = PointOf(t);
            BeforeMouse(t.Hwnd);
            Input.Click(p.X, p.Y, target: t.Hwnd);
        }
    }

    /// <summary>
    /// Where a real click lands, read right before it: a confirmation, a moved window or a DPI change (WM_DPICHANGED
    /// rescales the window) since the target was resolved must not shift it. A point is refused once displays changed;
    /// a point in a window follows that window, and is refused once it was closed, minimized or resized.
    /// </summary>
    (int X, int Y) PointOf(Target t)
    {
        if (t.Point is { } p)
        {
            if (t.Display is int d) Windows.Displays.Check(d, t.Label);
            return t.Anchor is { } an ? Displays.Follow(p, an.Bounds, WindowService.LiveBounds(an.Hwnd), t.Label) : p;
        }
        var win = t.Hwnd != 0 ? WindowService.Bounds(t.Hwnd) : t.Window?.Bounds;
        if (t.Element is not { } e) return (win ?? t.Window!.Bounds).Center;
        e = Uia.Resolve(t.Hwnd, e.Node.Id);
        if (e.Node.Has(ElementFlags.Offscreen) || e.Node.Bounds.IsEmpty)
        {
            Uia.TryScrollIntoView(e);
            e = Uia.Resolve(t.Hwnd, e.Node.Id);
        }
        var visible = win is not { } wb ? e.Node.Bounds : e.Node.Bounds.Intersect(wb);
        if (visible.IsEmpty)
            throw new UcaException(ErrorCodes.NotInteractable, $"e{e.Node.Id} has no visible area; scroll or check the window");
        return visible.Center;
    }

    (int X, int Y) DragDestination(JsonElement a, Target t)
    {
        if (A.Ints(a, "to") is { Length: 2 } xy) return (xy[0], xy[1]);
        var to = A.Str(a, "to") ?? throw new UcaException(ErrorCodes.BadArgs, "drag needs to: ref or [x,y]");
        if (Ref.TryParse(to, out var r) && r.Scope == 'w' && r.Item == 'e')
        {
            var h = Windows.HandleOf(r.ScopeRef);
            // On another desktop its screen spot shows one of the user's own windows: the drop would land there.
            VirtualDesktops.RefuseAct(Windows.Describe(h));
            TrayWindows.RefuseAct(Windows.Describe(h));
            var e = Uia.Resolve(h, r.ItemId);
            return e.Node.Src == ElementSource.Ocr ? OcrDrop(h, r.ItemId) : e.Node.Bounds.Center;
        }
        if (to.Length > 1 && to[0] == 'e' && int.TryParse(to.AsSpan(1), out var id))
        {
            var de = Uia.Resolve(t.Hwnd, id);
            return de.Node.Src == ElementSource.Ocr ? OcrDrop(t.Hwnd, id) : de.Node.Bounds.Center;
        }
        throw new UcaException(ErrorCodes.BadArgs, $"bad drag destination '{to}'");
    }

    /// <summary>A drop on an OCR line lands where a fresh read still shows its text.</summary>
    (int X, int Y) OcrDrop(nint hwnd, int id) =>
        VerifyOcr(hwnd, Windows.Describe(hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, "window closed"), id).Point;

    // ---- wait / conditions -------------------------------------------------------------------------------------

    public async Task<string> Wait(Session s, JsonElement a, CancellationToken ct)
    {
        var cond = A.Obj(a, "until") ?? throw new UcaException(ErrorCodes.BadArgs, "wait needs until: {condition}");
        var sw = Stopwatch.StartNew();
        var seen = s.Seen; // windows this session knew when the wait began: any other one appeared meanwhile
        var hits = new List<Hit>();
        var src = new HostConditions(this, s, ct);
        await WaitFor(s, cond, Math.Clamp(A.Int(a, "timeoutMs") ?? 10_000, 0, 300_000), ct, hits, src);
        var took = sw.ElapsedMilliseconds;
        // The tN.eM refs in the evidence belong to the page the condition read.
        foreach (var tab in hits.Where(h => h.Tab != 0).Select(h => h.Tab).Distinct())
            if (src.Docs.TryGetValue(tab, out var doc)) s.TabDocs[tab] = doc;
        var evidence = await Task.Run(() => WaitEvidence(s, hits, seen), ct);
        return $"ok {took}ms\n" + Delta(s) + evidence;
    }

    /// <summary>
    /// What the wait matched and what changed around it: the observe the model would make next, in this result.
    /// Evidence only: the condition already held, so a failure here reads "effects unavailable".
    /// </summary>
    string WaitEvidence(Session s, List<Hit> hits, Dictionary<long, WindowInfo>? seen) => Evidence.Safe(() =>
    {
        var handles = hits.Where(h => h.Tab == 0).Select(h => (nint)h.Window).Distinct().Take(2).ToList();
        // Nothing matched as such (stable, gone, not): what changed in the window the session works in.
        if (hits.Count == 0 && s.LastWindow != 0 && s.WinLines.ContainsKey(s.LastWindow)) handles.Add(s.LastWindow);
        var matched = new List<(string, ElementNode)>();
        var windows = new List<EvidenceWindow>();
        foreach (var h in handles)
        {
            if (Windows.Describe(h) is not { } info) continue; // closed since
            s.RefWindows.TryAdd(h, 0); // its eN are in this result
            matched.AddRange(hits.Where(x => x.Window == h && x.Node is not null).Select(x => (info.Id, x.Node!)));
            if (info.Has(WindowFlags.Minimized) || info.Has(WindowFlags.Elevated)) continue;
            if (info.Has(WindowFlags.Hidden) && !TrayWindows.ReadPlan(info.ClassName, info.App).Read) continue; // untrusted tree
            bool had = s.WinLines.TryGetValue(h, out var before), appeared = seen is not null && !seen.ContainsKey(h);
            if (!had && !appeared) continue; // nothing to diff against and not news: the matched lines say enough
            var after = Format.LinesById(Format.Tree(Uia.SnapshotAuto(h, info.Bounds), CacheOptions(info)).Text);
            s.WinLines[h] = after;
            windows.Add(new EvidenceWindow(info.Id, had ? before : null, after, appeared));
        }
        return Format.Evidence(matched, windows) + Format.TabEvidence(hits);
    }, ex => Host.Log.Error(ex, "wait evidence"));

    /// <param name="firstMiss">Called once when the condition does not hold at once (and before a stable wait): a plan's
    /// waits end the burst its last step left open there, so the user's input is never held while UCA waits (P2.T19).
    /// Only the lease holder passes it: a wait without the lease must never touch a plan's burst.</param>
    async Task WaitFor(Session s, JsonElement cond, int timeoutMs, CancellationToken ct, List<Hit>? hits = null, HostConditions? src = null,
        Action? firstMiss = null)
    {
        var stats = new WaitStats();
        var hc = src ?? new HostConditions(this, s, ct);
        var watched = new Dictionary<int, string>(); // tab -> the document its DOM watch was turned on in (P3.T10b)
        try { await WaitForCore(s, cond, timeoutMs, stats, ct, hits, hc, watched, firstMiss); }
        finally
        {
            NoteWait(stats);
            // Only the document it was asked on: a page that navigated meanwhile has no count of this wait's.
            foreach (var (tab, doc) in watched)
                _ = PageWatch(tab, on: false, doc); // the page ignores an "off" meant for a document it no longer shows
        }
    }

    async Task WaitForCore(Session s, JsonElement cond, int timeoutMs, WaitStats stats, CancellationToken ct, List<Hit>? hits, HostConditions hc,
        Dictionary<int, string> watched, Action? firstMiss)
    {
        if (A.Int(cond, "stable") is int quiet)
        {
            firstMiss?.Invoke();
            stats.End("stable");
            await State.WaitQuietAsync(quiet, timeoutMs, ct);
            return;
        }
        // One watch for the whole wait: new:true and changed compare against what its first check saw.
        var watch = new ConditionWatch(hc);
        var start = Environment.TickCount64;
        var deadline = start + timeoutMs;
        // P3.T10b: the tabs it reads report their DOM changes while it waits, so it checks again at once, not at its
        // next poll. Asked again once the tab shows another document (a navigation starts the page's count over).
        var (tabs, tabsOnly) = TabsIn(cond);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Locked, or a UAC / Ctrl+Alt+Del screen: UI Automation calls can hang there and nothing the user sees changes.
            // The wait freezes, its deadline with it, and resumes when they are back; a long lock ends it.
            if (!WindowService.OnInputDesktop())
            {
                firstMiss?.Invoke(); // locked: this wait may last minutes
                firstMiss = null;
                long lockedAt = Environment.TickCount64;
                while (!WindowService.OnInputDesktop())
                {
                    if (Environment.TickCount64 - lockedAt > LockedWaitMs)
                    {
                        stats.End("locked");
                        throw new UcaException(ErrorCodes.UserActive, $"the screen has been locked (or on a secure desktop) for {LockedWaitMs / 1000}s: nothing to wait for there; retry when the user is back", retryable: true);
                    }
                    await Task.Delay(500, ct);
                }
                deadline += Environment.TickCount64 - lockedAt;
            }
            var checkedAt = Environment.TickCount64;
            // Before the check: a change that happens while it runs still wakes the next wait at once.
            var change = State.NextChange;
            var domNext = Browser.NextDom;
            hits?.Clear();
            // Each check is UI Automation work that can block on a busy app: never on the caller's thread. The thread
            // that runs it records which windows it read (their budget paces the next check) and charges it as polling.
            var (met, undecided, read) = await Task.Run(() =>
            {
                var windows = t_read = [];
                UiaService.Polling = true;
                // A busy or hung app answers neither yes nor no: keep polling until the wait's own deadline.
                try { return (watch.Eval(cond, hits), (string?)null, windows); }
                catch (UcaException e) when (e.Code is ErrorCodes.AppBusy or ErrorCodes.AppHung) { return (false, e.Code, windows); }
                finally { t_read = null; UiaService.Polling = false; }
            }, ct);
            long now = Environment.TickCount64, checkMs = now - checkedAt;
            stats.NoteCheck(checkMs);
            if (met) return;
            foreach (var tab in tabs)
                if (hc.Docs.TryGetValue(tab, out var doc) && watched.GetValueOrDefault(tab) != doc
                    && await PageWatch(tab, on: true) is { } on)
                    watched[tab] = on;
            // Not met at once: a burst the plan left open ends before waiting. Met at once, it stays: a menu the step
            // before opened is still there for the next one (P2.T19).
            firstMiss?.Invoke();
            firstMiss = null;
            if (now >= deadline)
            {
                stats.End("timeout");
                throw new UcaException(ErrorCodes.Timeout, $"condition not met in {timeoutMs}ms{(undecided is null ? "" : $" (last check: {undecided})")}: {Format.Clip(cond.GetRawText(), 160)}", retryable: true);
            }
            // Window-level changes wake us immediately; element-level ones are polled (PollPlan.IntervalMs). Each check
            // is work on the app's UI thread (a Telegram search takes ~300 ms), so the next one also waits for the
            // app's budget, shared with every other wait, session and read of that process, and for a pause in the
            // user's typing there; never longer than PollPlan.FloorMs. Asked again after each pause: other waiters may
            // have spent the budget meanwhile, or the user kept typing.
            var poll = PollPlan.IntervalMs(now - start);
            // Only watched tabs to check: their pages say when they change (their frames read so far too), polling is
            // the safety net (shadow roots and frames that appear later are not observed), not the clock that finds it.
            if (tabsOnly && watched.Count == tabs.Count) poll = Math.Max(poll, PollPlan.WatchedTabMs);
            var dom = watched.Count > 0 ? domNext : change;
            var woke = await Task.WhenAny(change, dom, Task.Delay(poll, ct));
            stats.NoteWake(byEvent: woke == change || woke == dom, dom: woke == dom && dom != change);
            long rest;
            while ((rest = Math.Min(Uia.PollDelayMs(read, checkedAt, Monitor.LastKeyTick), deadline - Environment.TickCount64)) > 0)
                await Task.Delay((int)rest, ct);
        }
    }

    /// <summary>
    /// The tabs a condition reads (tN refs in any of its leaves), and whether it reads nothing else; a malformed one is
    /// the evaluation's to report.
    /// </summary>
    static (List<int> Tabs, bool Only) TabsIn(JsonElement cond)
    {
        var tabs = new List<int>();
        bool only = true;
        try
        {
            foreach (var (leaf, _) in Conditions.Leaves(cond))
                if (ConditionSpec.Parse(leaf).Scope is { IsTab: true, Ref: { } r }) { if (!tabs.Contains(r.ScopeId)) tabs.Add(r.ScopeId); }
                else only = false;
        }
        catch (UcaException) { only = false; }
        return (tabs, only && tabs.Count > 0);
    }

    /// <summary>Turns a tab page's DOM watch on or off; the document it answered from, null when the page did not answer.</summary>
    /// <param name="frames">Its frames of another origin too (a wait on their content); not for an action's settle.</param>
    async Task<string?> PageWatch(int tab, bool on, string? doc = null, bool frames = true)
    {
        try { return A.Str(await Browser.Page(tab, "watch", new { on, doc, frames }, CancellationToken.None, timeoutMs: 2000), "doc"); }
        catch (UcaException) { return null; } // a closed or navigating tab: the wait polls as before
    }

    /// <summary>How long a wait stays frozen on a locked or secure desktop before it gives up.</summary>
    const int LockedWaitMs = 120_000;

    /// <summary>Windows the running wait check read through UIA, so its next check can wait for their budget.</summary>
    [ThreadStatic] static List<nint>? t_read;

    /// <summary>One check of a condition (an if step without wait): new:true and changed never hold here.</summary>
    bool Eval(Session s, JsonElement c, List<Hit>? hits = null) => new ConditionWatch(new HostConditions(this, s, default)).Eval(c, hits);

    /// <summary>Conditions answered from this PC: windows through UI Automation, browser tabs through the extension.</summary>
    sealed class HostConditions(Agent ag, Session s, CancellationToken ct) : IConditionSource
    {
        /// <summary>Document id of each tab page the conditions read, so the refs they report are accepted later.</summary>
        public readonly Dictionary<int, string> Docs = [];

        public WindowInfo? Window(WindowSelector sel) => ag.Windows.List(hidden: sel.Hidden).FirstOrDefault(sel.Matches);

        public WindowInfo? Foreground() => ag.Windows.Describe(WindowService.Foreground());

        public bool Alive(Ref r)
        {
            try
            {
                if (r.Scope == 't')
                {
                    ag.Browser.Tab(r.ScopeId); // a tab is no window: HandleOf("t3") failing made gone:"t3" true at once
                    try { if (r.HasItem) Page(r.ScopeId, "describe", new { id = r.ItemId }); }
                    catch (UcaException e) when (Transient(e)) { } // a busy or navigating page: cannot tell yet, not gone
                    return true;
                }
                var h = ag.Windows.HandleOf(r.ScopeRef);
                if (r.Item == 'e')
                {
                    t_read?.Add(h); // a re-created element costs a rebind (a full FindAll): the next check waits for it
                    ag.Uia.Resolve(h, r.ItemId);
                }
                return true;
            }
            // APP_BUSY / APP_HUNG mean "not known yet" and reach WaitFor; anything else means it is gone.
            catch (UcaException e) when (e.Code is not (ErrorCodes.AppBusy or ErrorCodes.AppHung)) { return false; }
        }

        public IReadOnlyList<Match> Find(ConditionSpec spec, int limit)
        {
            try
            {
                if (spec.Scope is { IsTab: true, Ref: { } tr })
                {
                    ag.Browser.Tab(tr.ScopeId);
                    var res = Page(tr.ScopeId, "find", new { sel = WebSelector(spec.Query), max = limit });
                    // DOM ids are per element; the line without its id stands in for text+position.
                    return [.. Format.LinesById(A.Str(res, "text") ?? "").Select(kv => new Match(new Hit(0, null, tr.ScopeId, kv.Value), kv.Key,
                        kv.Value[(kv.Value.IndexOf(' ') + 1)..].Replace(" offscreen", "")))];
                }
                nint hwnd;
                int? within = null;
                if (spec.Scope.Ref is { } r)
                {
                    hwnd = ag.Windows.HandleOf(r.ScopeRef);
                    if (r.Item == 'e') within = r.ItemId;
                }
                else if (spec.Scope.Window is { } wsel)
                {
                    if (Window(wsel) is not { } w) return [];
                    hwnd = (nint)w.Handle;
                }
                else if ((hwnd = ag.SessionWindowOrZero(s)) == 0) return [];
                TrayWindows.RefuseRead(ag.Windows.Describe(hwnd)); // a hidden Electron/Qt tree is not trusted: no match
                t_read?.Add(hwnd);
                // Lean first (P1.T6: few properties, FindFirst when the provider alone decides): most checks find
                // nothing. new:true needs the elements' identities and a scope inside an element needs the full
                // search; a match is searched again in full once, so its evidence lines carry refs.
                if (within is null && !spec.New && ag.Uia.FindLean(hwnd, spec.Element!).Count == 0) return [];
                // FindAll searches the whole window either way: more results only cost their conversion.
                return [.. ag.Uia.Find(hwnd, spec.Element!, within, limit).Select(n => new Match(new Hit(hwnd, n), n.Id, Match.KeyOf(n)))];
            }
            catch (UcaException e) when (e.Code is ErrorCodes.StaleRef or ErrorCodes.TargetNotFound or ErrorCodes.WindowHidden) { return []; }
            catch (UcaException e) when (spec.Scope.IsTab && Transient(e)) { return []; } // not met yet: keep polling
        }

        public ScopeView? View(Ref scope)
        {
            try
            {
                if (scope.Scope == 't')
                {
                    ag.Browser.Tab(scope.ScopeId);
                    var res = Page(scope.ScopeId, "snapshot", new { max = 2000, offset = 0, full = false });
                    var lines = Format.LinesById(A.Str(res, "text") ?? "");
                    return new ScopeView(lines, id => new Hit(0, null, scope.ScopeId, lines.GetValueOrDefault(id)));
                }
                var h = ag.Windows.HandleOf(scope.ScopeRef);
                if (ag.Windows.Describe(h) is not { } info) return null;
                TrayWindows.RefuseRead(info); // a hidden Electron/Qt tree is not trusted: nothing to compare
                t_read?.Add(h);
                var root = ag.Uia.SnapshotAuto(h, info.Bounds);
                var all = Format.LinesById(Format.Tree(root, CacheOptions(info)).Text);
                var nodes = new Dictionary<int, ElementNode>();
                foreach (var n in root.Descendants()) nodes.TryAdd(n.Id, n);
                IReadOnlyDictionary<int, string> mine = all;
                if (scope.Item == 'e')
                {
                    // Inside one element: its own line and its descendants'. Gone, it shows nothing (removals do not count).
                    var keep = nodes.TryGetValue(scope.ItemId, out var sub) ? sub.Descendants().Select(n => n.Id).Append(sub.Id).ToHashSet() : [];
                    mine = all.Where(kv => keep.Contains(kv.Key)).ToDictionary();
                }
                return new ScopeView(mine, id => new Hit(h, nodes.GetValueOrDefault(id)));
            }
            catch (UcaException e) when (e.Code is ErrorCodes.StaleRef or ErrorCodes.TargetNotFound or ErrorCodes.WindowHidden) { return null; }
            catch (UcaException e) when (scope.Scope == 't' && Transient(e)) { return null; } // not met yet: keep polling
        }

        /// <summary>A page that did not answer in time or lost its content script mid-navigation: nothing is known yet.</summary>
        static bool Transient(UcaException e) => e.Code is ErrorCodes.Timeout or ErrorCodes.ActionFailed;

        /// <summary>A page call from a condition check, which already runs on a pool thread of its own (WaitFor's Task.Run).</summary>
        JsonElement Page(int tab, string op, object args)
        {
            var res = ag.Browser.Page(tab, op, args, ct, timeoutMs: 5000).GetAwaiter().GetResult();
            if (A.Str(res, "doc") is { } doc) Docs[tab] = doc;
            return res;
        }
    }
}
