using System.Text;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// Every action reports its own effect: windows/dialogs it opened (with their elements) and what changed in the
/// window or page it touched, as a diff against what this session last saw. The model's think time between calls
/// dominates end-to-end speed, so saving the follow-up observe call matters far more than any millisecond here.
/// </summary>
public sealed partial class Agent
{
    const int EffectLines = 30, NewWindowLines = 40, NewMenuLines = 20;

    static TreeOptions CacheOptions(WindowInfo w) => new(MaxItems: 2000, Viewport: w.Bounds, Collapse: false);

    void RememberWindow(Session s, nint hwnd, ElementNode root, WindowInfo info)
    {
        s.WinLines[hwnd] = Format.LinesById(Format.Tree(root, CacheOptions(info)).Text);
        s.RefWindows.TryAdd(hwnd, 0);
    }

    /// <summary>
    /// Lets the UI react to the action before its effects are read (P1.T7): a Chromium/Firefox window whose element
    /// events are on settles on them (first signal, then 100 ms of quiet, at most 600 ms; nothing within 150 ms means
    /// nothing is coming); any other the fixed 150 ms.
    /// </summary>
    void Settle(Session s, nint hwnd)
    {
        var info = hwnd == 0 ? null : Windows.Describe(hwnd);
        // Its own window's events, its process hooked, and of a class that raises them (a reused pid is not).
        bool signals = info is not null && !s.SettlePlain && Ui.Elements.Hooked(info.Pid)
                       && AppClasses.HasElementSignals(AppClasses.Classify(info.App, info.ClassName));
        long acted = s.ActedAt != 0 && Environment.TickCount64 - s.ActedAt < SettleClock.CapMs ? s.ActedAt : Environment.TickCount64;
        int wait;
        while ((wait = SettleClock.Remaining(signals, acted, Environment.TickCount64, signals ? Ui.Elements.LastSignalIn(hwnd) : 0)) > 0)
            Thread.Sleep(Math.Min(wait, 25));
    }

    /// <summary>Best effort: the action itself already succeeded, so a failure here reads "effects unavailable".</summary>
    Task<string> Effects(Session s, CancellationToken ct) => Evidence.Safe(async () =>
        s.LastActTab != 0 ? await TabEffects(s, s.LastActTab, ct) : await Task.Run(() => WindowEffects(s, s.LastActWindow), ct),
        ex => Host.Log.Error(ex, "effects"));

    /// <summary>Delta after an action: evidence too, never an error for a done action.</summary>
    string SafeDelta(Session s) => Evidence.Safe(() => Delta(s), ex => Host.Log.Error(ex, "delta"));

    string WindowEffects(Session s, nint hwnd)
    {
        Settle(s, hwnd);
        var sb = new StringBuilder();
        if (s.Seen is { } seen)
        {
            // New to this session, or shown from the tray (w5 hidden -> shown): its elements are the evidence either way.
            // A menu or popup the action opened (a dropdown, a context menu) too: its items are what the agent picks next.
            foreach (var w in Windows.List().Where(w => !(seen.TryGetValue(w.Handle, out var p) && !p.Has(WindowFlags.Hidden)) && w.Kind is "dialog" or "app" or "menu" or "popup" && !w.Has(WindowFlags.Elevated)).Take(2))
            {
                var root = Uia.SnapshotSettled((nint)w.Handle, w.ClassName, w.Bounds);
                RememberWindow(s, (nint)w.Handle, root, w);
                sb.Append(Format.Window(w)).Append(" (new)\n");
                int lines = w.Kind is "menu" or "popup" ? NewMenuLines : NewWindowLines;
                if (Format.Tree(root, new TreeOptions(MaxItems: lines, Viewport: w.Bounds)).Text is { Length: > 0 } tree)
                    sb.Append(Format.Untrusted("ui", tree));
                // A popup host with nothing of its own (WinUI/XAML flyouts: Notepad's menus): the items live in its
                // owner's tree, at the popup's place. Shown as the owner's refs.
                else if (w.Kind is "menu" or "popup" && OwnerItems(s, w) is { Length: > 0 } items)
                    sb.Append(items);
                if ((nint)w.Handle == hwnd) hwnd = 0;
            }
        }
        if (hwnd != 0 && Windows.Describe(hwnd) is { } info && !info.Has(WindowFlags.Minimized))
        {
            if (s.WinLines.TryGetValue(hwnd, out var before))
            {
                var root = Uia.SnapshotAuto(hwnd, info.Bounds);
                var after = Format.LinesById(Format.Tree(root, CacheOptions(info)).Text);
                s.WinLines[hwnd] = after;
                var d = Format.Diff(before, after, EffectLines);
                if (d.Length > 0) sb.Append(info.Id).Append(" changed:\n").Append(Format.Untrusted("ui", d));
            }
            else if (Neighbourhood(s, hwnd, info) is { Length: > 0 } around)
                sb.Append(info.Id).Append(" now:\n").Append(Format.Untrusted("ui", around));
        }
        return sb.ToString();
    }

    const int NeighbourLines = 20;

