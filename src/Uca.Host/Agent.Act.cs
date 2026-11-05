using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Uca.Core;
using Uca.Windows;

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
        return line + "\n" + await Effects(s, ct) + Delta(s);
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
        if (!leaseHeld) NoteUserWindow();
        string label = action;
        string? app = null;
        var risk = Risk.R1;
        Ui.SetBusy(true);
        try
        {
            var target = A.Str(a, "target");
            if (IsTabRef(target, out var tabRef) || action is "navigate" or "tab" or "eval")
            {
                label = target ?? action;
                s.LastActWindow = 0;
                s.LastActTab = target is null ? 0 : tabRef.ScopeId;
                if (target is not null) try { var tab = Browser.Tab(tabRef.ScopeId); app = $"{tab.Browser}:{HostOf(tab.Url)}"; } catch (UcaException) { }
                var (bvia, bextra, brisk) = await ActBrowser(s, action, a, target is null ? null : tabRef, ct);
                risk = brisk;
                if (A.Obj(a, "expect") is { } bexp) { await WaitFor(s, bexp, A.Int(a, "timeoutMs") ?? 5000, ct); bextra += " expect=ok"; }
                Log(s, "act", label, sw, extra: new() { ["action"] = action, ["app"] = app, ["risk"] = risk.ToString(), ["via"] = bvia });
                return $"ok {action} {label} via={bvia} {sw.ElapsedMilliseconds}ms{bextra}";
            }
            var t = Resolve(s, action, a);
            label = t.Label;
            app = t.Window?.App;
            s.LastActWindow = t.Hwnd;
            s.LastActTab = 0;
            if (t.Element?.Node.Has(ElementFlags.Password) == true) s.Secret = true;
            risk = await Gate(action, a, t);
            var (via, extra) = await Perform(s, action, a, t, ct);
            if (A.Obj(a, "expect") is { } exp)
            {
                await WaitFor(s, exp, A.Int(a, "timeoutMs") ?? 5000, ct);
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
            Input.EndAction();
            Ui.SetBusy(false);
            if (!leaseHeld)
            {
                NoteUserWindow(end: true);
                _lease.Release();
            }
        }
    }

    Target Resolve(Session s, string action, JsonElement a)
    {
        var t = ResolveCore(s, action, a);
        if (t.Element is not null) s.RefWindows.Add(t.Hwnd); // its eN is in this result's label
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
    UiaService.Entry? InnerField(nint hwnd, UiaService.Entry e)
    {
        var inner = Uia.Find(hwnd, new Selector { Role = "edit" }, e.Node.Id, limit: 5).LastOrDefault(IsField);
        return inner is null ? null : Uia.Resolve(hwnd, inner.Id);
    }

    Target ResolveCore(Session s, string action, JsonElement a)
    {
        if (action == "launch") return new Target(0, null, null, null, $"\"{A.Str(a, "app")}\"");

        var target = A.Str(a, "target");
        var winSel = A.Obj(a, "window") is { } w ? WindowSelector.FromJson(w) : null;
        var query = A.Obj(a, "query") is { } q ? Selector.FromJson(q) : null;
        var at = A.Ints(a, "at");

        // Capture-relative targets: c7 + at, or OCR line c7.o3.
        if (target is not null && target.StartsWith('c') && Ref.TryParse(target, out var cr) && cr.Scope == 'c')
        {
            var cap = Capture.Get(cr.ScopeId);
            (int X, int Y) p;
            if (cr.Item == 'o')
            {
                var line = cap.Lines.FirstOrDefault(l => l.Id == cr.ItemId)
                           ?? throw new UcaException(ErrorCodes.StaleRef, $"{target} not found (capture with ocr:true)");
                p = line.Bounds.Center;
            }
            else if (at is { Length: 2 }) p = cap.ToScreen(at[0], at[1]);
            else throw new UcaException(ErrorCodes.BadArgs, $"{target} needs at:[x,y] (image pixels) or an OCR ref like {target}.o1");
            // A window capture keeps its window: the point belongs to it even if another window covers it now.
            var hw = cap.Hwnd != 0 && Windows.Describe(cap.Hwnd) is { } cw && cw.Bounds.Contains(p.X, p.Y) ? cap.Hwnd : WindowService.WindowAt(p.X, p.Y);
            return PointTarget(action, a, hw, Windows.Describe(hw), p, $"{target}@({p.X},{p.Y})");
        }

        nint hwnd;
        int? elem;
        if (target is null && winSel is null && query is null && at is null)
        {
            // Keys/text go to the window this session works with, never to whatever happens to have focus; into the
            // text field it picked last, if any.
            hwnd = s.LastWindow != 0 && Windows.Describe(s.LastWindow) is not null ? s.LastWindow : WindowService.Foreground();
            elem = null;
            if (s.Field.Hwnd == hwnd)
                try { elem = Uia.Resolve(hwnd, s.Field.Id).Node.Id; }
                catch (UcaException) { s.Field = default; }
        }
        else (hwnd, elem) = ResolveScope(s, target, winSel);

        var info = Windows.Describe(hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, "window closed");
        if (info.Has(WindowFlags.Elevated))
            throw new UcaException(ErrorCodes.ElevatedTarget, $"{info.Id} {info.App} runs as administrator; UCA cannot control it (by design)");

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
            return PointTarget(action, a, hwnd, info, p, $"{info.Id}@({at[0]},{at[1]})");
        }
        return new Target(hwnd, info, null, null, $"{info.Id} \"{Format.Clip(info.Title, 40)}\"");
    }

    /// <summary>
    /// A point is matched to the UI Automation element under it in its window (works while covered). A button or a
    /// text field there is then handled like its ref: in the background, without the real cursor.
    /// </summary>
    Target PointTarget(string action, JsonElement a, nint hwnd, WindowInfo? info, (int X, int Y) p, string label)
    {
        var hit = hwnd != 0 && info is not null && !info.Has(WindowFlags.Elevated) && A.Str(a, "method") != "input"
            ? Uia.ElementAtIn(hwnd, p.X, p.Y, n => ClicksInBackground(n) || IsField(n)) : null;
        if (hit is { } h && (action == "click" && ClicksInBackground(h.Node) || action is "click" or "focus" or "type" or "set_value" && IsField(h.Node)))
            return new Target(hwnd, info, h, p, $"{label} → {info!.Id}.e{h.Node.Id} {h.Node.Role} \"{Format.Clip(h.Node.Name, 40)}\"");
        return new Target(hwnd, info, null, p, label) { AtPoint = hit?.Node };
    }

    /// <summary>Clicks that Perform runs through a pattern (keep in sync with its background cases).</summary>
    internal static bool ClicksInBackground(ElementNode n) =>
        n.Has(ElementFlags.CanInvoke) && n.Role is "button" or "menuitem" or "link" or "split"
        || n.Has(ElementFlags.CanToggle) && n.Role is "check" or "radio"
        || n.Has(ElementFlags.CanSelect) && n.Role is "tabitem" or "radio";

    internal static bool IsField(ElementNode n) =>
        n.Role == "edit" && n.Has(ElementFlags.CanValue) && !n.Has(ElementFlags.ReadOnly) && !n.Has(ElementFlags.Password);

    /// <summary>Risk check; R3 blocks until the user physically clicks "Разрешить".</summary>
    async Task<Risk> Gate(string action, JsonElement a, Target t)
    {
        var focused = t.Element is null && action is "type" or "key" ? Uia.FocusedElement(out _) : null;
        // A screen point has no name of its own: ask UI Automation what is under it, so a "Send" button clicked by
        // coordinates is still recognised as sending.
        var atPoint = t.Element is null && t.Point is not null ? t.AtPoint : null;
        var ctx = new ActionContext
        {
            Action = action,
            App = t.Window?.App,
            WindowTitle = t.Window?.Title,
            Role = t.Element?.Node.Role ?? atPoint?.Role ?? focused?.Role,
            Name = t.Element?.Node.Name ?? (t.Point is not null ? atPoint?.Name : focused?.Name),
            Keys = A.Str(a, "keys"),
            Text = A.Str(a, "text"),
            Op = A.Str(a, "op"),
            TargetIsPassword = (t.Element?.Node ?? atPoint ?? focused)?.Has(ElementFlags.Password) ?? false,
            ByPoint = t.Element is null && t.Point is not null,
        };
        return await Confirm(ctx, t.Label, focused?.Value);
    }

    /// <summary>
    /// Risk check. R3 runs without asking only if a user-approved policy rule names this kind of action in this
    /// app/site (journaled); otherwise it blocks until the user physically clicks "Разрешить" (5 min, then refusal).
    /// </summary>
    async Task<Risk> Confirm(ActionContext ctx, string label, string? fieldValue)
    {
        var verdict = RiskClassifier.Classify(ctx);
        var (risk, reason) = (verdict.Risk, verdict.Reason);
        if (risk < Risk.R3) return risk;
        if (Policy.Active.Match(ctx, verdict.Kind) is { } rule)
        {
            Journal.Write(new()
            {
                ["kind"] = "policy_allow", ["action"] = ctx.Action, ["app"] = ctx.Host ?? ctx.App, ["title"] = Format.Clip(ctx.WindowTitle, 60),
                ["what"] = verdict.Kind, ["reason"] = reason, ["rule"] = rule.ToString(),
            });
            return Risk.R3;
        }

        var details = new StringBuilder();
        details.Append("Приложение: ").Append(ctx.App).Append(" — «").Append(Format.Clip(ctx.WindowTitle, 60)).Append("»\n");
        if (ctx.Host is not null) details.Append("Сайт: ").Append(ctx.Host).Append('\n');
        details.Append("Цель: ").Append(label).Append('\n');
        details.Append("Почему спрашиваю: ").Append(reason).Append('\n');
        if (ctx.Text is { Length: > 0 } txt) details.Append(ctx.Action == "eval" ? "Код: «" : "Текст: «").Append(Format.Clip(txt, 160)).Append("»\n");
        if (ctx.Keys is not null) details.Append("Клавиши: ").Append(ctx.Keys).Append('\n');
        if (fieldValue is { Length: > 0 } fv) details.Append("В поле сейчас: «").Append(Format.Clip(fv, 160)).Append("»\n");

        var answer = await Ui.ConfirmAsync($"Агент хочет выполнить: {ctx.Action} {Format.Clip(ctx.Name ?? ctx.Keys ?? "", 40)}",
            details.ToString(), TimeSpan.FromMinutes(5));
        return answer switch
        {
            true => Risk.R3,
            false => throw new UcaException(ErrorCodes.ConfirmationDenied, $"user denied: {reason}"),
            null => throw new UcaException(ErrorCodes.ConfirmationTimeout, $"no answer from the user in 5 min: {reason}"),
        };
    }

    async Task<(string Via, string Extra)> Perform(Session s, string action, JsonElement a, Target t, CancellationToken ct)
    {
        var method = A.Str(a, "method") ?? "auto";
        bool patterns = method != "input";
        var e = t.Element;
        var n = e?.Node;

        if (t.Hwnd != 0 && action is not ("window" or "launch") && Windows.IsHung(t.Hwnd))
            throw new UcaException(ErrorCodes.AppHung, $"{t.Window?.Id} {t.Window?.App} is not responding", retryable: true);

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
                var app = A.Str(a, "app") ?? throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
                var win = await Foreground(() => Windows.Launch(app, A.Str(a, "args"), A.Int(a, "timeoutMs") ?? 15000), ct, shieldMs: 6000);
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
                    if (A.Bool(a, "clear")) Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                    return (EnterText(t, text, a), ValueSuffix(e));
                }, ct, shieldMs: 4000, keyboard: true);
            }
            case "set_value":
            {
                var text = A.Str(a, "text") ?? A.Str(a, "value") ?? throw new UcaException(ErrorCodes.BadArgs, "set_value needs text");
                return await Foreground(() =>
                {
                    FocusForTyping(t);
                    Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                    return (EnterText(t, text, a), ValueSuffix(e));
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
                    Input.Keys(chords);
                    return ("keys", "");
                }, ct, keyboard: true);
            }
            case "scroll":
            {
                int dy = A.Int(a, "dy") ?? 0, dx = A.Int(a, "dx") ?? 0;
                return await Foreground(() =>
                {
                    var p = t.Point ?? (e is not null ? PointOf(t) : t.Window!.Bounds.Center);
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
    string EnterText(Target t, string text, JsonElement a)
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
            ClipboardPaste.Paste(Input, text, pasted);
            return "paste";
        }
        Input.Text(text, A.Int(a, "chunk") ?? 40, A.Int(a, "delayMs") ?? 2, A.Int(a, "wordPauseMs") ?? (multiWord ? 80 : 0));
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

    string ValueSuffix(UiaService.Entry? e)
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
        else if (t.Point is { } p)
        {
            BeforeMouse(t.Hwnd);
            Input.Click(p.X, p.Y);
        }
    }

    (int X, int Y) PointOf(Target t)
    {
        if (t.Point is { } p) return p;
        if (t.Element is not { } e) return t.Window!.Bounds.Center;
        if (e.Node.Has(ElementFlags.Offscreen) || e.Node.Bounds.IsEmpty)
        {
            Uia.TryScrollIntoView(e);
            e = Uia.Resolve(t.Hwnd, e.Node.Id);
        }
        var visible = t.Window is null ? e.Node.Bounds : e.Node.Bounds.Intersect(t.Window.Bounds);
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
        if (A.Int(cond, "stable") is int quiet)
        {
            await State.WaitQuietAsync(quiet, timeoutMs, ct);
            return;
        }
        var start = Environment.TickCount64;
        var deadline = start + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var checkedAt = Environment.TickCount64;
            if (Eval(s, cond)) return;
            long now = Environment.TickCount64, checkMs = now - checkedAt;
            if (now >= deadline)
                throw new UcaException(ErrorCodes.Timeout, $"condition not met in {timeoutMs}ms: {Format.Clip(cond.GetRawText(), 160)}", retryable: true);
            // Window-level changes wake us immediately; element-level ones are polled — fast at first, when most UIs
            // react, slower in long waits (a chat reply). Each check is work on the app's UI thread (a full search in
            // Telegram takes ~300 ms), so checks never take more than a fifth of its time, wake-ups included.
            long elapsed = now - start;
            int poll = elapsed < 1000 ? 40 : elapsed < 15_000 ? 120 : 500;
            await Task.WhenAny(State.NextChange, Task.Delay(poll, ct));
            long rest = Math.Min(checkedAt + checkMs * 5, deadline) - Environment.TickCount64;
            if (rest > 0) await Task.Delay((int)rest, ct);
        }
    }

    bool Eval(Session s, JsonElement c)
    {
        if (A.Get(c, "any") is { ValueKind: JsonValueKind.Array } any) return any.EnumerateArray().Any(x => Eval(s, x));
        if (A.Get(c, "all") is { ValueKind: JsonValueKind.Array } all) return all.EnumerateArray().All(x => Eval(s, x));
        if (A.Obj(c, "not") is { } not) return !Eval(s, not);
        if (A.Obj(c, "window") is { } ws && !c.TryGetProperty("role", out _) && WindowSelector.FromJson(ws) is { } wsel && c.EnumerateObject().Count() == 1)
            return Windows.List().Any(wsel.Matches);
        if (A.Obj(c, "fg") is { } fgs && WindowSelector.FromJson(fgs) is { } fsel)
            return Windows.Describe(WindowService.Foreground()) is { } fw && fsel.Matches(fw);
        if (A.Get(c, "gone") is { } gone)
        {
            if (gone.ValueKind == JsonValueKind.String) return !RefAlive(s, gone.GetString()!);
            if (WindowSelector.FromJson(gone) is { } gsel) return !Windows.List().Any(gsel.Matches);
        }
        if (A.Obj(c, "exists") is { } ex) return FindIn(s, ex, Selector.FromJson(ex)) > 0;
        if (A.Str(c, "text") is { } text) return FindIn(s, c, new Selector { NameContains = text }) > 0;
        throw new UcaException(ErrorCodes.BadArgs, $"unknown condition {Format.Clip(c.GetRawText(), 120)}");
    }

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
                var w = Windows.List().FirstOrDefault(wsel.Matches);
                if (w is null) return 0;
                hwnd = (nint)w.Handle;
            }
            else hwnd = s.LastWindow != 0 ? s.LastWindow : WindowService.Foreground();
            return Uia.Find(hwnd, sel, limit: 1).Count;
        }
        catch (UcaException e) when (e.Code is ErrorCodes.StaleRef or ErrorCodes.TargetNotFound) { return 0; }
    }

    bool RefAlive(Session s, string r)
    {
        try
        {
            var p = Ref.Parse(r);
            var h = Windows.HandleOf(p.ScopeRef);
            if (p.Item == 'e') Uia.Resolve(h, p.ItemId);
            return true;
        }
        catch (UcaException) { return false; }
    }
}
