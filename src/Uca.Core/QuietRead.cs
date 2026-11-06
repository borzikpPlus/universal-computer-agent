using System.Text;

namespace Uca.Core;

/// <summary>
/// What observe may ask the platform about a window it reads where it is. Every member only reads: observe never
/// activates, restores or raises a window (the user may be working in front of it), so a covered or minimized window
/// is answered with what it exposes as it is, labelled honestly.
/// </summary>
public interface IQuietReader
{
    /// <summary>UWP frame: its CoreWindow child is still attached (false: Windows suspended the app while minimized).</summary>
    bool HostsCoreWindow();

    /// <summary>Restored rect of a minimized window (GetWindowPlacement), in screen coordinates; null when unknown.</summary>
    Rect? RestoredBounds();

    /// <summary>Rects the content root and its children report, in one cheap round trip.</summary>
    IReadOnlyList<Rect> RootRects();

    /// <summary>The element tree; a null viewport reads it whole.</summary>
    ElementNode Snapshot(Rect? viewport);
}

/// <param name="Root">Null when nothing was read (suspended UWP app).</param>
/// <param name="Viewport">Where the content lies: elements entirely outside it are hidden; null shows all.</param>
/// <param name="Note">UCA's own label for the read, shown before the tree (outside the untrusted block).</param>
public sealed record QuietReadResult(ElementNode? Root, Rect? Viewport, string? Note);

/// <summary>The tree part of a whole-window observe.</summary>
/// <param name="Tree">Fresh element lines worth keeping as "last seen" (empty when the content was hidden).</param>
public sealed record ObserveBody(string Text, string Tree, bool Hidden);

public static class QuietRead
{
    public const string SuspendedNote = "(suspended by Windows while minimized)\n";
    public const string ApproxNote = "(minimized: positions approximate)\n";
    public const string StaleNote = "(minimized: may be stale or incomplete)\n";
    public const string NoElementsNote = "(no accessible elements: try capture with ocr)\n";
    public const string NoElementsHiddenNote = "(no accessible elements)\n";

    /// <summary>Capture refuses windows hidden to the tray: no OCR hint for them.</summary>
    public static string NoElements(WindowInfo w) => w.Has(WindowFlags.Hidden) ? NoElementsHiddenNote : NoElementsNote;

    /// <summary>GetWindowRect's corner of an iconic window.</summary>
    public const int IconicOrigin = -32000;

