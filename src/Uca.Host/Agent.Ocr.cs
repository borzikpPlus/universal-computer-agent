using System.Collections.Concurrent;
using System.Diagnostics;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// OCR inside observe for what UI Automation cannot see (canvas, RDP/VM surface, game, owner-drawn panel). Only the
/// window's own pixels (the honest capture route: a screen grab only where it is verifiably on top, else its own
/// surface; never a peek in front), password fields and capture-blocked areas blanked before the recognizer sees
/// them. Lines become eN refs marked "ocr"; acting on one re-reads its spot first. OCR text is never journaled.
/// </summary>
public sealed partial class Agent
{
    /// <summary>Per window, with its owner: a handle value reused by another process starts a fresh view.</summary>
    readonly ConcurrentDictionary<nint, (int Pid, OcrView View)> _ocr = new();

    OcrView OcrOf(nint hwnd, int pid) =>
        _ocr.AddOrUpdate(hwnd, _ => (pid, new OcrView()), (_, old) => old.Pid == pid ? old : (pid, new OcrView())).View;

    /// <summary>The window's own pixels as a frame of its bounds, or null (blocked, renders nothing).</summary>
    static System.Drawing.Bitmap? OwnPixels(nint hwnd, WindowInfo info, CaptureRoute.Verdict route) => route.Kind switch
    {
        CaptureRoute.Kind.Blocked => null,
        // A window on another virtual desktop is never on the user's screen: those pixels belong to their own windows.
        CaptureRoute.Kind.Screen when !info.Has(WindowFlags.OtherDesktop) => CaptureService.GrabScreen(info.Bounds),
        _ => CaptureService.GrabWindow(hwnd, info.Bounds),
    };

    /// <summary>
    /// Fuses OCR lines into root when its window has blind regions. Returns a note for the output (null if none);
    /// adds counts (never text) to the observe journal entry.
    /// </summary>
    string? ObserveOcr(nint hwnd, WindowInfo info, ElementNode root, Dictionary<string, object?> log)
    {
        // A hung app would block PrintWindow; elevated ones are refused before this.
        if (info.Has(WindowFlags.Minimized) || Windows.IsHung(hwnd)) return null;
        // Battery saver: no automatic OCR (capture with ocr still reads on request).
        if (Uia.Budget.Saver) return null;
        // Most windows have no blind region: decided from the tree alone, before any z-order walk or pixels.
        var plan = Coverage.Find(root, info.Bounds);
        if (plan.Regions.Count == 0) return null;
        var route = CaptureService.Route(hwnd, info.Bounds);
        if (route.Kind == CaptureRoute.Kind.Blocked) return null; // the app excludes it from capture: no pixels, no OCR

        var view = OcrOf(hwnd, info.Pid);
        lock (view.Lock) // Refresh writes the state Quiet reads
            if (view.Quiet(plan, info.Bounds, Environment.TickCount64)) return null; // the same regions read as nothing a moment ago
        var sw = Stopwatch.StartNew();
        byte[] px;
        int w, h, stride;
        using (var bmp = OwnPixels(hwnd, info, route))
        {
            // A frame that does not match the bounds (PrintWindow clipped it) would misplace every line.
            if (bmp is null || bmp.Width != info.Bounds.W || bmp.Height != info.Bounds.H) return null;
            (px, stride) = CaptureService.Pixels(bmp);
            (w, h) = (bmp.Width, bmp.Height);
        }
        OcrView.Outcome res;
        try
        {
            lock (view.Lock)
                res = view.Refresh(root, plan, info.Bounds, px, w, h, stride,
                    crop => Capture.RecognizeCrop(px, stride, crop),
                    () => sw.ElapsedMilliseconds >= OcrView.BudgetMs,
                    (key, node) => Uia.RegisterOcr(hwnd, key, node), Environment.TickCount64);
        }
        finally { CaptureService.ReturnPixels(px); } // the frame buffer is reused by the next OCR (P1.T10)
        log["ocr"] = res.Added.Count;
        log["ocr_read"] = res.Read;
        log["ocr_ms"] = sw.ElapsedMilliseconds;
        if (res.Fused.Masked > 0) log["ocr_masked"] = res.Fused.Masked;
        return res.Unread > 0 ? $"(ocr: {res.Unread} changed area(s) not read within {OcrView.BudgetMs} ms; observe again for them)\n" : null;
    }

