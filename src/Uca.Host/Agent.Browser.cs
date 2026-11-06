using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

public sealed partial class Agent
{
    public BrowserHub Browser { get; } = new();

    static string TabLine(TabInfo t) =>
        $"{t.Ref} {t.Browser} \"{Format.Clip(t.Title, 70)}\" {Format.Clip(t.Url, 90)}{(t.Active ? " active" : "")}{(t.Status == "loading" ? " loading" : "")}{(t.Agent ? " agent" : "")}";

    /// <summary>UCA's own browser windows (P3.T10e) by browser connection and extension window id: their OS handles.</summary>
    readonly ConcurrentDictionary<(int Conn, int Window), nint> _agentWindows = new();

    /// <summary>
    /// The OS window the extension just made for UCA's tabs: the one app window of that browser that was not there
    /// before. Edge makes it a normal window although asked for a minimized one: minimized here too if it is not yet
    /// (without activating anything).
    /// </summary>
    async Task NoteAgentWindow(TabInfo tab, HashSet<nint> before, CancellationToken ct)
    {
        try
        {
            foreach (var gone in _agentWindows.Where(kv => !WindowService.Exists(kv.Value)).Select(kv => kv.Key).ToList()) _agentWindows.TryRemove(gone, out _);
            for (int i = 0; i < 30; i++)
            {
                // Made unfocused and showing the new tab: a window the user opened meanwhile has the focus or another page.
                var fresh = Windows.List().Where(w => w.App == tab.Browser && w.Kind == "app" && !before.Contains((nint)w.Handle)
                    && !w.Has(WindowFlags.Foreground) && (tab.Title.Length == 0 || w.Title.StartsWith(tab.Title, StringComparison.Ordinal))).ToList();
                if (fresh.Count == 1)
                {
                    _agentWindows[(tab.Conn, tab.WindowId)] = (nint)fresh[0].Handle;
                    if (!fresh[0].Has(WindowFlags.Minimized)) WindowService.Reminimize((nint)fresh[0].Handle);
                    return;
                }
                if (fresh.Count > 1) return; // another window opened meanwhile: it cannot be told which is UCA's
                await Task.Delay(50, ct);
            }
        }
        catch (Exception ex) { Host.Log.Error(ex, "agent window"); } // best effort: without it, input checks the focus anyway
    }

    /// <summary>A tab of UCA's own window: as the extension says, or in a window UCA saw made for it (an extension that reloaded forgot).</summary>
    bool IsAgentTab(TabInfo tab) => tab.Agent || _agentWindows.ContainsKey((tab.Conn, tab.WindowId));

    /// <summary>The agent window UCA knows for a browser connection, if any (handed back to an extension that forgot it).</summary>
    int? KnownAgentWindow(int conn) =>
        _agentWindows.Where(kv => kv.Key.Conn == conn && WindowService.Exists(kv.Value)).Select(kv => (int?)kv.Key.Window).FirstOrDefault();

    static string? HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : null;

    /// <summary>The active tab shown in a browser window (its address goes into the confirmation dialog).</summary>
    TabInfo? TabOfWindow(WindowInfo? w)
    {
        if (w is null) return null;
        // The one extension tab that shows this window; then without the unread counter ("(2) WhatsApp" in the window
        // while the pushed tab list still says "(1) WhatsApp"), only when a single tab fits.
        if (CoveringTab(w) is { } tab) return tab;
        if (!Browser.Connected) return null;
        var title = ConfirmContext.Title(w.Title);
        var fits = Browser.Tabs().Where(t => t.Active && t.Browser == w.App && ConfirmContext.Title(t.Title) is { Length: > 0 } tt
                                             && title.StartsWith(tt, StringComparison.Ordinal)).Take(2).ToList();
        return fits.Count == 1 ? fits[0] : null;
    }

    /// <summary>
    /// Site shown in a browser window that is driven through UI Automation (w-refs), so Enter in web.whatsapp.com is
    /// judged like Enter in WhatsApp: the extension tab that covers the window, else the window's own address field
    /// confirmed by the page document. Asked by the gate and again inside the burst (GuardFocus): the UIA answer is
    /// kept for a few seconds per window and title, so the keyboard burst does not wait on another tree walk.
    /// </summary>
    string? HostOfWindow(WindowInfo? w)
    {
        if (w is null) return null;
        if (TabOfWindow(w) is { } tab) return HostOf(tab.Url);
        if (BrowserUia.KindOf(w) == BrowserKind.None) return null;
        long now = Environment.TickCount64;
        if (_uiaHosts.TryGetValue(w.Handle, out var c) && c.Title == w.Title && now - c.At < UiaHostMs) return c.Host;
        var (bar, docs) = BrowserChromeOf(w);
        var host = BrowserUia.PageHost(bar, docs, w.Title);
        if (_uiaHosts.Count > 64) _uiaHosts.Clear();
        _uiaHosts[w.Handle] = (w.Title, now, host);
        return host;
    }

    const long UiaHostMs = 3000;
    readonly ConcurrentDictionary<long, (string Title, long At, string? Host)> _uiaHosts = new();

    /// <summary>
    /// The one extension tab shown in this browser window, if the extension covers it. Ambiguous titles (two windows
    /// on "New Tab") cover nothing: the window is then driven through UI Automation, never through the other window.
    /// </summary>
    TabInfo? CoveringTab(WindowInfo w)
    {
        if (!Browser.Connected) return null;
        var tabs = Browser.Tabs();
        int i = BrowserUia.CoveringTab(tabs.Select(t => (t.Browser, t.Title, t.Active)).ToList(), w);
        return i < 0 ? null : tabs[i];
    }