    /// <summary>
    /// An action on a window this session never read (a plan or workflow acting by selector): no baseline, so no
    /// "changed". Its surroundings instead (P1.T7): the acted element's container, up to the first ancestor with a few
    /// controls, at most 20 lines, as refs the agent can act on next. The snapshot becomes the window's baseline.
    /// </summary>
    string Neighbourhood(Session s, nint hwnd, WindowInfo info)
    {
        // Settled: a Chromium/Electron window touched for the first time answers with a near-empty tree at first, which
        // as the baseline would make the next action's diff list the whole page as its effect.
        var root = Uia.SnapshotSettled(hwnd, info.ClassName, info.Bounds);
        RememberWindow(s, hwnd, root, info);
        return Format.Tree(Format.Around(root, s.LastActElement), new TreeOptions(MaxItems: NeighbourLines, Viewport: info.Bounds)).Text;
    }

    /// <summary>The owner's interactive elements inside a popup's bounds, labelled with the owner's id; "" without.</summary>
    string OwnerItems(Session s, WindowInfo popup)
    {
        if (popup.OwnerId is not { } oid) return "";
        nint owner;
        try { owner = Windows.HandleOf(oid); }
        catch (UcaException) { return ""; }
        if (Windows.Describe(owner) is not { } info || info.Has(WindowFlags.Minimized)) return "";
        // The popup may stick out of its owner: read over both, or its edge items are cut off.
        var b = info.Bounds;
        int x0 = Math.Min(b.X, popup.Bounds.X), y0 = Math.Min(b.Y, popup.Bounds.Y);
        var view = new Rect(x0, y0, Math.Max(b.Right, popup.Bounds.Right) - x0, Math.Max(b.Bottom, popup.Bounds.Bottom) - y0);
        var root = Uia.SnapshotAuto(owner, view);
        // The owner's baseline is the acted window's diff to come (and any window's later one): never overwritten
        // here; only a window without one gets it. With one, only what it did not hold is an item of the popup (the
        // owner's own controls under the popup's rect are not).
        s.WinLines.TryGetValue(owner, out var known);
        if (known is null) RememberWindow(s, owner, root, info);
        var lines = new StringBuilder();
        int n = 0;
        foreach (var e in root.Descendants())
        {
            if (n >= NewMenuLines) break;
            if (e.Bounds.IsEmpty || !popup.Bounds.Contains(e.Bounds) || e.Name.Length == 0 || !Format.IsInteractive(e)) continue;
            if (known is not null && known.ContainsKey(e.Id)) continue;
            lines.Append(Format.ElementLine(e)).Append('\n');
            n++;
        }
        return n == 0 ? "" : $" items (refs of {info.Id}):\n" + Format.Untrusted("ui", lines.ToString());
    }

    /// <summary>
    /// Lets a page react to the action before its effects are read, like a window on its element events (P1.T7): its
    /// DOM watch (P3.T10b) reports each change, so the read waits <see cref="SettleClock.PlainMs"/>, then for as long
    /// as the page keeps changing (an SPA rendering what it fetched) until it is quiet, at most 600 ms
    /// (<see cref="SettleClock.PageRemaining"/>). A page that does not answer the watch: the fixed 250 ms it always had.
    /// </summary>
    async Task SettleTab(int tab, CancellationToken ct)
    {
        var doc = await PageWatch(tab, on: true, frames: false);
        if (doc is null) { await Task.Delay(250, ct); return; }
        long acted = Environment.TickCount64;
        try
        {
            int wait;
            while ((wait = SettleClock.PageRemaining(acted, Environment.TickCount64, Browser.LastDomIn(tab))) > 0)
                await Task.Delay(Math.Min(wait, 25), ct);
        }
        finally { _ = PageWatch(tab, on: false, doc, frames: false); }
    }

    async Task<string> TabEffects(Session s, int tab, CancellationToken ct)
    {
        if (!s.ExpectNav) await SettleTab(tab, ct);
        TabInfo info;
        try { info = Browser.Tab(tab); }
        catch (UcaException) { return ""; } // tab closed by the action
        if (s.ExpectNav)
        {
            // A clicked link usually navigates a moment later: wait for the new URL, then for the page to load.
            s.ExpectNav = false;
            var from = s.TabLines.TryGetValue(tab, out var seen) ? seen.Url : info.Url;
            var until = Environment.TickCount64 + 3000;
            while (info.Url == from && Environment.TickCount64 < until) { await Task.Delay(100, ct); info = Browser.Tab(tab); }
            until = Environment.TickCount64 + 8000;
            while (info.Url != from && info.Status != "complete" && Environment.TickCount64 < until) { await Task.Delay(100, ct); info = Browser.Tab(tab); }
        }
        var res = await Browser.Page(tab, "snapshot", new { max = 400, offset = 0, full = false }, ct);
        RememberDoc(s, tab, res); // the refs reported below belong to this page
        var after = Format.LinesById(Format.Fence(A.Str(res, "text")));
        var url = A.Str(res, "url") ?? info.Url;
        bool had = s.TabLines.TryGetValue(tab, out var prev);
        s.TabLines[tab] = (url, after);
        if (had && prev.Url == url)
        {
            var d = Format.Diff(prev.Lines, after, EffectLines);
            return d.Length == 0 ? "" : $"t{tab} changed:\n⟦untrusted:web⟧\n{d}⟦/untrusted⟧\n";
        }
        // New page (navigation, fresh tab): its first elements instead of a meaningless diff.
        var head = string.Join('\n', after.Values.Take(NewWindowLines));
        return $"t{tab} now: \"{Format.Clip(A.Str(res, "title"), 70)}\" {Format.Clip(url, 90)}\n⟦untrusted:web⟧\n{head}\n" +
               (after.Count > NewWindowLines ? $"… +{after.Count - NewWindowLines} more (observe t{tab})\n" : "") + "⟦/untrusted⟧\n";
    }
}
