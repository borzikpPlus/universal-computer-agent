using System.Text;

namespace Uca.Core;

public enum BrowserKind { None, Chromium, Firefox }

/// <summary>
/// Browsers read through UI Automation alone, for windows no extension tab covers (other profiles, other browsers,
/// no extension installed): the browser chrome is folded into one header (tabs, address), then only the page that
/// is shown. With the extension covering the window, the page is read through its tN instead.
/// </summary>
public static class BrowserUia
{
    static readonly HashSet<string> ChromiumApps = new(StringComparer.OrdinalIgnoreCase) { "chrome", "msedge", "brave", "vivaldi", "opera" };
    static readonly HashSet<string> FirefoxApps = new(StringComparer.OrdinalIgnoreCase) { "firefox" };

    /// <summary>
    /// Accessible names of the address field. Chromium's view class and Firefox's id do not depend on the UI language;
    /// the names are for builds that expose neither.
    /// </summary>
    static readonly HashSet<string> AddressNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Address and search bar", "Адресная строка и строка поиска", "Address field", "Адресное поле",
        "Search or enter address", "Введите поисковый запрос или адрес", "Search with Google or enter address",
    };

    const string ChromiumOmnibox = "OmniboxViewViews";
    const string FirefoxUrlbar = "urlbar-input";

    /// <summary>
    /// A browser window. Electron apps share Chromium's class but are not listed processes. PWA/app windows and popups
    /// are chrome.exe windows of this class too: they count as Chromium, and having no address field in the browser
    /// chrome, render like any other window.
    /// </summary>
    public static BrowserKind KindOf(WindowInfo w) =>
        w.ClassName == "Chrome_WidgetWin_1" && ChromiumApps.Contains(w.App) ? BrowserKind.Chromium
        : w.ClassName == "MozillaWindowClass" && FirefoxApps.Contains(w.App) ? BrowserKind.Firefox
        : BrowserKind.None;

    /// <summary>
    /// An extension tab may show this window: same browser, active, and the window title is its title followed by the
    /// browser's suffix (" - Google Chrome", Edge's " and 2 more pages - ..."), not by more words of a longer title.
    /// </summary>
    public static bool Covers(string tabBrowser, string tabTitle, bool tabActive, WindowInfo w)
    {
        if (!tabActive || tabBrowser != w.App || tabTitle.Length == 0 || !w.Title.StartsWith(tabTitle, StringComparison.Ordinal)) return false;
        var rest = w.Title.AsSpan(tabTitle.Length);
        return rest.IsEmpty || rest.StartsWith(" - ") || rest.StartsWith(" — ") || rest.StartsWith(" – ")
               || rest.StartsWith(" and ") || rest.StartsWith(" и ");
    }

    /// <summary>
    /// Index of the one extension tab that shows this window, else -1. The longest matching title wins ("A - B" over
    /// "A"); two windows on equal titles (two "New Tab"s) are ambiguous: then the window is read through UI Automation,
    /// never through a tab that may be the user's other window.
    /// </summary>
    public static int CoveringTab(IReadOnlyList<(string Browser, string Title, bool Active)> tabs, WindowInfo w)
    {
        int best = -1, bestLen = 0;
        bool tie = false;
        for (int i = 0; i < tabs.Count; i++)
        {
            var (b, t, a) = tabs[i];
            if (!Covers(b, t, a, w)) continue;
            if (t.Length > bestLen) (best, bestLen, tie) = (i, t.Length, false);
            else if (t.Length == bestLen) tie = true;
        }
        return tie ? -1 : best;
    }

    public static bool IsAddressBar(ElementNode n) =>
        n.Role == "edit" && (n.ClassName == ChromiumOmnibox || n.AutomationId == FirefoxUrlbar || AddressNames.Contains(n.Name));

    /// <summary>
    /// P3.T7: where a read of the browser's own UI stops, for a window whose page the extension reads. Page documents
    /// are kept as leaves: <see cref="Render"/> and <see cref="PageHost"/> still find them. Their content, most of a
    /// browser's UI Automation cost, is never walked. Nor are the insides of fields, buttons and tabs, which the header
    /// does not show.
    /// </summary>
    public static bool ChromeLeaf(ElementNode n) => n.Role is "doc" or "edit" or "button" or "tabitem";

    /// <summary>The address field of a browser tree: in the browser chrome, never a field of the page.</summary>
    public static ElementNode? AddressBar(ElementNode root) => Chrome(root).FirstOrDefault(IsAddressBar);

    /// <summary>Nodes outside every page document (tab strip, toolbars, bars): the browser's own UI.</summary>
    static IEnumerable<ElementNode> Chrome(ElementNode root)
    {
        foreach (var c in root.Children)
        {
            if (c.Role == "doc") continue;
            yield return c;
            foreach (var d in Chrome(c)) yield return d;
        }
    }

    /// <summary>Page documents not nested in another document (frames are part of their page).</summary>
    static IEnumerable<ElementNode> TopDocs(ElementNode root)
    {
        foreach (var c in root.Children)
        {
            if (c.Role == "doc") yield return c;
            else foreach (var d in TopDocs(c)) yield return d;
        }
    }

    /// <summary>
    /// Host shown in the address field. Chromium hides the scheme ("example.com/path"); Firefox shows it. A value
    /// with spaces in its host part is search text, an about:/data: page has no host: both null. Without a scheme,
    /// only a host with a dot, localhost or an IP address counts: a single word ("whatsapp") is text being typed.
    /// </summary>
    public static string? HostFromAddress(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        int end = v.IndexOfAny(['/', '?', '#'], v.IndexOf("://", StringComparison.Ordinal) is var s and >= 0 ? s + 3 : 0);
        if (v.AsSpan(0, end < 0 ? v.Length : end).ContainsAny(' ', '\t', ' ')) return null;
        bool bare = !v.Contains("://");
        if (bare)
        {
            // "localhost:3000" and "example.com:8080/x" are a host and port; "about:blank" or "mailto:x" a scheme.
            int colon = v.IndexOf(':');
            if (colon >= 0 && (colon + 1 >= v.Length || !char.IsAsciiDigit(v[colon + 1]))) return null;
            v = "https://" + v;
        }
        if (!Uri.TryCreate(v, UriKind.Absolute, out var u) || u.Host.Length == 0) return null;
        var host = u.Host.ToLowerInvariant();
        bool hostLike = host.Contains('.') || host == "localhost" || u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        return !bare || hostLike ? host : null;
    }

    /// <summary>
    /// URL for navigate through the address field: a bare host gets https://. Only web, file and about pages: a
    /// javascript: or data: address entered there runs script in the page (that is eval, which needs the user's OK),
    /// and a control character would be typed as a key (Tab, Enter).
    /// </summary>
    public static string? NavigableUrl(string? url)
    {
        var u = url?.Trim();
        if (string.IsNullOrEmpty(u) || u.Any(char.IsControl)) return null;
        if (!u.Contains("://") && !u.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) u = "https://" + u;
        return Uri.TryCreate(u, UriKind.Absolute, out var x) && x.Scheme is "http" or "https" or "file" or "about" ? u : null;
    }

    /// <summary>
    /// Host of the page in front, from the address field. Null while the field has the focus: its text may then be
    /// what someone is typing, not the page that is shown.
    /// </summary>
    public static string? HostOf(ElementNode? addressBar) =>
        addressBar is null || addressBar.Has(ElementFlags.Focused) ? null : HostFromAddress(addressBar.Value);

    /// <summary>
    /// Host of the page shown, for the risk gate: the address field's host, confirmed by a page document of that host
    /// (the document's own URL, which the page cannot set) titled like the window. Unfinished text left in the field
    /// after the focus moved back to the page confirms nothing: null, and the gate falls back to the window title.
    /// </summary>
    public static string? PageHost(ElementNode? addressBar, IEnumerable<ElementNode> topDocs, string windowTitle) =>
        HostOf(addressBar) is { } host && topDocs.Any(d => d.Role == "doc" && HostFromUrl(d.Value) == host
            && (d.Name.Length == 0 || windowTitle.StartsWith(d.Name, StringComparison.Ordinal)))
            ? host : null;

    /// <summary>
    /// P3.T7: the extension tab matched to a window by its title is really the page this window shows: the window's own
    /// address field (not being typed in) names the tab's host. A title alone can be another window's, of a profile the
    /// extension does not see; then, or when either side names no host (new tab, about:blank), the window is read
    /// whole through UI Automation and nothing of that tab is shown as its page.
    /// </summary>
    public static bool ShowsTab(ElementNode root, string tabUrl) => HostOf(AddressBar(root)) is { } host && host == HostFromUrl(tabUrl);

    static string? HostFromUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host.ToLowerInvariant() : null;

    /// <summary>
    /// The document of the tab that is shown: the one whose value is the address (Chromium omits the scheme), else the
    /// visible one covering most of the viewport, else the one titled like the selected tab (Firefox stacks every
    /// tab's document in one cell and flags them all offscreen while covered).
    /// </summary>
    public static ElementNode? ActiveDocument(ElementNode root, Rect? viewport, string? address, string? selectedTab)
    {
        var docs = TopDocs(root).ToList();
        if (docs.Count == 0) return null;
        if (NormalUrl(address) is { Length: > 0 } want && docs.FirstOrDefault(d => NormalUrl(d.Value) == want) is { } byUrl)
            return byUrl;
        var visible = docs.Where(d => !d.Has(ElementFlags.Offscreen) && !d.Bounds.IsEmpty)
            .Select(d => (Doc: d, Area: viewport is { } v ? Area(d.Bounds.Intersect(v)) : Area(d.Bounds)))
            .Where(x => x.Area > 0).ToList();
        if (visible.Count > 0) return visible.MaxBy(x => x.Area).Doc;
        return docs.FirstOrDefault(d => selectedTab is { Length: > 0 } && d.Name == selectedTab) ?? docs[0];
    }

    static long Area(Rect r) => r.IsEmpty ? 0 : (long)r.W * r.H;

    static string? NormalUrl(string? url)
    {
        var u = url?.Trim();
        if (string.IsNullOrEmpty(u)) return null;
        int s = u.IndexOf("://", StringComparison.Ordinal);
        if (s >= 0) u = u[(s + 3)..];
        if (u.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) u = u[4..];
        return u.TrimEnd('/').ToLowerInvariant();
    }

    const int MaxTabs = 20, MaxDialogs = 5;

    /// <summary>
    /// Default observe text of any window, as Agent.Observe renders it: a browser through <see cref="Render"/>, every
    /// other window exactly as Format.Tree. PageHidden: the content is hidden from UI Automation (a covered Firefox
    /// flags it all offscreen), so the caller's covered-window handling applies; judged on the page, not the header.
    /// </summary>
    public static (string Text, int Emitted, int Total, bool PageHidden) View(ElementNode root, WindowInfo w, TreeOptions o, string? bridgeTab = null)
    {
        if (KindOf(w) != BrowserKind.None && Render(root, o, bridgeTab) is { } view) return view;
        var (text, emitted, total) = Format.Tree(root, o);
        return (text, emitted, total, total < 3); // the view before any skeleton fold: a folded list is not hidden content
    }

    /// <summary>
    /// observe text of a browser window: a header (tabs with the selected one marked, the address field, dialogs and
    /// bubbles of the browser's own UI that may block the page), then the shown page's subtree. With
    /// <paramref name="bridgeTab"/>, the header only: the caller appends that tab's page as read by the extension
    /// (P3.T7). Header lines count toward MaxItems. Null when the tree has no address field (popups, DevTools, app
    /// windows): the caller renders it like any other window.
    /// </summary>
    public static (string Text, int Emitted, int Total, bool PageHidden)? Render(ElementNode root, TreeOptions o, string? bridgeTab = null)
    {
        if (o.Full || AddressBar(root) is not { } bar) return null;
        var sb = new StringBuilder();
        int emitted = 0, total = 0, headerLines = 0;
        var tabs = Chrome(root).Where(n => n.Role == "tabitem").ToList();
        var selected = tabs.FirstOrDefault(t => t.Has(ElementFlags.Selected));
        // A window holding a page is the browser's own frame, not a dialog over it.
        var dialogs = Chrome(root).Where(n => n.Role == "window" && !n.Descendants().Any(d => d.Role == "doc")).Take(MaxDialogs).ToList();
        if (o.Offset == 0)
        {
            if (tabs.Count > 0)
            {
                // The selected tab is always listed: it names the page below.
                var shown = tabs.Take(MaxTabs).ToList();
                if (selected is not null && !shown.Contains(selected)) shown[^1] = selected;
                sb.Append("tabs:");
                foreach (var t in shown)
                {
                    sb.Append(" e").Append(t.Id).Append(" \"").Append(Format.Clip(t.Name, 40)).Append('"');
                    if (t == selected) sb.Append('*');
                }
                if (tabs.Count > shown.Count) sb.Append(" +").Append(tabs.Count - shown.Count).Append(" more");
                sb.Append('\n');
                emitted += shown.Count;
                headerLines++;
            }
            sb.Append('e').Append(bar.Id).Append(" url \"").Append(Format.Clip(bar.Value, 200)).Append('"');
            if (bar.Has(ElementFlags.Focused)) sb.Append(" focus");
            sb.Append('\n');
            emitted++;
            headerLines++;
            // A permission bubble or tab-modal dialog in the browser's UI: one line each, so a blocked page is explained.
            foreach (var d in dialogs)
            {
                sb.Append(Format.ElementLine(d, o.Bounds)).Append('\n');
                emitted++;
                headerLines++;
            }
        }
        total += Math.Min(tabs.Count, MaxTabs) + 1 + dialogs.Count;
        // Not hidden, only read elsewhere: no covered-window handling for it.
        if (bridgeTab is not null) return (sb.ToString(), emitted, total, false);
        var doc = ActiveDocument(root, o.Viewport, bar.Value, selected?.Name);
        if (doc is null)
        {
            sb.Append("(no page in UI Automation yet: observe again, or capture with ocr)\n");
            return (sb.ToString(), emitted, total, false);
        }
        if (o.Offset == 0) headerLines++; // the document's own line
        var body = Format.Tree(doc, o with { MaxItems = Math.Max(1, o.MaxItems - headerLines) });
        if (o.Offset == 0)
        {
            sb.Append(Format.ElementLine(doc, o.Bounds)).Append('\n');
            emitted++;
        }
        foreach (var line in body.Text.AsSpan().EnumerateLines())
            if (!line.IsEmpty) sb.Append(' ').Append(line).Append('\n');
        // The page shows almost nothing and its document is flagged offscreen (Firefox while covered): the header lines
        // must not keep the caller from reading the window in front or saying why it is empty.
        bool hidden = doc.Has(ElementFlags.Offscreen) && body.Total < 3;
        return (sb.ToString(), emitted + body.Emitted, total + 1 + body.Total, hidden);
    }
}