    /// <summary>
    /// The browser's address field and its top page documents, from a walk of the browser's own UI that never enters a
    /// document: a page field named like the address bar is never taken, and a heavy page costs nothing. A hung
    /// browser is not asked: every UIA call would wait seconds.
    /// </summary>
    (ElementNode? Bar, List<ElementNode> Docs) BrowserChromeOf(WindowInfo w)
    {
        if (Windows.IsHung((nint)w.Handle)) return (null, []);
        try
        {
            var hits = Uia.FindOutsideDocuments((nint)w.Handle, n => n.Role == "doc" || BrowserUia.IsAddressBar(n));
            return (hits.FirstOrDefault(BrowserUia.IsAddressBar), hits.Where(n => n.Role == "doc").ToList());
        }
        catch (UcaException) { return (null, []); }
    }

    /// <summary>The extension tab whose page a browser window's default observe shows instead of reading it (P3.T7).</summary>
    TabInfo? BridgeTabOf(WindowInfo info) => BrowserUia.KindOf(info) != BrowserKind.None ? CoveringTab(info) : null;

    /// <summary>
    /// A window observe's page read through the extension: short, so a page that does not answer (an alert open, a
    /// busy script, a breakpoint) leaves the window's own answer quick, with a pointer to its tab instead.
    /// </summary>
    const int InnerPageMs = 2500;

    /// <summary>
    /// navigate for a browser window no extension tab covers: the URL goes into its address field, then Enter in a
    /// keyboard burst. Enter is pressed only while that field (found outside the page) has the focus, never into a
    /// page form.
    /// </summary>
    async Task<(string Via, string Extra)> NavigateWindow(Target t, JsonElement a, CancellationToken ct)
    {
        var raw = A.Str(a, "url") ?? A.Str(a, "text") ?? throw new UcaException(ErrorCodes.BadArgs, "navigate needs url");
        var url = BrowserUia.NavigableUrl(raw)
                  ?? throw new UcaException(ErrorCodes.BadArgs, $"navigate opens http(s), file and about: pages only, not '{Format.Clip(raw, 60)}'");
        if (t.Window is not { } w || BrowserUia.KindOf(w) == BrowserKind.None)
            throw new UcaException(ErrorCodes.BadArgs, $"navigate needs a tab ref (tN) or a browser window, not {t.Label}");
        var found = BrowserChromeOf(w).Bar;
        if (found is null)
            throw new UcaException(ErrorCodes.TargetNotFound, $"no address field found in {t.Window?.Id} via UI Automation; navigate needs a browser window with one");
        var bar = t with { Element = Uia.Resolve(t.Hwnd, found.Id) };
        return await Foreground(() =>
        {
            FocusForTyping(bar);
            // The focus must be on that very field: a page field with the address bar's name or id never passes.
            if (WindowService.Foreground() != t.Hwnd || Uia.FocusedElement(out _) is not { } f || !BrowserUia.IsAddressBar(f)
                || !Uia.Resolve(t.Hwnd, found.Id).Node.Has(ElementFlags.Focused))
                throw new UcaException(ErrorCodes.FocusLost, $"the address field of {t.Window?.Id} did not take the focus; nothing was typed", retryable: true);
            Quietly(() => Uia.SetValue(bar.Element!, url));
            if (Uia.CurrentValue(bar.Element!) != url)
            {
                // Provider ignored the value: type it. Delete drops an inline autocompletion, so Enter opens this URL.
                Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                Input.Text(url);
                Input.Keys(KeySyntax.Parse("Delete"));
            }
            Input.Keys(KeySyntax.Parse("Enter"));
            return ("address+enter", "");
        }, ct, shieldMs: 4000, keyboard: true);
    }

    /// <summary>Element refs of a page the session has not read since it was reloaded or left are refused, not reused.</summary>
    static void CheckDoc(Session s, int tab, JsonElement res)
    {
        if (A.Str(res, "doc") is not { } doc) return; // older extension: no document ids
        if (s.TabDocs.TryGetValue(tab, out var seen) && seen != doc)
            throw new UcaException(ErrorCodes.StaleRef, $"t{tab} shows a different page than when this session read it (element numbers start over on every page); observe t{tab} again");
    }

    static void RememberDoc(Session s, int tab, JsonElement res)
    {
        if (A.Str(res, "doc") is { } doc) s.TabDocs[tab] = doc;
    }

    static bool IsTabRef(string? target, out Ref r)
    {
        r = default;
        return target is not null && target.StartsWith('t') && Ref.TryParse(target, out r) && r.Scope == 't';
    }

    /// <summary>Selector JSON passed to the content script, with roles normalized to the shared vocabulary.</summary>
    static Dictionary<string, object?> WebSelector(JsonElement q)
    {
        var d = new Dictionary<string, object?>();
        foreach (var p in q.EnumerateObject())
            d[p.Name] = p.Name == "role" && p.Value.ValueKind == JsonValueKind.String ? Roles.Normalize(p.Value.GetString()!) : p.Value;
        return d;
    }

    // ---- observe -----------------------------------------------------------------------------------------------

    public async Task<string> ObserveAsync(Session s, JsonElement a, CancellationToken ct)
    {
        var target = A.Str(a, "target");
        if (IsTabRef(target, out var r)) return await ObserveTab(s, r, a, ct);
        string? page = null;
        var text = await Task.Run(() => Observe(s, a, out page), ct);
        if (page is not null)
        {
            // The page of a browser window the extension shows (P3.T7), or of a covered Firefox, which hides its
            // content from UI Automation: read through the bridge.
            try { text += await ObserveTab(s, Ref.Parse(page), a, ct, inner: true, timeoutMs: InnerPageMs); }
            catch (UcaException) { text += $"(page content: observe {page})\n"; }
        }
        if (target is null or "desktop" && A.Obj(a, "window") is null && A.Obj(a, "query") is null && Browser.Connected)
            text += TabsSection(A.Bool(a, "tabs"));
        return text;
    }

    string TabsSection(bool all)
    {
        var tabs = Browser.Tabs();
        var shown = all ? tabs : tabs.Where(t => t.Active).ToList();
        var sb = new StringBuilder();
        foreach (var t in shown.Take(60)) sb.Append(TabLine(t)).Append('\n');
        if (!all && tabs.Count > shown.Count) sb.Append($"(+{tabs.Count - shown.Count} background tabs: observe {{tabs:true}})\n");
        return sb.ToString();
    }

