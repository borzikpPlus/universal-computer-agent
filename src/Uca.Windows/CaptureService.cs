using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Uca.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using static Uca.Windows.Native;

namespace Uca.Windows;

public sealed record OcrLine(int Id, string Text, Rect Bounds);

/// <summary>A captured image plus the mapping back to screen pixels: screen = Origin + image / Scale.</summary>
public sealed class Capture
{
    public required int Id { get; init; }
    public required Rect Source { get; init; }
    public required double Scale { get; init; }
    public required byte[] Bytes { get; init; }
    public required string Mime { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    /// <summary>The window captured (0 = screen/region): points on the image belong to it even if it is covered.</summary>
    public nint Hwnd { get; init; }
    /// <summary>That window's rect when captured: its points follow the window if it moves.</summary>
    public Rect WindowBounds { get; init; }
    /// <summary>Display-configuration version it was taken under: after a monitor, resolution or scaling change its points are refused.</summary>
    public int Display { get; init; }
    public List<OcrLine> Lines { get; set; } = [];

    public (int X, int Y) ToScreen(int ix, int iy) =>
        (Source.X + (int)Math.Round(ix / Scale), Source.Y + (int)Math.Round(iy / Scale));
}

/// <summary>Screen/window capture (GDI BitBlt or PrintWindow), downscaling, PNG, Windows OCR (ru + en).</summary>
public sealed class CaptureService
{
    readonly Lock _lock = new();
    readonly Dictionary<int, Capture> _captures = [];
    int _next = 1;
    readonly OcrEngine? _ocrRu, _ocrEn;

    public CaptureService()
    {
        _ocrRu = TryOcr("ru");
        _ocrEn = TryOcr("en-US");
    }

    static OcrEngine? TryOcr(string lang)
    {
        try { return OcrEngine.TryCreateFromLanguage(new Language(lang)); }
        catch { return null; }
    }

    public Capture Get(int id)
    {
        lock (_lock)
            return _captures.TryGetValue(id, out var c) ? c
                : throw new UcaException(ErrorCodes.StaleRef, $"capture c{id} expired (the last 60 are kept; UCA restarts clear them); capture again");
    }

    /// <summary>
    /// Copies a screen region (what the user sees, any app, incl. canvas/GPU content). For a window target only after
    /// Route said Screen: otherwise these are the pixels of whatever covers it.
    /// </summary>
    public static Bitmap GrabScreen(Rect r)
    {
        var bmp = new Bitmap(r.W, r.H, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.W, r.H), CopyPixelOperation.SourceCopy);
        return bmp;
    }

