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

    /// <summary>A browser's main window. Electron apps and PWAs share Chromium's class but are not listed processes.</summary>
    public static BrowserKind KindOf(WindowInfo w) =>
        w.ClassName == "Chrome_WidgetWin_1" && ChromiumApps.Contains(w.App) ? BrowserKind.Chromium
        : w.ClassName == "MozillaWindowClass" && FirefoxApps.Contains(w.App) ? BrowserKind.Firefox
        : BrowserKind.None;

    /// <summary>An extension tab shows this window: same browser, active, and the window title starts with its title.</summary>
    public static bool Covers(string tabBrowser, string tabTitle, bool tabActive, WindowInfo w) =>
        tabActive && tabBrowser == w.App && tabTitle.Length > 0 && w.Title.StartsWith(tabTitle, StringComparison.Ordinal);

    public static bool IsAddressBar(ElementNode n) =>
        n.Role == "edit" && (n.ClassName == ChromiumOmnibox || n.AutomationId == FirefoxUrlbar || AddressNames.Contains(n.Name));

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
    /// with spaces in its host part is search text, an about:/data: page has no host: both null.
    /// </summary>
    public static string? HostFromAddress(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        int end = v.IndexOfAny(['/', '?', '#'], v.IndexOf("://", StringComparison.Ordinal) is var s and >= 0 ? s + 3 : 0);
        if (v.AsSpan(0, end < 0 ? v.Length : end).ContainsAny(' ', '\t', ' ')) return null;
        if (!v.Contains("://"))
        {
            // "localhost:3000" and "example.com:8080/x" are a host and port; "about:blank" or "mailto:x" a scheme.
            int colon = v.IndexOf(':');
            if (colon >= 0 && (colon + 1 >= v.Length || !char.IsAsciiDigit(v[colon + 1]))) return null;
            v = "https://" + v;
        }
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host.ToLowerInvariant() : null;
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

    const int MaxTabs = 20;

    /// <summary>
    /// observe text of a browser window: a header (tabs with the selected one marked, the address field), then the
    /// shown page's subtree, or with <paramref name="bridgeTab"/> one line pointing to it. Null when the tree has no
    /// address field (popups, DevTools, app windows): the caller renders it like any other window.
    /// </summary>
    public static (string Text, int Emitted, int Total)? Render(ElementNode root, TreeOptions o, string? bridgeTab = null)
    {
        if (o.Full || AddressBar(root) is not { } bar) return null;
        var sb = new StringBuilder();
        int emitted = 0, total = 0;
        var tabs = Chrome(root).Where(n => n.Role == "tabitem").ToList();
        var selected = tabs.FirstOrDefault(t => t.Has(ElementFlags.Selected));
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
            }
            sb.Append('e').Append(bar.Id).Append(" url \"").Append(Format.Clip(bar.Value, 200)).Append('"');
            if (bar.Has(ElementFlags.Focused)) sb.Append(" focus");
            sb.Append('\n');
            emitted++;
        }
        total += Math.Min(tabs.Count, MaxTabs) + 1;
        if (bridgeTab is not null)
        {
            // Counted as shown: the page is not hidden, only read elsewhere (no covered-window handling for it).
            sb.Append("(page content: observe ").Append(bridgeTab).Append(")\n");
            return (sb.ToString(), emitted + 1, total + 1);
        }
        var doc = ActiveDocument(root, o.Viewport, bar.Value, selected?.Name);
        if (doc is null)
        {
            sb.Append("(no page in UI Automation yet: observe again, or capture with ocr)\n");
            return (sb.ToString(), emitted, total);
        }
        var body = Format.Tree(doc, o);
        if (o.Offset == 0)
        {
            sb.Append(Format.ElementLine(doc, o.Bounds)).Append('\n');
            emitted++;
        }
        foreach (var line in body.Text.AsSpan().EnumerateLines())
            if (!line.IsEmpty) sb.Append(' ').Append(line).Append('\n');
        return (sb.ToString(), emitted + body.Emitted, total + 1 + body.Total);
    }
}