    /// <param name="inner">Part of a window observe, which already reports the delta and journals the call.</param>
    async Task<string> ObserveTab(Session s, Ref r, JsonElement a, CancellationToken ct, bool inner = false, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        var tab = Browser.Tab(r.ScopeId);
        var sb = new StringBuilder(TabLine(tab)).Append('\n');
        int max = Math.Clamp(A.Int(a, "max") ?? 150, 1, 2000);
        JsonElement res;
        string strategy = A.Bool(a, "text") ? "dom_text" : A.Obj(a, "query") is not null ? "dom_query" : "dom";
        if (A.Bool(a, "text"))
        {
            // Read one char past the page, so the footer knows whether more follows.
            int offset = Math.Clamp(A.Int(a, "offset") ?? 0, 0, MaxTextOffset), take = Math.Clamp(A.Int(a, "max") ?? 6000, 100, Format.TreeChars);
            res = await Browser.Page(r.ScopeId, "act", new { id = r.Item == 'e' ? r.ItemId : (int?)null, action = "text", max = offset + take + 1 }, ct, timeoutMs);
            RememberDoc(s, r.ScopeId, res);
            sb.Append(Format.TextPage(A.Str(res, "text") ?? "", offset, take)).Append(Delta(s));
            Log(s, "observe", tab.Ref, sw);
            return sb.ToString();
        }
        if (A.Obj(a, "query") is { } q)
            res = await Browser.Page(r.ScopeId, "find", new { sel = WebSelector(q), max }, ct, timeoutMs);
        else
        {
            // changes:true answers with a diff against this session's last look at the same page, else the full view.
            bool changes = A.Bool(a, "changes") && !A.Bool(a, "full"), had = s.TabLines.TryGetValue(r.ScopeId, out var prev);
            if (changes && had) max = Math.Min(2000, Math.Max(max, prev.Lines.Count)); // fewer lines would read as gone
            res = await Browser.Page(r.ScopeId, "snapshot", new { max, offset = changes ? 0 : A.Int(a, "offset") ?? 0, full = A.Bool(a, "full") }, ct, timeoutMs);
            if (!A.Bool(a, "full") && (changes || (A.Int(a, "offset") ?? 0) == 0))
            {
                var url = A.Str(res, "url") ?? tab.Url;
                var lines = Format.LinesById(A.Str(res, "text") ?? "");
                s.TabLines[r.ScopeId] = (url, lines);
                if (changes && had && prev.Url == url)
                {
                    RememberDoc(s, r.ScopeId, res);
                    var diff = Format.Changes(tab.Ref, prev.Lines, lines, max, "web");
                    if (inner) return diff;
                    Log(s, "observe", tab.Ref, sw);
                    return diff + Delta(s);
                }
            }
        }
        RememberDoc(s, r.ScopeId, res); // the refs just shown belong to this page
        var body = A.Str(res, "text") ?? "";
        sb.Append("⟦untrusted:web⟧\n").Append(body.Length == 0 ? "(nothing found)" : Format.Fence(body)).Append("\n⟦/untrusted⟧\n");
        long pageMs = sw.ElapsedMilliseconds;
        if (inner) return sb.ToString();
        sb.Append(Delta(s));
        Log(s, "observe", tab.Ref, sw, extra: ObserveStats(strategy, pageMs, null));
        return sb.ToString();
    }

    // ---- act -----------------------------------------------------------------------------------------------------