    static bool IsChromium(string cls) => cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal);

    /// <summary>
    /// Reads a window without touching it. A minimized window's elements keep coordinates that depend on the provider
    /// (C2): Qt reports the restored position, Win32 lays the restored size out around -32000, Chromium collapses
    /// to the screen origin, and a suspended UWP app exposes nothing (no UIA call is made into it at all).
    /// </summary>
    public static QuietReadResult Read(WindowInfo w, IQuietReader r)
    {
        if (!w.Has(WindowFlags.Minimized)) return new(r.Snapshot(w.Bounds), w.Bounds, null);
        if (w.ClassName == "ApplicationFrameWindow" && !r.HostsCoreWindow()) return new(null, null, SuspendedNote);
        // The iconic stub rect itself says nothing about where the content is.
        var seen = r.RootRects().Where(x => !x.IsEmpty && x != w.Bounds).ToList();
        // Positions at the origin are meaningless, so no geometric filter: everything the tree still holds is shown.
        if (IsChromium(w.ClassName) && (seen.Count == 0 || seen.Any(x => x.X == 0 && x.Y == 0)))
            return new(r.Snapshot(null), null, StaleNote);
        var vp = MinimizedViewport(seen, r.RestoredBounds());
        return new(r.Snapshot(vp), vp, ApproxNote);
    }

    /// <summary>
    /// Which of the two places a minimized provider may report its content at matches what its root actually
    /// reports: the restored rect, or the restored size laid out at -32000. Without a match, the rects' own extent.
    /// </summary>
    public static Rect? MinimizedViewport(IReadOnlyList<Rect> seen, Rect? restored)
    {
        if (restored is { IsEmpty: false } rest)
        {
            var offset = new Rect(IconicOrigin, IconicOrigin, rest.W, rest.H);
            int atRestored = seen.Count(x => !x.Intersect(rest).IsEmpty), atOffset = seen.Count(x => !x.Intersect(offset).IsEmpty);
            if (atOffset > atRestored) return offset;
            if (atRestored > 0) return rest;
        }
        if (seen.Count == 0) return restored is { IsEmpty: false } ? restored : null;
        int x0 = seen.Min(x => x.X), y0 = seen.Min(x => x.Y);
        return new Rect(x0, y0, seen.Max(x => x.Right) - x0, seen.Max(x => x.Bottom) - y0);
    }

    /// <summary>
    /// Where a minimized window restores to, in screen coordinates. One minimized from maximized
    /// (WPF_RESTORETOMAXIMIZED) restores, and keeps its content laid out, at its monitor's work area: its normal rect
    /// is the smaller pre-maximize one, and a viewport that small would cut the content off.
    /// </summary>
    public static Rect Restored(Rect normal, bool toMaximized, IReadOnlyList<MonitorInfo> monitors)
    {
        var screen = FromWorkspace(normal, monitors);
        return toMaximized && Displays.MonitorOf(monitors, screen) is { } m ? m.WorkArea : screen;
    }

    /// <summary>
    /// GetWindowPlacement's restored rect is in workspace coordinates: relative to the work area of its monitor, so a
    /// taskbar on the left or at the top shifts it. Screen coordinates add that offset back.
    /// </summary>
    public static Rect FromWorkspace(Rect normal, IReadOnlyList<MonitorInfo> monitors) =>
        Displays.MonitorOf(monitors, normal) is { } m
            ? normal with { X = normal.X + m.WorkArea.X - m.Bounds.X, Y = normal.Y + m.WorkArea.Y - m.Bounds.Y }
            : normal;

    /// <summary>
    /// Firefox flags every element offscreen while its window is covered or minimized (C1). Geometry cannot recover
    /// the page: a background tab's document sits in the same cell as the active one and closed popups stay in the
    /// tree, so rendering the offscreen nodes would show the model pages the user does not have open.
    /// </summary>
    public static bool HidesWhileCovered(WindowInfo w, ElementNode root, int emitted)
    {
        if (emitted >= 3 || w.Has(WindowFlags.Foreground)) return false;
        int total = 0, off = 0;
        foreach (var n in root.Descendants())
        {
            total++;
            if (n.Has(ElementFlags.Offscreen)) off++;
        }
        return total >= 100 && off * 10 >= total * 9;
    }

    public static string CoveredNote(WindowInfo w, long? lastSeenMsAgo) =>
        Hides(w, lastSeenMsAgo is long ms ? $"last seen {Age(ms)} ago, refs may be stale" : "not seen uncovered in this session");

    /// <summary>The browser's extension is connected: its pages are read through tab refs, in the background.</summary>
    public static string BridgeNote(WindowInfo w) => Hides(w, "pages via tab refs: observe {tabs:true}");

    static string Hides(WindowInfo w, string then) =>
        $"({(w.ClassName == "MozillaWindowClass" ? "Firefox" : w.App)} hides content while {(w.Has(WindowFlags.Minimized) ? "minimized" : "covered")}; {then})\n";

    static string Age(long ms)
    {
        long s = Math.Max(0, ms) / 1000;
        return s < 120 ? $"{s}s" : s < 7200 ? $"{s / 60}m" : $"{s / 3600}h";
    }

    /// <summary>
    /// The tree part of a whole-window observe: the read's label, then the elements in one untrusted block. Content
    /// hidden while covered is never rendered from the offscreen nodes: the extension's tabs (when connected), else
    /// an honest note plus the lines this session last saw.
    /// </summary>
    /// <param name="bridgeTab">A browser window's extension tab: its page is not read here, the caller appends it (<see cref="BrowserUia.View"/>).</param>
    public static ObserveBody Render(WindowInfo w, QuietReadResult read, TreeOptions opts, bool bridge, (long AgoMs, string Lines)? lastSeen,
        string? bridgeTab = null)
    {
        var sb = new StringBuilder(read.Note);
        if (read.Root is null) return new(sb.ToString(), "", true);
        // A browser's chrome is folded into a header and judged apart from its page; every other window as Format.Tree.
        var (tree, _, _, pageHidden) = BrowserUia.View(read.Root, w, opts with { Viewport = read.Viewport }, bridgeTab);
        if (pageHidden && HidesWhileCovered(w, read.Root, emitted: 0))
        {
            sb.Clear(); // the hides note says it all: no "positions approximate" before it
            if (bridge) sb.Append(BridgeNote(w));
            else
            {
                sb.Append(CoveredNote(w, lastSeen?.AgoMs));
                if (lastSeen is { Lines.Length: > 0 } ls) sb.Append(Format.Untrusted("ui", ls.Lines));
            }
            return new(sb.ToString(), "", true);
        }
        // A later page of a window whose page the extension reads has no header lines left: not "no elements".
        sb.Append(tree.Length > 0 ? Format.Untrusted("ui", tree) : bridgeTab is not null && opts.Offset > 0 ? "" : NoElements(w));
        return new(sb.ToString(), tree, false);
    }
}