    /// <summary>Whether a screen grab of <paramref name="region"/> would show the window's own pixels (see CaptureRoute).</summary>
    public static CaptureRoute.Verdict Route(nint hwnd, Rect region)
    {
        if (!GetWindowDisplayAffinity(hwnd, out uint affinity)) affinity = 0;
        var above = new List<CaptureRoute.Layer>();
        // The step cap only guards against a z-order that keeps changing under the walk.
        nint h = GetWindow(hwnd, GW_HWNDPREV);
        for (int n = 0; h != 0 && n < 4096; h = GetWindow(h, GW_HWNDPREV), n++)
        {
            if (!IsWindowVisible(h) || IsIconic(h)) continue;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) continue;
            above.Add(new(h, WindowService.Bounds(h)));
        }
        return CaptureRoute.Decide(affinity, region, WindowService.VirtualScreen(), above, WindowService.WindowAt, w => OwnedBy(w, hwnd));
    }

    /// <summary>The window itself or a popup it owns, directly or through other owned popups.</summary>
    static bool OwnedBy(nint h, nint target)
    {
        for (int i = 0; h != 0 && i < 16; h = GetWindow(h, GW_OWNER), i++)
            if (h == target) return true;
        return false;
    }

    /// <summary>Window content even when covered by other windows. Some GPU apps return black (null).</summary>
    public static Bitmap? GrabWindow(nint hwnd, Rect bounds)
    {
        GetWindowRect(hwnd, out var outer);
        int w = outer.Right - outer.Left, h = outer.Bottom - outer.Top;
        if (w <= 0 || h <= 0) return null;
        var full = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(full))
        {
            var hdc = g.GetHdc();
            bool ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
            g.ReleaseHdc(hdc);
            if (!ok) { full.Dispose(); return null; }
        }
        // Crop the invisible resize border so the image matches the visible bounds.
        var crop = new Rectangle(bounds.X - outer.Left, bounds.Y - outer.Top, bounds.W, bounds.H);
        crop.Intersect(new Rectangle(0, 0, w, h));
        if (crop.Width <= 0 || crop.Height <= 0 || IsBlank(full)) { full.Dispose(); return null; }
        var bmp = full.Clone(crop, PixelFormat.Format32bppArgb);
        full.Dispose();
        return bmp;
    }

    /// <summary>Every point of a grid black: for a window grab, an app that does not support PrintWindow.</summary>
    public static bool IsBlank(Bitmap b, int grid = 8)
    {
        for (int y = 1; y < grid; y++)
        for (int x = 1; x < grid; x++)
        {
            var c = b.GetPixel(b.Width * x / grid, b.Height * y / grid);
            if (c.R > 8 || c.G > 8 || c.B > 8) return false;
        }
        return true;
    }

    static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>Downscales to maxSide and encodes. JPEG by default: ~10x smaller than PNG, same image-token cost.</summary>
    public Capture Store(Bitmap src, Rect source, int maxSide, bool ocr, bool png = false, nint hwnd = 0, Rect windowBounds = default, int display = 0)
    {
        double scale = Math.Min(1.0, (double)maxSide / Math.Max(src.Width, src.Height));
        int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
        byte[] bytes;
        using (var img = new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(img))
            {
                g.InterpolationMode = scale < 1.0 ? InterpolationMode.HighQualityBilinear : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(src, 0, 0, w, h);
            }
            using var ms = new MemoryStream();
            if (png) img.Save(ms, ImageFormat.Png);
            else
            {
                using var p = new EncoderParameters(1);
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                img.Save(ms, JpegCodec, p);
            }
            bytes = ms.ToArray();
        }

        Capture cap;
        lock (_lock)
        {
            cap = new Capture { Id = _next++, Hwnd = hwnd, WindowBounds = windowBounds, Display = display, Source = source, Scale = scale, Bytes = bytes, Mime = png ? "image/png" : "image/jpeg", Width = w, Height = h };
            _captures[cap.Id] = cap;
            if (_captures.Count > 60) _captures.Remove(_captures.Keys.Min());
        }
        if (ocr) cap.Lines = Recognize(src, source);
        return cap;
    }

    /// <summary>
    /// OCR at full resolution; boxes are screen pixels. Both engines run; per line the Russian read wins only if it
    /// contains letters that exist in Cyrillic alone; otherwise it is Latin text the ru engine turned into look-alikes
    /// ("Ореп" for "Open") and the English read is used.
    /// </summary>
    public List<OcrLine> Recognize(Bitmap bmp, Rect source)
    {
        using var sb = ToSoftwareBitmap(bmp); // megabytes of native memory: freed now, not at some finalizer run
        return Recognize(sb, source);
    }

    /// <summary>
    /// OCR of one crop of a frame's BGRA pixels (observe's OCR: the frame was blanked where masks are, so only those
    /// pixels reach the recognizer). Boxes are in frame pixels.
    /// </summary>
    public List<OcrText> RecognizeCrop(byte[] px, int stride, Rect crop)
    {
        int len = crop.W * 4 * crop.H;
        var bytes = Frame.Take(len); // a frame crop is megabytes: reused, not a new large-heap array each time
        SoftwareBitmap sb;
        try
        {
            for (int y = 0; y < crop.H; y++) Buffer.BlockCopy(px, (crop.Y + y) * stride + crop.X * 4, bytes, y * crop.W * 4, crop.W * 4);
            sb = SoftwareBitmap.CreateCopyFromBuffer(bytes.AsBuffer(0, len), BitmapPixelFormat.Bgra8, crop.W, crop.H, BitmapAlphaMode.Premultiplied);
        }
        finally { Frame.Give(bytes); }
        using (sb) return Recognize(sb, crop).Select(l => new OcrText(l.Text, l.Bounds)).ToList();
    }

    /// <summary>
    /// A bitmap's pixels as top-down BGRA bytes (a copy: blanking them never touches the bitmap), in a reused buffer
    /// that may be longer than stride × height: hand it back with <see cref="ReturnPixels"/> once done.
    /// </summary>
    public static (byte[] Px, int Stride) Pixels(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int len = data.Stride * bmp.Height;
            var px = Pix.Take(len);
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, len);
            return (px, data.Stride);
        }
        finally { bmp.UnlockBits(data); }
    }

    public static void ReturnPixels(byte[] px) => Pix.Give(px);

    /// <summary>Both engines' reads merged by <see cref="OcrMerge"/> (columns split, ru vs en per line).</summary>
    List<OcrLine> Recognize(SoftwareBitmap sb, Rect source) => RecognizeTimed(sb, source, parallel: false).Lines;

    (List<OcrLine> Lines, double RuMs, double EnMs) RecognizeTimed(SoftwareBitmap sb, Rect source, bool parallel)
    {
        OcrResult? ru, en;
        double ruMs, enMs;
        if (parallel)
        {
            var t = System.Diagnostics.Stopwatch.StartNew();
            var a = Task.Run(() => Run(_ocrRu, sb));
            var b = Task.Run(() => Run(_ocrEn, sb));
            Task.WaitAll(a, b);
            (ru, en, ruMs, enMs) = (a.Result, b.Result, t.Elapsed.TotalMilliseconds, t.Elapsed.TotalMilliseconds);
        }
        else
        {
            var t = System.Diagnostics.Stopwatch.StartNew();
            ru = Run(_ocrRu, sb);
            ruMs = t.Elapsed.TotalMilliseconds;
            t.Restart();
            en = Run(_ocrEn, sb);
            enMs = t.Elapsed.TotalMilliseconds;
        }
        var merged = OcrMerge.Merge(Lines(ru), Lines(en));
        var result = new List<OcrLine>(merged.Count);
        foreach (var (text, box) in merged)
            result.Add(new OcrLine(result.Count + 1, text, new Rect(source.X + box.X, source.Y + box.Y, box.W, box.H)));
        return (result, ruMs, enMs);
    }

    /// <summary>S19 (`uca bench ocr`): one recognition of a bitmap, the two engines one after the other or at once.</summary>
    public (List<OcrLine> Lines, double RuMs, double EnMs) RecognizeBench(Bitmap bmp, Rect source, bool parallel)
    {
        using var sb = ToSoftwareBitmap(bmp);
        return RecognizeTimed(sb, source, parallel);
    }

    static List<OcrRead> Lines(OcrResult? r)
    {
        var list = new List<OcrRead>();
        if (r is null) return list;
        foreach (var line in r.Lines)
        {
            var words = new List<(string, Rect)>(line.Words.Count);
            double l = double.MaxValue, t = double.MaxValue, rr = 0, b = 0;
            foreach (var w in line.Words)
            {
                var wb = w.BoundingRect;
                words.Add((w.Text, new Rect((int)wb.X, (int)wb.Y, (int)wb.Width, (int)wb.Height)));
                l = Math.Min(l, wb.X); t = Math.Min(t, wb.Y);
                rr = Math.Max(rr, wb.X + wb.Width); b = Math.Max(b, wb.Y + wb.Height);
            }
            list.Add(new OcrRead(line.Text, new Rect((int)l, (int)t, (int)(rr - l), (int)(b - t)), words));
        }
        return list;
    }

    static OcrResult? Run(OcrEngine? engine, SoftwareBitmap sb)
    {
        if (engine is null) return null;
        if (sb.PixelWidth > OcrEngine.MaxImageDimension || sb.PixelHeight > OcrEngine.MaxImageDimension) return null;
        return engine.RecognizeAsync(sb).AsTask().GetAwaiter().GetResult();
    }

    static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int len = data.Stride * bmp.Height;
        var bytes = Frame.Take(len); // megabytes per frame: reused instead of a new large-heap array per OCR
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, len);
            return SoftwareBitmap.CreateCopyFromBuffer(bytes.AsBuffer(0, len), BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            bmp.UnlockBits(data);
            Frame.Give(bytes);
        }
    }

    // Frame: what the recognizer copies from; Pix: a frame's pixels while observe's OCR works on them (both at once).
    static readonly FrameBuffer Frame = new(), Pix = new();

    /// <summary>Lets go of the frame buffers after 30 s without OCR (the 30 s idle tick calls it).</summary>
    public static void ReleaseIdle()
    {
        Frame.ReleaseIdle(Environment.TickCount64);
        Pix.ReleaseIdle(Environment.TickCount64);
    }

    /// <summary>
    /// The one reusable frame buffer (P1.T10): OCR copies each frame's pixels through it instead of a new
    /// multi-megabyte array per call. A shared ArrayPool drops arrays this big at every gen2 collection, which the next
    /// allocation of one triggers again. Pinned (its own heap: never moved, never compacted around); the largest frame
    /// seen is kept, a parallel OCR gets an array of its own; freed after 30 s unused.
    /// </summary>
    sealed class FrameBuffer
    {
        const long IdleMs = 30_000;
        readonly Lock _lock = new();
        byte[]? _buf;
        long _used;

        public byte[] Take(int len)
        {
            lock (_lock)
            {
                _used = Environment.TickCount64;
                if (_buf is { } b && b.Length >= len) { _buf = null; return b; }
            }
            return GC.AllocateUninitializedArray<byte>(len, pinned: true);
        }

        // Up to one 1440p frame is kept; a bigger one (a 4K monitor, a desktop of several) is let go at once: pinned,
        // it would stay until a gen2 collection, which background GC makes rare.
        const int MaxKeep = 2560 * 1440 * 4;

        public void Give(byte[] b)
        {
            if (b.Length > MaxKeep) return;
            lock (_lock)
            {
                if (_buf is null || b.Length > _buf.Length) _buf = b;
                _used = Environment.TickCount64;
            }
        }

        public void ReleaseIdle(long now)
        {
            lock (_lock) if (_buf is not null && now - _used > IdleMs) _buf = null;
        }
    }
}