    /// <summary>Browser path of act: tN / tN.eM targets, navigate, tab ops, eval.</summary>
    async Task<(string Via, string Extra, Risk Risk)> ActBrowser(Session s, string action, JsonElement a, Ref? tabRef, CancellationToken ct)
    {
        if (action == "tab" && A.Str(a, "op") == "open")
        {
            var url = A.Str(a, "url") ?? "about:blank";
            // P3.T10e: in UCA's own browser window, made minimized. The one this call makes appears during it: its
            // handle tells it apart from the user's windows from then on, whatever its title.
            var app = Browser.BrowserFor(A.Str(a, "browser"));
            var before = Windows.List().Where(w => w.App == app).Select(w => (nint)w.Handle).ToHashSet();
            var (t, created) = await Browser.Open(url, A.Str(a, "browser"), active: false, ct, agent: true, agentWindow: KnownAgentWindow);
            // Looked for in the background: the answer does not wait for the window (a headless browser shows none).
            if (created) _ = Task.Run(() => NoteAgentWindow(t, before, CancellationToken.None));
            s.LastActTab = int.Parse(t.Ref[1..]);
            return ("ext", (t.Agent ? " (in UCA's own browser window, minimized: the user's tabs stay as they are)\n"
                                    : " (background tab; the user's tab stays in front)\n") + TabLine(t), Risk.R1);
        }
        var r = tabRef ?? ActiveTabRef(s);
        var tab = Browser.Tab(r.ScopeId);
        s.LastActTab = r.ScopeId;
        int? elem = r.Item == 'e' ? r.ItemId : null;
        if (elem is null && A.Obj(a, "query") is { } q && action is not ("navigate" or "tab" or "eval"))
        {
            // Find-and-act in one call, like desktop targets: exactly one match (or nth) is required.
            var found = await Browser.Page(r.ScopeId, "find", new { sel = WebSelector(q), max = 20 }, ct);
            RememberDoc(s, r.ScopeId, found);
            var ids = A.Get(found, "ids") is { ValueKind: JsonValueKind.Array } arr ? arr.EnumerateArray().Select(x => x.GetInt32()).ToList() : [];
            int? nth = A.Int(q, "nth");
            if (ids.Count == 0) throw new UcaException(ErrorCodes.TargetNotFound, $"nothing matches {Format.Clip(q.GetRawText(), 80)} in t{r.ScopeId}", retryable: true);
            if (nth is null && ids.Count > 1)
                throw new UcaException(ErrorCodes.AmbiguousTarget, $"{ids.Count} elements match in t{r.ScopeId}; add nth or narrow the query")
                {
                    Context = Format.Clip((A.Str(found, "text") ?? "").Replace('\n', ';'), 300),
                };
            elem = ids[Math.Clamp(nth ?? 0, 0, ids.Count - 1)];
        }
        // Protocol 8: the element's value (typing appends to it, so the dialog shows it) and the button an Enter in it submits.
        string? fieldNow = null, submitNow = null;
        async Task<(string? Role, string? Name, bool Pwd)> Describe()
        {
            if (elem is int id)
            {
                var info = await Browser.Page(r.ScopeId, "describe", new { id }, ct);
                CheckDoc(s, r.ScopeId, info);
                (fieldNow, submitNow) = (A.Str(info, "value"), A.Str(info, "submit"));
                return (A.Str(info, "role"), A.Str(info, "name"), A.Bool(info, "pwd"));
            }
            if (action != "key") return default;
            // Keys without an element go to what the page has focused (a "focus" act may have put it on "Buy now").
            // An older extension without this op: unknown, judged by the keys alone.
            try
            {
                var f = await Browser.Page(r.ScopeId, "focused", new { }, ct);
                (fieldNow, submitNow) = (A.Str(f, "value"), A.Str(f, "submit"));
                return (A.Str(f, "role"), A.Str(f, "name"), false);
            }
            catch (UcaException) { return default; }
        }
        var (role, name, pwd) = await Describe();
        if (pwd) s.Secret = true;

        var ctx = new ActionContext
        {
            Action = action, App = tab.Browser, WindowTitle = tab.Title, Host = HostOf(tab.Url),
            Role = role, Name = name, Keys = A.Str(a, "keys"), Text = A.Str(a, "text") ?? A.Str(a, "value"), Op = A.Str(a, "op"), TargetIsPassword = pwd,
        };
        var risk = await Confirm(ctx, elem is null ? tab.Ref : $"{tab.Ref}.e{elem} {role} \"{Format.Clip(name, 40)}\"",
            action == "type" && !A.Bool(a, "clear") || action == "key" ? fieldNow : null, ct, tab.Url);
        // What the user approved (or a policy rule allowed): an Enter's form button of that same kind is covered by it.
        string? approvedKind = risk == Risk.R3 ? RiskClassifier.Classify(ctx).Kind : null;
        if (_approved is { } ok)
        {
            // The user may have taken minutes: the tab, its page and the element are read again and must be the approved
            // ones. Now for the page (DOM) paths, and again inside a burst after its idle wait (ForegroundAsync).
            async Task RecheckTab()
            {
                var nowTab = Browser.Tab(r.ScopeId);
                var (role2, name2, pwd2) = await Describe();
                var now = ok with { App = nowTab.Browser, WindowTitle = nowTab.Title, Host = HostOf(nowTab.Url), Role = role2, Name = name2, TargetIsPassword = pwd2 };
                ThrowIfStale(ConfirmContext.Stale(ok, now, tab.Url, nowTab.Url), tab.Ref);
            }
            await RecheckTab();
            _recheck = RecheckTab;
        }
        var method = A.Str(a, "method") ?? "auto";

        switch (action)
        {
            case "navigate":
            {
                var url = A.Str(a, "url") ?? A.Str(a, "text") ?? throw new UcaException(ErrorCodes.BadArgs, "navigate needs url");
                if (!url.Contains("://") && !url.StartsWith("about:")) url = "https://" + url;
                var before = tab.Url;
                var res = await Browser.TabCall(r.ScopeId, "tabs.navigate", new { url }, 25000, ct);
                // The pushed tab list lags; the navigate reply carries the fresh state.
                var now = tab with { Url = A.Str(res, "url") ?? tab.Url, Title = A.Str(res, "title") ?? tab.Title, Status = A.Str(res, "status") ?? "" };
                var note = now.Url == before && before != url ? " (page did not change: the URL was downloaded or blocked)" : "";
                return ("ext", note + "\n" + TabLine(now), risk);
            }
            case "tab":
            {
                var op = A.Str(a, "op") ?? "activate";
                if (op is not ("activate" or "close" or "reload" or "back" or "forward"))
                    throw new UcaException(ErrorCodes.BadArgs, "tab op: open|activate|close|reload|back|forward");
                if (op == "activate")
                {
                    bool elsewhere = await ForegroundAsync(async () =>
                    {
                        await Browser.TabCall(r.ScopeId, "tabs.activate", TabOnly, 20000, ct);
                        if (await BringBrowserWindow(tab) is not null) return false;
                        // Not found: maybe on another virtual desktop (BrowserWindow never answers with one there), and
                        // showing it would switch the user's desktop. Otherwise the browser is asked to show it (it may
                        // flash its button instead).
                        if (Windows.List().Any(w => w.App == tab.Browser && w.Has(WindowFlags.OtherDesktop))) return true;
                        await Browser.TabCall(r.ScopeId, "tabs.activate", null, 20000, ct);
                        return false;
                    }, ct, keepFocus: true);
                    return ("ext", elsewhere ? $" (tab selected; its {tab.Browser} window may be on another virtual desktop: not brought up)" : "", risk);
                }
                await Browser.TabCall(r.ScopeId, "tabs." + op, null, 20000, ct);
                return ("ext", "", risk);
            }
            case "eval":
            {
                var code = A.Str(a, "text") ?? throw new UcaException(ErrorCodes.BadArgs, "eval needs text: JS code");
                // Approved (or allowed) for this site: the page checks it still shows that site when the script runs,
                // since the tab may have navigated while the user was deciding.
                var res = await Browser.TabCall(r.ScopeId, "eval", new { code, host = ctx.Host }, 20000, ct);
                if (A.Str(res, "error") is { } err)
                    throw new UcaException(err.StartsWith("STALE_HOST", StringComparison.Ordinal) ? ErrorCodes.StaleRef : ErrorCodes.ActionFailed, "eval: " + err);
                return ("ext", "\n⟦untrusted:web⟧\n" + Format.Fence(Format.Clip(A.Str(res, "value"), 4000)) + "\n⟦/untrusted⟧", risk);
            }
            case "key":
            {
                var chords = KeySyntax.Parse(A.Str(a, "keys") ?? throw new UcaException(ErrorCodes.BadArgs, "key needs keys"));
                if (chords.Any(c => c.Key == "enter")) JudgeSubmit(ctx, submitNow, elem is int ke ? $"{tab.Ref}.e{ke}" : tab.Ref, approvedKind);
                await InTabBurst(tab, async () =>
                {
                    await Browser.TabCall(r.ScopeId, "tabs.activate", TabOnly, 5000, ct);
                    // Keys go to whatever is in front: never to the user's window (even of the same browser) when the
                    // tab's own window could not be found or did not come up.
                    if (await BringBrowserWindow(tab) is not { } bw || WindowService.Foreground() != (nint)bw.Handle)
                        throw new UcaException(ErrorCodes.FocusLost, $"could not bring the {tab.Browser} window of {tab.Ref} to the front; nothing was typed", retryable: true);
                    if (elem is int kid) await PageInBurst(r.ScopeId, "act", new { id = kid, action = "focus" }, ct);
                    await ShowPageForInput(tab, r.ScopeId, (nint)bw.Handle, ct);
                    if (risk == Risk.R3)
                    {
                        // Approved on what the page had focused: activating the tab may have moved it (unreadable: changed).
                        if (_approved is { } fok && elem is null)
                        {
                            var (fr, fn, fp) = await Describe();
                            ThrowIfStale(ConfirmContext.Stale(fok, fok with { Role = fr, Name = fn, TargetIsPassword = fp }), tab.Ref);
                        }
                        Input.Keys(chords);
                        return;
                    }
                    // Tab/arrows (or a first Enter) move the page's focus: judge every later Enter/Space on what it reached.
                    var batch = new List<KeyChord>();
                    foreach (var c in chords)
                    {
                        bool press = c.Key is "enter" or "space";
                        for (int n = 0; n < (press ? c.Repeat : 1); n++)
                        {
                            var one = press ? c with { Repeat = 1 } : c;
                            if (press && (batch.Count > 0 || n > 0))
                            {
                                Input.Keys(batch);
                                batch.Clear();
                                await Task.Delay(40, ct);
                                await GuardTabFocus(r.ScopeId, ctx, one.ToString(), ct);
                            }
                            batch.Add(one);
                        }
                    }
                    Input.Keys(batch);
                }, ct);
                return ("keys", "", risk);
            }
            case "scroll" when elem is null:
                await Browser.Page(r.ScopeId, "act", new { action = "scroll", dx = A.Int(a, "dx") ?? 0, dy = A.Int(a, "dy") ?? 3 }, ct);
                return ("dom", "", risk);
        }

        if (elem is not int e) throw new UcaException(ErrorCodes.BadArgs, $"{action} needs an element target like {tab.Ref}.e12");

        // P3.T10c: "\n" is Enter here too, and a real one: pages act on a trusted keydown only (a messenger sends on it).
        if (action == "type" && method == "auto" && A.Str(a, "text") is { } typed && typed.Contains('\n'))
        {
            JudgeSubmit(ctx, submitNow, $"{tab.Ref}.e{e}", approvedKind); // before anything is typed
            return (await TypeWithEnter(tab, e, typed, A.Bool(a, "clear"), risk, approvedKind, ctx, ct), "", risk);
        }

        bool trusted = method == "input" || action == "hover";
        if (!trusted && action is "click" or "double_click" or "right_click")
        {
            var rect = await Browser.Page(r.ScopeId, "act", new { id = e, action = "rect" }, ct);
            trusted = A.Bool(rect, "needTrusted") || action == "right_click";
        }
        if (trusted)
        {
            await InTabBurst(tab, async () =>
            {
                var p = await TrustedPoint(r.ScopeId, tab, e, ct);
                BeforeMouse(p.Hwnd); // the real cursor: the browser must really be in front under it, not behind the user's window
                await ShowPageForInput(tab, r.ScopeId, p.Hwnd, ct); // and the page shown again, or the browser drops the click
                switch (action)
                {
                    case "hover": Input.Move(p.X, p.Y); break;
                    case "type" or "set_value":
                        Input.Click(p.X, p.Y, target: p.Hwnd);
                        if (action == "set_value" || A.Bool(a, "clear")) Input.Keys(KeySyntax.Parse("Ctrl+A Backspace"));
                        Input.Text(A.Str(a, "text") ?? A.Str(a, "value") ?? "");
                        break;
                    default:
                        Input.Click(p.X, p.Y, action == "right_click" ? "right" : "left", action == "double_click" ? 2 : 1, p.Hwnd);
                        break;
                }
            }, ct);
            return ("os", "", risk);
        }

        var result = await Browser.Page(r.ScopeId, "act", new
        {
            id = e, action, text = A.Str(a, "text") ?? A.Str(a, "value"), clear = A.Bool(a, "clear"),
            dx = A.Int(a, "dx") ?? 0, dy = A.Int(a, "dy") ?? 0,
        }, ct);
        if (role == "link" && action is "click" or "double_click") s.ExpectNav = true;
        var v = A.Str(result, "value");
        if (A.Bool(result, "already")) return ("dom", $" (already {(action == "select" ? "selected" : action + "ed")}: nothing clicked)", risk);
        return ("dom", v is { Length: > 0 } && !pwd ? $" =\"{v}\"" : "", risk);
    }

