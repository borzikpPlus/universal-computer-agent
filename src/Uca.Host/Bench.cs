using System.Diagnostics;
using System.Globalization;
using System.Text;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// Read-only micro-benchmarks on the live desktop: nothing is clicked or typed.
/// Output: markdown on stdout and in bench/out (repo) or %LOCALAPPDATA%\UCA\bench.
/// </summary>
static class Bench
{
    static readonly string[] Apps = ["notepad", "explorer", "systemsettings", "code", "telegram", "discord", "slack", "chatgpt", "firefox", "chrome", "msedge"];

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.FirstOrDefault() == "gc") return Gc();
        if (args.FirstOrDefault() == "ocr") return OcrConcurrency();
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.Append("# UCA bench ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append('\n');
        sb.Append($"Machine: {Environment.MachineName}, {Environment.ProcessorCount} threads, OS {Environment.OSVersion.Version}, power: {PowerSource()}\n\n");

        var windows = new WindowService();
        var uia = new UiaService();
        var capture = new CaptureService();

        // 1. Window list
        var t = Time(30, () => windows.List());
        int count = windows.List().Count;
        sb.Append("## Window list\n").Append($"{count} windows: p50 {t.P50:0.0} ms, p95 {t.P95:0.0} ms\n\n");

        // 2. UIA per app
        sb.Append("## UIA snapshot per app\n");
        sb.Append("| app | nodes | full p50 ms | visible-BFS p50 ms | BFS nodes | lines | lines lost by BFS | out chars | ~tokens | find buttons ms |\n");
        sb.Append("|---|---|---|---|---|---|---|---|---|---|\n");
        var all = windows.List();
        foreach (var app in Apps)
        {
            var w = all.FirstOrDefault(x => x.App == app && !x.Has(WindowFlags.Minimized) && x.Kind == "app")
                    ?? all.FirstOrDefault(x => x.App == app);
            if (w is null) continue;
            var h = (nint)w.Handle;
            try
            {
                ElementNode? root = null;
                uia.SnapshotSettled(h, w.ClassName); // warm-up (Chromium/Electron build their tree on first UIA contact)
                var full = Time(5, () => root = uia.Snapshot(h));
                ElementNode? vis = null;
                var bounded = Time(5, () => vis = uia.SnapshotBounded(h, 6000, w.Bounds));
                var opts = new TreeOptions(MaxItems: 100_000, Viewport: w.Bounds, Collapse: false); // every element on its own line
                var (text, lines, _) = Format.Tree(root!, opts);
                var fullLines = Format.LinesById(text);
                var visLines = Format.LinesById(Format.Tree(vis!, opts).Text);
                int lost = fullLines.Keys.Count(k => !visLines.ContainsKey(k));
                var findSel = new Selector { Role = "button" };
                var find = Time(5, () => uia.Find(h, findSel, limit: 500));
                sb.Append(inv, $"| {app} | {UiaService.Count(root!)} | {full.P50:0} | {bounded.P50:0} | {UiaService.Count(vis!)} | {lines} | {lost} | {text.Length} | {Tokens.Estimate(text)} | {find.P50:0} |\n");
            }
            catch (Exception ex)
            {
                sb.Append($"| {app} | error: {ex.GetType().Name} {Format.Clip(ex.Message, 60)} |||||||||\n");
            }
        }
        sb.Append("\n~tokens = per-script estimate (Tokens.Estimate: Latin, Cyrillic, symbols).\n\n");

        // 3. Capture
        sb.Append("## Capture\n");
        var screen = WindowService.VirtualScreen();
        var grab = Time(10, () => CaptureService.GrabScreen(screen).Dispose());
        sb.Append(inv, $"- screen BitBlt {screen.W}x{screen.H}: p50 {grab.P50:0.0} ms, p95 {grab.P95:0.0} ms\n");
        var winForPrint = all.FirstOrDefault(x => x.App == "code" && !x.Has(WindowFlags.Minimized)) ?? all.FirstOrDefault(x => !x.Has(WindowFlags.Minimized));
        if (winForPrint is not null)
        {
            bool ok = true;
            var pw = Time(5, () => { var b = CaptureService.GrabWindow((nint)winForPrint.Handle, winForPrint.Bounds); ok &= b is not null; b?.Dispose(); });
            sb.Append(inv, $"- PrintWindow {winForPrint.App} {winForPrint.Bounds.W}x{winForPrint.Bounds.H}: p50 {pw.P50:0.0} ms (content ok: {ok})\n");
        }
        using (var bmp = CaptureService.GrabScreen(screen))
        {
            foreach (var max in new[] { 1280, 1568, 1920 })
            foreach (var png in new[] { false, true })
            {
                Capture? c = null;
                var enc = Time(5, () => c = capture.Store(bmp, screen, max, ocr: false, png));
                sb.Append(inv, $"- downscale+{(png ? "PNG" : "JPEG")} max {max}: p50 {enc.P50:0} ms → {c!.Width}x{c.Height}, {c.Bytes.Length / 1024} KB, ~{c.Width * c.Height / 750} image tokens\n");
            }

            // 4. OCR
            sb.Append("\n## OCR (Windows.Media.Ocr, ru+en)\n");
            List<OcrLine> lines = [];
            var ocrFull = Time(3, () => lines = capture.Recognize(bmp, screen));
            sb.Append(inv, $"- full screen: p50 {ocrFull.P50:0} ms, {lines.Count} lines, {lines.Sum(l => l.Text.Length)} chars\n");
            var region = new Rect(0, 0, Math.Min(800, screen.W), Math.Min(600, screen.H));
            using var part = CaptureService.GrabScreen(region);
            var ocrPart = Time(3, () => capture.Recognize(part, region));
            sb.Append(inv, $"- region 800x600: p50 {ocrPart.P50:0} ms\n");
        }

        var report = sb.ToString();
        Console.Out.Write(report);
        var dir = args.FirstOrDefault() ?? Path.Combine(Paths.Data, "bench");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"bench-{DateTime.Now:yyyyMMdd-HHmm}.md"), report);
        return 0;
    }

    /// <summary>
    /// `uca bench gc` (P1.T10), offline: no window is read or touched. What one capture + OCR of a synthetic 1920x1080
    /// frame allocates, in all and on the large-object heap (from the runtime's allocation ticks, ~100 KB each),
    /// averaged over 10 rounds after a warm-up; the goal is at most 1 MB of large-heap allocation per round.
    /// </summary>
    static int Gc()
    {
        var capture = new CaptureService();
        using var bmp = new System.Drawing.Bitmap(1920, 1080, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        using (var font = new System.Drawing.Font("Segoe UI", 14))
        {
            g.Clear(System.Drawing.Color.White);
            for (int y = 10; y < 1060; y += 40) g.DrawString($"Строка {y}: line of text, Привет мир", font, System.Drawing.Brushes.Black, 20, y);
        }
        var src = new Rect(0, 0, bmp.Width, bmp.Height);
        capture.Store(bmp, src, 1280, ocr: true); // warm-up: engines, codecs, pools
        using var ticks = new AllocationTicks();
        double worst = 0;
        foreach (var (what, ocr) in new[] { ("capture (JPEG 1280)", false), ("OCR (ru+en)", true) })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long total0 = GC.GetTotalAllocatedBytes(precise: true), loh0 = ticks.Large;
            int gen2 = GC.CollectionCount(2);
            const int n = 10;
            var sw = Stopwatch.StartNew();
            int lines = 0;
            for (int i = 0; i < n; i++)
                if (ocr) lines = capture.Recognize(bmp, src).Count;
                else capture.Store(bmp, src, 1280, ocr: false);
            double ms = sw.Elapsed.TotalMilliseconds / n;
            double total = (GC.GetTotalAllocatedBytes(precise: true) - total0) / (double)n / (1 << 20);
            double loh = (ticks.Large - loh0) / (double)n / (1 << 20);
            worst = Math.Max(worst, loh);
            Console.Out.Write(string.Create(CultureInfo.InvariantCulture,
                $"{what} of 1920x1080{(ocr ? $" ({lines} lines)" : "")}: {ms:0} ms, allocated {total:0.00} MB, large-object heap ~{loh:0.00} MB " +
                $"per round, gen2 GCs {GC.CollectionCount(2) - gen2} in {n}\n"));
        }
        Console.Out.Write("goal: <= 1 MB of large-object heap per capture and per OCR\n");
        return worst <= 1 ? 0 : 1;
    }

    /// <summary>
    /// `uca bench ocr` (spike S19), offline: a synthetic 1920x1200 frame of mixed ru/en text, recognized 20 times with
    /// the ru and en engines one after the other and 20 times at once. GO for running them at once when its wall time
    /// is at most 0.65x the sequential one and the merged output is identical.
    /// </summary>
    static int OcrConcurrency()
    {
        var capture = new CaptureService();
        using var bmp = new System.Drawing.Bitmap(1920, 1200, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        using (var font = new System.Drawing.Font("Segoe UI", 13))
        {
            g.Clear(System.Drawing.Color.White);
            for (int y = 10, i = 0; y < 1160; y += 36, i++)
                g.DrawString(i % 2 == 0 ? $"Сообщение {i}: привет, как дела? Встреча в 10:30" : $"Message {i}: Open file, Save as, Settings",
                    font, System.Drawing.Brushes.Black, 20 + i % 3 * 300, y);
        }
        var src = new Rect(0, 0, bmp.Width, bmp.Height);
        capture.RecognizeBench(bmp, src, parallel: false); // warm-up: both engines loaded
        capture.RecognizeBench(bmp, src, parallel: true);
        const int n = 20;
        var results = new Dictionary<bool, (double Wall, double Cpu, double Ru, double En, string Output)>();
        foreach (var parallel in new[] { false, true })
        {
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            var cpu0 = proc.TotalProcessorTime;
            var sw = Stopwatch.StartNew();
            double ru = 0, en = 0;
            string output = "";
            for (int i = 0; i < n; i++)
            {
                var (lines, r, e) = capture.RecognizeBench(bmp, src, parallel);
                ru += r;
                en += e;
                output = string.Join("\n", lines.Select(l => $"{l.Text}@{l.Bounds}"));
            }
            proc.Refresh();
            results[parallel] = (sw.Elapsed.TotalMilliseconds / n, (proc.TotalProcessorTime - cpu0).TotalMilliseconds / n, ru / n, en / n, output);
        }
        var (seq, par) = (results[false], results[true]);
        bool same = seq.Output == par.Output;
        double ratio = par.Wall / seq.Wall;
        Console.Out.Write(string.Create(CultureInfo.InvariantCulture,
            $"sequential: wall {seq.Wall:0} ms, CPU {seq.Cpu:0} ms (ru {seq.Ru:0} ms, en {seq.En:0} ms)\n" +
            $"at once:    wall {par.Wall:0} ms, CPU {par.Cpu:0} ms\n" +
            $"ratio {ratio:0.00} (GO needs <= 0.65), merged output {(same ? "identical" : "DIFFERENT")} ({seq.Output.Split('\n').Length} lines)\n" +
            $"S19: {(ratio <= 0.65 && same ? "GO" : "NO-GO")}\n"));
        return ratio <= 0.65 && same ? 0 : 1;
    }

    /// <summary>The runtime's GCAllocationTick events, summed for large-object allocations.</summary>
    sealed class AllocationTicks : System.Diagnostics.Tracing.EventListener
    {
        long _large;
        public long Large => Interlocked.Read(ref _large);

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1); // GC
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) != true || e.PayloadNames is null) return;
            int kind = e.PayloadNames.IndexOf("AllocationKind"), amount = e.PayloadNames.IndexOf("AllocationAmount64");
            if (amount < 0) amount = e.PayloadNames.IndexOf("AllocationAmount");
            if (kind < 0 || amount < 0 || Convert.ToInt32(e.Payload![kind], CultureInfo.InvariantCulture) != 1) return; // 1 = large
            Interlocked.Add(ref _large, Convert.ToInt64(e.Payload[amount], CultureInfo.InvariantCulture));
        }
    }

    sealed record Stats(double P50, double P95, double Max);

    static Stats Time(int n, Action a)
    {
        var xs = new List<double>(n);
        for (int i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            a();
            xs.Add(sw.Elapsed.TotalMilliseconds);
        }
        xs.Sort();
        return new Stats(xs[xs.Count / 2], xs[Math.Min(xs.Count - 1, (int)Math.Ceiling(xs.Count * 0.95) - 1)], xs[^1]);
    }

    static string PowerSource() => System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus.ToString();
}
