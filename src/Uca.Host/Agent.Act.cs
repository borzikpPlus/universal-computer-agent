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
        var line = await ActCore(s, a, leaseHeld: false, ct);
        return line + "\n" + await Effects(s, ct) + SafeDelta(s);
    }

    async Task<string> ActCore(Session s, JsonElement a, bool leaseHeld, CancellationToken ct)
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
        string? app = null;
        var risk = Risk.R1;
        Ui.SetBusy(true);
        (_approved, _approvedOnFocus, _recheck) = (null, false, null);
        try
        {
            var target = A.Str(a, "target");
            if (IsTabRef(target, out var tabRef) || action is "navigate" or "tab" or "eval")
            {
                label = target ?? action;
                s.LastActWindow = 0;
                if (target is not null) s.LastActTab = tabRef.ScopeId; // without a target ActBrowser picks the tab (and may reuse this one)
                if (target is not null) try { var tab = Browser.Tab(tabRef.ScopeId); app = $"{tab.Browser}:{HostOf(tab.Url)}"; } catch (UcaException) { }
                var (bvia, bextra, brisk) = await ActBrowser(s, action, a, target is null ? null : tabRef, ct);
                risk = brisk;
                if (A.Obj(a, "expect") is { } bexp) { await WaitFor(s, bexp, ExpectMs(a), ct); bextra += " expect=ok"; }
                Log(s, "act", label, sw, extra: new() { ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["via"] = bvia });
                return $"ok {action} {label} via={bvia} {sw.ElapsedMilliseconds}ms{bextra}";
            }
            var t = Resolve(s, action, a);
            label = t.Label;
            app = t.Window?.App;
            NoteWindow(t.Window);
            s.LastActWindow = t.Hwnd;
            s.LastActTab = 0;
            if (t.Element?.Node.Has(ElementFlags.Password) == true) s.Secret = true;
            if (RiskClassifier.BlindPress(action, t.Element is not null, t.Point is not null))
                throw new UcaException(ErrorCodes.BadArgs,
                    $"{action} on a bare window would press its centre unjudged; use an element ref (observe {t.Window?.Id}) or at:[x,y]");
            // A drag that ends on the element it started from is a press+release on it: judge it as a click.
            risk = await Gate(s, action == "drag" && DragEndsOnSource(a, t) ? "click" : action, a, t, ct);
            if (_approved is { } ok)
            {
                Recheck(ok, t); // the background (pattern) paths act right away
                _recheck = () => { Recheck(ok, t); return Task.CompletedTask; }; // a burst first waits for the user to go idle
            }
            var (via, extra) = await Perform(s, action, a, t, risk, ct);
            if (_userStopped) extra += " (the user pressed Esc during this step: stop and ask them)";
            if (A.Obj(a, "expect") is { } exp)
            {
                await WaitFor(s, exp, ExpectMs(a), ct);
                extra += " expect=ok";
            }
            Log(s, "act", label, sw, extra: new() { ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["via"] = via });
            return $"ok {action} {label} via={via} {sw.ElapsedMilliseconds}ms{extra}";
        }
        catch (UcaException ex)
        {
            Log(s, "act", label, sw, ok: false, code: ex.Code, extra: new()
            {
                ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["msg"] = Format.Clip(ex.Message, 300),
            });
            throw;
        }
        finally
        {
            _recheck = null;
            Input.EndAction();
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
            if (InnerField(t.Hwnd, fe) is { } inner) t = t with { Element = inner, Label = $"{t.Label} → inner e{inner.Node.Id}" };
            s.Field = (t.Hwnd, t.Element!.Node.Id);
        }
        else if (t.Element is not null || t.Point is not null) s.Field = default;
        return t;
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
            var hit = query.PickOne(hits, info.Id);
            elem = hit.Id;
        }

        if (elem is int eid)
        {
            var e = Uia.Resolve(hwnd, eid);
            var lbl = $"{info.Id}.e{eid} {e.Node.Role} \"{Format.Clip(e.Node.Name, 40)}\"" + (e.Rebound ? " (rebound)" : "");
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
        // coordinates is still recognised as sending. An OCR line adds the text seen there.
        var atPoint = t.Element is null && t.Point is not null ? t.AtPoint : null;
        var pointName = string.Join(' ', new[] { atPoint?.Name, t.PointText }.Where(x => !string.IsNullOrWhiteSpace(x)));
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
        };
        if (ctx.TargetIsPassword && action is "type" or "set_value") s.Secret = true;
        var risk = await Confirm(ctx, t.Label, focused?.Value, ct, TabOfWindow(t.Window)?.Url);
        _approvedOnFocus = _approved is not null && focused is not null && t.Point is null; // a point names its own target
        return risk;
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
        var now = ok with { App = w.App, WindowTitle = w.Title, Host = tab is null ? null : HostOf(tab.Url) };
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
            ["kind"] = "policy_allow", ["action"] = ctx.Action, ["app"] = ctx.Host ?? ctx.App, ["title"] = Format.Clip(ctx.WindowTitle, 60),
            ["what"] = verdict.Kind, ["reason"] = verdict.Reason, ["rule"] = rule.ToString(),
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
                Windows.WindowOp(t.Hwnd, A.Str(a, "op")!, r?.ElementAtOrDefault(0), r?.ElementAtOrDefault(1),
                    r is { Length: 4 } ? r[2] : null, r is { Length: 4 } ? r[3] : null);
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
                return (Quietly(() => Uia.Invoke(e)) ? "invoke" : "invoke(pending)", "");
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanInvoke)
                                && (method == "pattern" || n.Role is "button" or "menuitem" or "link" or "split"):
                return (Quietly(() => Uia.Invoke(e)) ? "invoke" : "invoke(pending)", "");
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanToggle) && n.Role is "check" or "radio":
                Quietly(() => Uia.Toggle(e));
                return ("toggle", " " + StateOf(t));
            case "click" when e is not null && patterns && n!.Has(ElementFlags.CanSelect) && n.Role is "tabitem" or "radio":
                Quietly(() => Uia.Select(e));
                return ("select", "");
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
                await Foreground(() => { FocusForTyping(t); Input.Keys(KeySyntax.Parse("Enter")); return 0; }, ct, keyboard: true);
                return ("value+enter", ValueSuffix(e));
            }
            case "scroll" when e is not null && (A.Int(a, "dy") ?? 0) == 0 && (A.Int(a, "dx") ?? 0) == 0:
                return Uia.TryScrollIntoView(e) ? ("uia", "") : throw new UcaException(ErrorCodes.NotInteractable, "cannot scroll element into view");
            case "scroll" when e is not null && patterns && n!.Has(ElementFlags.CanScroll):
                Uia.ScrollBy(e, A.Int(a, "dy") ?? 0, A.Int(a, "dx") ?? 0);
                return ("uia", "");
        }

        // ---- foreground burst: real cursor/keyboard for a moment, then the user's window and cursor are restored ----
        switch (action)
        {
            case "launch":
            {
                var plan = t.Launch ?? throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
                // The shield and hold stay until spike S9 measures whether launched windows steal focus (C8): each launch
                // is journaled, with the live foreground-lock timeout, as a sample for it.
                long idleMs = 0, ms = 0;
                bool tookFocus = false;
                var win = await Foreground(() =>
                {
                    idleMs = Environment.TickCount64 - Monitor.LastInputTick;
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
                // The new window becomes the session's working window: later keys/text without a target go there.
                s.LastWindow = (nint)win.Handle;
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
                    else Input.Click(p.X, p.Y, action == "right_click" ? "right" : "left", action == "double_click" ? 2 : 1);
                    return ("mouse", "");
                }, ct);
            case "type":
            {
                var text = A.Str(a, "text") ?? throw new UcaException(ErrorCodes.BadArgs, "type needs text");
                return await Foreground(() =>
                {
                    FocusForTyping(t);
                    GuardFocus(s, t, action, null, text, approved);
                    if (A.Bool(a, "clear")) Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                    return (EnterText(s, t, text, a, approved), ValueSuffix(e));
                }, ct, shieldMs: 4000, keyboard: true);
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
                }, ct, shieldMs: 4000, keyboard: true);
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
                }, ct, keyboard: true);
            }
            case "scroll":
            {
                int dy = A.Int(a, "dy") ?? 0, dx = A.Int(a, "dx") ?? 0;
                return await Foreground(() =>
                {
                    var p = t.Point is not null || e is not null ? PointOf(t) : t.Window!.Bounds.Center;
                    Input.Wheel(p.X, p.Y, dy == 0 && dx == 0 ? 3 : dy, dx);
                    return ("wheel", "");
                }, ct);
            }
            case "drag":
                return await Foreground(() =>
                {
                    var from = PointOf(t);
                    var to = DragDestination(a, t);
                    Windows.Activate(t.Hwnd, Input);
                    Input.Drag(from.X, from.Y, to.X, to.Y);
                    return ("mouse", "");
                }, ct);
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
            if (focused?.Has(ElementFlags.CanValue) == true)
            {
                var tail = Squash(text.Length > 24 ? text[^24..] : text);
                pasted = () => Squash((t.Element is { } e ? Uia.CurrentValue(e) : Uia.FocusedElement(out _)?.Value) ?? "").Contains(tail);
            }
            // The user's clipboard could not be saved (another app holds it): type instead of destroying it.
            if (ClipboardPaste.Paste(Input, text, pasted))
            {
                Dist().ClipboardSwap = true;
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

    static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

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
        if (t.Element is { } e && !e.Node.Has(ElementFlags.Focused))
        {
            try { Uia.Focus(e); }
            catch (UcaException)
            {
                var p = PointOf(t);
                BeforeMouse(t.Hwnd);
                Input.Click(p.X, p.Y);
            }
        }
        else if (t.Point is not null)
        {
            var p = PointOf(t);
            BeforeMouse(t.Hwnd);
            Input.Click(p.X, p.Y);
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
            return e.Node.Bounds.Center;
        }
        if (to.Length > 1 && to[0] == 'e' && int.TryParse(to.AsSpan(1), out var id))
            return Uia.Resolve(t.Hwnd, id).Node.Bounds.Center;
        throw new UcaException(ErrorCodes.BadArgs, $"bad drag destination '{to}'");
    }

    // ---- wait / conditions -------------------------------------------------------------------------------------

    public async Task<string> Wait(Session s, JsonElement a, CancellationToken ct)
    {
        var cond = A.Obj(a, "until") ?? throw new UcaException(ErrorCodes.BadArgs, "wait needs until: {condition}");
        var sw = Stopwatch.StartNew();
        await WaitFor(s, cond, Math.Clamp(A.Int(a, "timeoutMs") ?? 10_000, 0, 300_000), ct);
        return $"ok {sw.ElapsedMilliseconds}ms\n" + Delta(s);
    }

    async Task WaitFor(Session s, JsonElement cond, int timeoutMs, CancellationToken ct)
    {
        var stats = new WaitStats();
        try { await WaitForCore(s, cond, timeoutMs, stats, ct); }
        finally { NoteWait(stats); }
    }

    async Task WaitForCore(Session s, JsonElement cond, int timeoutMs, WaitStats stats, CancellationToken ct)
    {
        if (A.Int(cond, "stable") is int quiet)
        {
            stats.End("stable");
            await State.WaitQuietAsync(quiet, timeoutMs, ct);
            return;
        }
        var start = Environment.TickCount64;
        var deadline = start + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var checkedAt = Environment.TickCount64;
            var read = t_read = [];
            bool met = false;
            string? undecided = null;
            UiaService.Polling = true;
            // A busy or hung app answers neither yes nor no: keep polling until the wait's own deadline.
            try { met = Eval(s, cond); }
            catch (UcaException e) when (e.Code is ErrorCodes.AppBusy or ErrorCodes.AppHung) { undecided = e.Code; }
            finally { t_read = null; UiaService.Polling = false; }
            long now = Environment.TickCount64, checkMs = now - checkedAt;
            stats.NoteCheck(checkMs);
            if (met) return;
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
            var change = State.NextChange;
            stats.NoteWake(byEvent: await Task.WhenAny(change, Task.Delay(poll, ct)) == change);
            long rest;
            while ((rest = Math.Min(Uia.PollDelayMs(read, checkedAt, Monitor.LastKeyTick), deadline - Environment.TickCount64)) > 0)
                await Task.Delay((int)rest, ct);
        }
    }

    bool Eval(Session s, JsonElement c)
    {
        if (A.Get(c, "any") is { ValueKind: JsonValueKind.Array } any) return any.EnumerateArray().Any(x => Eval(s, x));
        if (A.Get(c, "all") is { ValueKind: JsonValueKind.Array } all) return all.EnumerateArray().All(x => Eval(s, x));
        if (A.Obj(c, "not") is { } not) return !Eval(s, not);
        if (A.Obj(c, "window") is { } ws && !c.TryGetProperty("role", out _) && WindowSelector.FromJson(ws) is { } wsel && c.EnumerateObject().Count() == 1)
            return Windows.List(hidden: wsel.Hidden).Any(wsel.Matches);
        if (A.Obj(c, "fg") is { } fgs && WindowSelector.FromJson(fgs) is { } fsel)
            return Windows.Describe(WindowService.Foreground()) is { } fw && fsel.Matches(fw);
        if (A.Get(c, "gone") is { } gone)
        {
            if (gone.ValueKind == JsonValueKind.String) return !RefAlive(s, gone.GetString()!);
            if (WindowSelector.FromJson(gone) is { } gsel) return !Windows.List(hidden: gsel.Hidden).Any(gsel.Matches);
        }
        if (A.Obj(c, "exists") is { } ex) return FindIn(s, ex, Selector.FromJson(ex)) > 0;
        if (A.Str(c, "text") is { } text) return FindIn(s, c, new Selector { NameContains = text }) > 0;
        throw new UcaException(ErrorCodes.BadArgs, $"unknown condition {Format.Clip(c.GetRawText(), 120)}");
    }

    /// <summary>Windows the running wait check read through UIA, so its next check can wait for their budget.</summary>
    [ThreadStatic] static List<nint>? t_read;

    int FindIn(Session s, JsonElement scope, Selector? sel)
    {
        if (sel is null) throw new UcaException(ErrorCodes.BadArgs, "condition needs an element selector");
        nint hwnd;
        try
        {
            var winRef = A.Str(scope, "window");
            var winObj = A.Obj(scope, "window");
            if (winRef is not null) hwnd = Windows.HandleOf(winRef);
            else if (winObj is { } wo && WindowSelector.FromJson(wo) is { } wsel)
            {
                var w = Windows.List(hidden: wsel.Hidden).FirstOrDefault(wsel.Matches);
                if (w is null) return 0;
                hwnd = (nint)w.Handle;
            }
            else hwnd = SessionWindow(s);
            TrayWindows.RefuseRead(Windows.Describe(hwnd)); // a hidden Electron/Qt tree is not trusted: no match
            t_read?.Add(hwnd);
            return Uia.FindLean(hwnd, sel).Count;
        }
        catch (UcaException e) when (e.Code is ErrorCodes.StaleRef or ErrorCodes.TargetNotFound or ErrorCodes.WindowHidden) { return 0; }
    }

    bool RefAlive(Session s, string r)
    {
        try
        {
            var p = Ref.Parse(r);
            var h = Windows.HandleOf(p.ScopeRef);
            if (p.Item == 'e')
            {
                t_read?.Add(h); // a re-created element costs a rebind (a full FindAll): the next check waits for it
                Uia.Resolve(h, p.ItemId);
            }
            return true;
        }
        // Only a vanished window or element is gone; APP_BUSY / APP_HUNG mean "not known yet" and reach WaitFor.
        catch (UcaException e) when (e.Code is ErrorCodes.StaleRef or ErrorCodes.TargetNotFound) { return false; }
    }
}