    /// <summary>Page calls inside a keyboard burst: short, so a page that hangs never holds the user's input for long.</summary>
    const int BurstPageMs = 2000;

    /// <summary>A page call inside a burst: short, and the user's input stays held across its round trip (up to the shield's cap).</summary>
    async Task<JsonElement> PageInBurst(int tabRef, string op, object args, CancellationToken ct)
    {
        var res = await Browser.Page(tabRef, op, args, ct, BurstPageMs);
        Ui.ShieldHeartbeat();
        return res;
    }

    /// <summary>
    /// Right before real input into a tab: its window is in front, its page is shown and has the keyboard focus.
    /// Chromium drops real keys and clicks to a page it counts as hidden, and a browser window wholly covered by the
    /// user's pinned window is one (its occlusion tracking): such a page's window comes in front for the burst's
    /// moment, as for a real click (unpinned, the user's mouse held too). A page without the focus means the window
    /// brought up is not the tab's (a title shared with a window of the user's, P3.T10e) or the browser's own UI has
    /// it: then nothing is sent. An older extension does not say whether the page is shown: only the focus counts.
    /// </summary>
    async Task ShowPageForInput(TabInfo tab, int tabRef, nint window, CancellationToken ct)
    {
        bool raised = false, hidden = false, forced = false;
        for (int i = 0; ; i++)
        {
            var f = await PageInBurst(tabRef, "focused", new { }, ct);
            hidden = A.Str(f, "vis") == "hidden";
            if (!hidden && A.Bool(f, "has") && WindowService.Foreground() == window) return;
            if (hidden && !raised) { BeforeMouse(window); raised = true; }
            // Raised and still covered (the user's window, unpinned, went back above it): to the top of the ordinary
            // band through a topmost toggle, which Windows allows any process.
            else if (hidden && !forced && i >= 4 && CaptureService.Route(window, WindowService.Bounds(window)).Kind != CaptureRoute.Kind.Screen)
            {
                if (Pin(window)) Unpin(window);
                forced = true;
            }
            // In front and still "hidden": Chromium did not look again (it recomputes on its window's own moves and on
            // activation, not on z-order changes made from outside). A frame change, then a one-pixel move, makes it.
            else if (hidden && raised && i is 6 or 12) WindowService.Nudge(window, i == 6 ? 0 : 1);
            if (i >= 25) break;
            await Task.Delay(40, ct);
        }
        var cover = CaptureService.Route(window, WindowService.Bounds(window)).Cover;
        throw new UcaException(ErrorCodes.FocusLost, hidden
            ? $"the page of {tab.Ref} stays hidden{(cover != 0 && Windows.Describe(cover) is { } cw ? $" ({cw.Id} {cw.App} covers it)" : "")}, where the browser drops real input; nothing was sent"
            : $"the page of {tab.Ref} does not have the keyboard focus in the window in front (another window, or the browser's own UI, has it); nothing was sent",
            retryable: true);
    }