    /// <summary>
    /// An OCR ref right before acting: a fresh frame must still show its text near its spot (similarity 0.8), else
    /// STALE_REF. Returns the screen point of the fresh line and its text (for the risk check only). Messages never
    /// carry the text: they reach the journal.
    /// </summary>
    ((int X, int Y) Point, string Text) VerifyOcr(nint hwnd, WindowInfo info, int id)
    {
        string who = $"{info.Id}.e{id} (text read by OCR)";
        if (!_ocr.TryGetValue(hwnd, out var v) || v.Pid != info.Pid)
            throw new UcaException(ErrorCodes.StaleRef, $"{who} is from an earlier read; observe {info.Id} again");
        if (info.Has(WindowFlags.Minimized)) throw new UcaException(ErrorCodes.NotInteractable, $"{info.Id} is minimized; restore it first");
        if (Windows.IsHung(hwnd)) throw new UcaException(ErrorCodes.AppHung, $"{info.Id} {info.App} is not responding", retryable: true);
        var route = CaptureService.Route(hwnd, info.Bounds);
        if (route.Kind == CaptureRoute.Kind.Blocked)
            throw new UcaException(ErrorCodes.CaptureBlocked, $"{info.Id} is excluded from capture by its app: {who} cannot be checked");
        byte[] px;
        int w, h, stride;
        using (var bmp = OwnPixels(hwnd, info, route))
        {
            if (bmp is null || bmp.Width != info.Bounds.W || bmp.Height != info.Bounds.H)
                throw new UcaException(ErrorCodes.StaleRef, $"{info.Id} renders nothing whole now: {who} cannot be checked; observe {info.Id} again", retryable: true);
            (px, stride) = CaptureService.Pixels(bmp);
            (w, h) = (bmp.Width, bmp.Height);
        }
        OcrView.Verified r;
        try { lock (v.View.Lock) r = v.View.Recheck(id, info.Bounds, px, w, h, stride, crop => Capture.RecognizeCrop(px, stride, crop)); }
        finally { CaptureService.ReturnPixels(px); }
        if (r.Point is not { } p || r.Text is not { } text)
            throw new UcaException(ErrorCodes.StaleRef, r.Check.Line is null
                ? $"{who} is no longer there; observe {info.Id} again"
                : $"{who} changed (similarity {r.Check.Similarity.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} < 0.8); observe {info.Id} again");
        return (p, text);
    }

    /// <summary>
    /// After the user approved an action on an OCR ref: one more fresh read right before acting. The text the dialog
    /// showed must still be there (0.8) within a few pixels of where it was, else STALE_REF and nothing is done;
    /// the action then goes to the fresh point.
    /// </summary>
    Target OcrStillApproved(Target t, int id)
    {
        var info = Windows.Describe(t.Hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, $"{t.Label}: its window closed; nothing was done");
        var (p, seen) = VerifyOcr(t.Hwnd, info, id);
        if (t.Point is not { } q || t.Anchor is not { } an
            || !OcrView.StillApproved(t.PointText ?? "", (q.X - an.Bounds.X, q.Y - an.Bounds.Y), seen, (p.X - info.Bounds.X, p.Y - info.Bounds.Y)))
            throw new UcaException(ErrorCodes.StaleRef, $"{info.Id}.e{id} (text read by OCR) changed or moved while the user was asked; nothing was done; observe {info.Id} again");
        return t with { Point = p, Anchor = (t.Hwnd, info.Bounds) };
    }
}
