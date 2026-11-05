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
        // Most windows have no blind region: decided from the tree alone, before any z-order walk or pixels.
        var plan = Coverage.Find(root, info.Bounds);
        if (plan.Regions.Count == 0) return null;
        var route = CaptureService.Route(hwnd, info.Bounds);
        if (route.Kind == CaptureRoute.Kind.Blocked) return null; // the app excludes it from capture: no pixels, no OCR

        var sw = Stopwatch.StartNew();
        byte[] px;
        int w, h, stride;
        using (var bmp = OwnPixels(hwnd, info, route))
        {
            if (bmp is null) return null;
            (px, stride) = CaptureService.Pixels(bmp);
            (w, h) = (bmp.Width, bmp.Height);
        }
        var view = OcrOf(hwnd, info.Pid);
        OcrView.Outcome res;
        lock (view.Lock)
            res = view.Refresh(root, plan, info.Bounds, px, w, h, stride,
                crop => Capture.RecognizeCrop(px, stride, crop),
                () => sw.ElapsedMilliseconds >= OcrView.BudgetMs,
                (key, node) => Uia.RegisterOcr(hwnd, key, node));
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
            if (bmp is null) throw new UcaException(ErrorCodes.StaleRef, $"{info.Id} renders nothing now: {who} cannot be checked; observe {info.Id} again", retryable: true);
            (px, stride) = CaptureService.Pixels(bmp);
            (w, h) = (bmp.Width, bmp.Height);
        }
        OcrView.Verified r;
        lock (v.View.Lock) r = v.View.Recheck(id, info.Bounds, px, w, h, stride, crop => Capture.RecognizeCrop(px, stride, crop));
        if (r.Point is not { } p || r.Text is not { } text)
            throw new UcaException(ErrorCodes.StaleRef, r.Check.Line is null
                ? $"{who} is no longer there; observe {info.Id} again"
                : $"{who} changed (similarity {r.Check.Similarity.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} < 0.8); observe {info.Id} again");
        return (p, text);
    }
}