    /// <summary>
    /// type with "\n" into a page element (P3.T10c): the text goes in through the page as without it, each Enter as a
    /// real key in one keyboard burst behind the user's window (it stays on top), into the element focused again by
    /// its ref and checked right before the key (<see cref="GuardEnter"/>). Judged as typed: text with Enter in a
    /// messenger was confirmed as a send before this.
    /// </summary>
    async Task<string> TypeWithEnter(TabInfo tab, int id, string text, bool clear, Risk risk, string? approvedKind, ActionContext ctx, CancellationToken ct)
    {
        int tabRef = int.Parse(tab.Ref[1..]);
        var parts = text.Replace("\r", "").Split('\n');
        int pressed = 0, typed = 0;
        Task<JsonElement> Page(string op, object args) => PageInBurst(tabRef, op, args, ct);
        try
        {
            await InTabBurst(tab, async () =>
            {
                await Browser.TabCall(tabRef, "tabs.activate", TabOnly, 5000, ct);
                if (await BringBrowserWindow(tab) is not { } bw || WindowService.Foreground() != (nint)bw.Handle)
                    throw new UcaException(ErrorCodes.FocusLost, $"could not bring the {tab.Browser} window of {tab.Ref} to the front; nothing was typed", retryable: true);
                await ShowPageForInput(tab, tabRef, (nint)bw.Handle, ct);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length > 0 || i == 0 && clear)
                    {
                        await Page("act", new { id, action = "type", text = parts[i], clear = i == 0 && clear });
                        typed++;
                    }
                    if (i == parts.Length - 1) break;
                    await Page("act", new { id, action = "focus" });
                    GuardEnter(tab, (nint)bw.Handle, id, risk, approvedKind, ctx, await Page("focused", new { }));
                    Input.Keys(KeySyntax.Parse("Enter"));
                    pressed++;
                    await Task.Delay(60, ct); // the page handles it (a messenger sends and redraws its box) before the next part
                }
            }, ct);
        }
        catch (UcaException ex) when (pressed > 0 || typed > 0)
        {
            // An Enter may have sent a message already, and typed text sits in the field: a retry of the whole text would
            // send or type it twice. (Counts only: messages reach the journal, the text never does.)
            throw new UcaException(ex.Code, $"{ex.Message} (already done in {tab.Ref}.e{id}: {typed} of the text's {parts.Length} line(s) typed, " +
                $"{pressed} of its {parts.Length - 1} Enter(s) pressed; the last typed line may wait in the field without its Enter. Do not repeat those parts)") { Context = ex.Context };
        }
        return "dom+enter";
    }

    /// <summary>
    /// Right before each real Enter of a type (P3.T10c), approved or not: the tab's window is still in front, its page
    /// has the keyboard focus and that focus is the typed element. Else a dialog the last Enter opened, the browser's own
    /// UI (address field, a bubble) or another field would get the key. An Enter that submits a form is judged as a
    /// click on its default button; one not approved also as a key on the focused element (a frame of another origin asks).
    /// </summary>
    void GuardEnter(TabInfo tab, nint window, int id, Risk risk, string? approvedKind, ActionContext ctx, JsonElement focused)
    {
        if (WindowService.Foreground() != window || !A.Bool(focused, "has") || A.Int(focused, "id") != id)
            throw new UcaException(ErrorCodes.FocusLost,
                $"the keyboard focus is not on {tab.Ref}.e{id} (a dialog, the browser's own UI or another element has it); this Enter was not pressed", retryable: true);
        JudgeSubmit(ctx, A.Str(focused, "submit"), $"{tab.Ref}.e{id}", approvedKind);
        if (risk == Risk.R3) return; // the user approved this text with its Enter in this element
        var key = ctx with { Action = "key", Keys = "Enter", Text = null, Role = A.Str(focused, "role"), Name = A.Str(focused, "name"), TargetIsPassword = A.Bool(focused, "pwd") };
        var v = RiskClassifier.Classify(key);
        if (v.Risk == Risk.R3 && !AllowedByPolicy(key, v))
            throw new UcaException(ErrorCodes.FocusLost, $"Enter in {tab.Ref}.e{id}: {v.Reason}; it was not pressed. Type the text without \\n and press Enter with a key action on that element so the user can confirm");
    }

    /// <summary>
    /// An Enter into a form field submits the form through its default button: judged like a click on that button, so
    /// "500\n" in a transfer form is no way around the "Pay" button's check. Refused, not asked: the agent clicks the
    /// button itself, and that click is confirmed as usual. A button of the kind the user just approved (a send for a
    /// message with Enter) is covered by that approval: they are not asked twice.
    /// </summary>
    void JudgeSubmit(ActionContext ctx, string? submit, string where, string? approvedKind)
    {
        if (submit is null) return; // Enter submits nothing there (no form, a textarea), or an older extension
        var click = ctx with { Action = "click", Role = "button", Name = submit, Text = null, Keys = null, TargetIsPassword = false };
        var v = RiskClassifier.Classify(click);
        if (v.Risk == Risk.R3 && v.Kind != approvedKind && !AllowedByPolicy(click, v))
            throw new UcaException(ErrorCodes.FocusLost,
                $"Enter in {where} submits its form through the button \"{Format.Clip(submit, 40)}\" ({v.Reason}); nothing more was typed. " +
                "Type the text without \\n, then click that button so the user can confirm");
    }

    /// <summary>The page element that has the focus now, judged for a key press that was not approved for it.</summary>
    async Task GuardTabFocus(int tab, ActionContext ctx, string key, CancellationToken ct)
    {
        JsonElement f;
        try { f = await Browser.Page(tab, "focused", new { }, ct, BurstPageMs); }
        catch (UcaException) { return; } // older extension: cannot tell
        Ui.ShieldHeartbeat(); // inside the key burst: the user's input stays held across the round trip
        if (key.EndsWith("Enter", StringComparison.OrdinalIgnoreCase)) JudgeSubmit(ctx, A.Str(f, "submit"), $"t{tab}", null);
        var now = ctx with { Role = A.Str(f, "role"), Name = A.Str(f, "name"), Keys = key, TargetIsPassword = A.Bool(f, "pwd") };
        var v = RiskClassifier.Classify(now);
        if (v.Risk == Risk.R3 && !AllowedByPolicy(now, v))
            throw new UcaException(ErrorCodes.FocusLost,
                $"the focus in t{tab} moved to {now.Role} \"{Format.Clip(now.Name, 40)}\" ({v.Reason}); nothing more was sent. Target that element explicitly so the user can confirm");
    }

    /// <summary>
    /// Real input inside a tab as a burst; if the user is around, the tab they had selected in that browser window
    /// is re-selected afterwards (their window and cursor are restored by the burst itself).
    /// </summary>
    async Task InTabBurst(TabInfo tab, Func<Task> body, CancellationToken ct)
    {
        await ForegroundAsync(async () =>
        {
            var userTab = Browser.Tabs().FirstOrDefault(x => x.Active && x.WindowId == tab.WindowId && x.Browser == tab.Browser);
            // The user's own browser window, showing another tab: the burst would switch the tab they are looking at.
            if (userTab is not null && userTab.Ref != tab.Ref && BrowserWindow(userTab) is { } uw && (nint)uw.Handle == UserWindow())
                throw new UcaException(ErrorCodes.UserBusy,
                    $"{tab.Ref} is a background tab of the {tab.Browser} window the user has in front: real keys/mouse would switch their visible tab. " +
                    "Use DOM actions on it (click/type on its refs without method:\"input\", text without \\n: click the page's send button instead of Enter), or ask them", retryable: true);
            try { await body(); }
            finally
            {
                if (userTab is not null && userTab.Ref != tab.Ref)
                    try { await Browser.TabCall(int.Parse(userTab.Ref[1..]), "tabs.activate", TabOnly, 5000, ct); }
                    catch (UcaException) { }
            }
            return 0;
        }, ct, shieldMs: 4000, keyboard: true); // the user's window stays pinned on top; mouse steps unpin (BeforeMouse)
    }

    /// <summary>
    /// The tab an action without a target means: the active one in front, else the one this session last worked with,
    /// else the first active tab.
    /// </summary>
    Ref ActiveTabRef(Session s)
    {
        var tabs = Browser.Tabs();
        if (tabs.Count == 0) throw new UcaException(ErrorCodes.TargetNotFound, "no browser with the UCA extension is connected");
        var fg = Windows.Describe(WindowService.Foreground());
        var t = tabs.FirstOrDefault(x => x.Active && fg is not null && fg.App == x.Browser && fg.Title.StartsWith(x.Title, StringComparison.Ordinal))
                ?? tabs.FirstOrDefault(x => x.Ref == $"t{s.LastActTab}")
                ?? tabs.FirstOrDefault(x => x.Active)
                ?? tabs[0];
        return Ref.Parse(t.Ref);
    }

    /// <summary>
    /// The OS window showing a tab: same browser process name, title starts with the tab title. With several windows and
    /// no title match, none: real input must not go to a guessed window.
    /// </summary>
    WindowInfo? BrowserWindow(TabInfo tab)
    {
        // A browser window on another virtual desktop is never brought in front: that would switch the user's desktop.
        // When the tab's own window is there, none: the user's one window here is not a stand-in for it.
        var all = Windows.List().Where(w => w.App == tab.Browser).ToList();
        // UCA's own window (P3.T10e) is known by its handle: never taken for a user's window of the same title, nor
        // theirs for it. Unknown (UCA restarted since it was made): only a single minimized one of that title.
        // (Handles of every connection: two instances of one browser share its process name.)
        var agent = _agentWindows.Values.ToHashSet();
        bool Titled(WindowInfo w) => tab.Title.Length > 0 && w.Title.StartsWith(tab.Title, StringComparison.Ordinal);
        if (IsAgentTab(tab))
        {
            if (_agentWindows.TryGetValue((tab.Conn, tab.WindowId), out var mine))
                return all.FirstOrDefault(w => (nint)w.Handle == mine && !w.Has(WindowFlags.OtherDesktop));
            var guess = all.Where(w => Titled(w) && w.Has(WindowFlags.Minimized) && !agent.Contains((nint)w.Handle)).Take(2).ToList();
            return guess.Count == 1 && !guess[0].Has(WindowFlags.OtherDesktop) ? guess[0] : null;
        }
        all = all.Where(w => !agent.Contains((nint)w.Handle)).ToList();
        if (all.Any(w => w.Has(WindowFlags.OtherDesktop) && tab.Title.Length > 0 && w.Title.StartsWith(tab.Title, StringComparison.Ordinal)))
            return null;
        var wins = all.Where(w => !w.Has(WindowFlags.OtherDesktop)).ToList();
        return wins.FirstOrDefault(w => tab.Title.Length > 0 && w.Title.StartsWith(tab.Title, StringComparison.Ordinal))
               ?? (wins.Count == 1 ? wins[0] : null);
    }

    /// <summary>
    /// tabs.activate args: select the tab only. UCA brings its window up itself (<see cref="BringBrowserWindow"/>): the
    /// browser's own request, made while another app is in front, is refused by Windows and flashes its taskbar button.
    /// </summary>
    static readonly object TabOnly = new { focus = false };

    /// <summary>Brings the tab's OS window to the front; returns it, or null if it could not be identified.</summary>
    async Task<WindowInfo?> BringBrowserWindow(TabInfo tab)
    {
        await Task.Delay(80); // the selected tab's title reaches its window first: the window is found by it
        var fresh = Browser.Tab(int.Parse(tab.Ref[1..]));
        // The browser is an app this call works on (the screen probe and flash_ours), also when its window is not found.
        NotePids(Windows.List().Where(x => x.App == fresh.Browser).Select(x => x.Pid));
        if (BrowserWindow(fresh) is not { } w) return null;
        Windows.Activate((nint)w.Handle, Input);
        return w;
    }

    /// <summary>
    /// Screen pixel of a DOM element for real (trusted) input: the page's viewport is located through UI Automation
    /// (the browser's document element), so zoom, DPI and toolbars are accounted for without guessing.
    /// </summary>
    async Task<(int X, int Y, nint Hwnd)> TrustedPoint(int tabRef, TabInfo tab, int id, CancellationToken ct)
    {
        await Browser.TabCall(tabRef, "tabs.activate", TabOnly, 5000, ct);
        if (await BringBrowserWindow(tab) is null)
            throw new UcaException(ErrorCodes.FocusLost, $"could not bring the {tab.Browser} window of {tab.Ref} to the front; nothing was sent", retryable: true);
        var rect = await Browser.Page(tabRef, "act", new { id, action = "rect" }, ct);
        double x = Num(rect, "x"), y = Num(rect, "y"), w = Num(rect, "w"), h = Num(rect, "h"), vw = Num(rect, "vw"), vh = Num(rect, "vh");
        // Something else is on top of it right there: a real click would go to that instead (P3.T10c).
        if (A.Bool(rect, "covered"))
            throw new UcaException(ErrorCodes.NotInteractable,
                $"e{id} is covered at its centre by {Format.Fence(Format.Clip(A.Str(rect, "by") ?? "another element", 60))}: a real click would hit that; close or scroll it away first, or click without method:\"input\"", retryable: true);
        // The point must be on the page's viewport: anywhere else a real click hits whatever is there instead.
        double cx = x + w / 2, cy = y + h / 2;
        if (w <= 0 || h <= 0 || cx < 0 || cy < 0 || (vw > 0 && cx > vw) || (vh > 0 && cy > vh))
            throw new UcaException(ErrorCodes.NotInteractable, $"e{id} is not on the visible page ({cx:0},{cy:0} of {vw:0}x{vh:0}); scroll it into view, or click without method:\"input\"");
        var win = BrowserWindow(Browser.Tab(tabRef)) ?? throw new UcaException(ErrorCodes.TargetNotFound, "browser window not found");
        var docs = Uia.Find((nint)win.Handle, new Selector { Role = "doc" }, limit: 40);
        var doc = docs.FirstOrDefault(d => d.Value == tab.Url && !d.Has(ElementFlags.Offscreen))
                  ?? docs.Where(d => !d.Has(ElementFlags.Offscreen) && !d.Bounds.IsEmpty).MaxBy(d => d.Bounds.W * d.Bounds.H)
                  ?? throw new UcaException(ErrorCodes.NotInteractable, "page viewport not found via UI Automation; use method:\"auto\"");
        double scale = doc.Bounds.W / Math.Max(1, vw);
        return (doc.Bounds.X + (int)Math.Round((x + w / 2) * scale), doc.Bounds.Y + (int)Math.Round((y + h / 2) * scale), (nint)win.Handle);
    }

    static double Num(JsonElement e, string name) => A.Get(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : 0;
}
