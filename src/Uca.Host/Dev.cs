using System.Diagnostics;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>Read-only developer probes: uca dev list | system | snap &lt;app|wN&gt; [full] | find &lt;app&gt; &lt;role&gt; [name~] | at &lt;app&gt; x y.</summary>
static class Dev
{
    /// <summary>
    /// `uca dev elements &lt;app&gt; [sec]` (P1.T19, read-only, nothing shown): the element WinEvents the daemon would
    /// watch for that app's process, counted for a few seconds, and how many the client-object filter keeps.
    /// </summary>
    static int Elements(List<WindowInfo> all, string app, int seconds)
    {
        var w = all.FirstOrDefault(x => x.App == app && AppClasses.HasElementSignals(AppClasses.Classify(x.App, x.ClassName)));
        if (w is null) { Console.WriteLine($"no Chromium/Electron/Firefox window of {app}"); return 1; }
        Console.Write($"{w.App} pid {w.Pid} ({AppClasses.Classify(w.App, w.ClassName)}), " + ElementEventsProbe.Run(w.Pid, seconds));
        return 0;
    }

    public static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var windows = new WindowService();
        var uia = new UiaService();
        var cmd = args.ElementAtOrDefault(0) ?? "list";
        if (cmd == "mcp") return McpCall(args.Skip(1).ToArray()).GetAwaiter().GetResult();
        if (cmd == "waitidle")
        {
            // Blocks until nobody touched mouse/keyboard for N seconds (max wait M minutes): input tests must not fight the user.
            int need = int.Parse(args.ElementAtOrDefault(1) ?? "45") * 1000, maxMin = int.Parse(args.ElementAtOrDefault(2) ?? "120");
            var until = DateTime.UtcNow.AddMinutes(maxMin);
            while (WindowService.IdleMs() < need)
            {
                if (DateTime.UtcNow > until) { Console.WriteLine("user never idle"); return 1; }
                Thread.Sleep(1000);
            }
            Console.WriteLine($"idle {WindowService.IdleMs() / 1000}s");
            return 0;
        }
        if (cmd == "system")
        {
            // What observe {target:"system"} reads (P3.T11): the taskbar, read-only.
            var sw0 = Stopwatch.StartNew();
            var (items, bars) = uia.TaskbarItems();
            Console.Write(SystemUi.Render(items, bars));
            Console.WriteLine($"-- {items.Count} items, {sw0.ElapsedMilliseconds} ms");
            return 0;
        }
        var all = windows.List();
        if (cmd == "elements") return Elements(all, args.ElementAtOrDefault(1) ?? "code", int.TryParse(args.ElementAtOrDefault(2), out var sec) ? sec : 10);
        if (cmd == "giveback")
        {
            // Spike S18, with the user at the keyboard: they keep typing in the "UCA S18 user" window for the whole run.
            var script = args.ElementAtOrDefault(1) ?? "tests/fixtures/s22-fixture.ps1";
            int trials = int.TryParse(args.ElementAtOrDefault(2), out var tr18) ? tr18 : 30;
            if (!File.Exists(script)) { Console.WriteLine($"no fixture script {script}"); return 1; }
            string ps = $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.GetFullPath(script)}\"";
            Process Fixture(string extra) => Process.Start(new ProcessStartInfo("powershell.exe", $"{ps} {extra}") { UseShellExecute = false, CreateNoWindow = true })!;
            using var targetProc = Fixture("-Title \"UCA S18 target\" -X 120 -Y 120 -Seconds 900");
            using var userProc = Fixture("-Title \"UCA S18 user\" -X 300 -Y 260 -Seconds 900");
            try
            {
                WindowInfo? Wait(string title)
                {
                    for (var until = DateTime.UtcNow.AddSeconds(20); DateTime.UtcNow < until; Thread.Sleep(200))
                        if (windows.List().FirstOrDefault(x => x.Title == title) is { } w) return w;
                    return null;
                }
                if (Wait("UCA S18 target") is not { } t || Wait("UCA S18 user") is not { } u) { Console.WriteLine("fixture windows did not show"); return 1; }
                var input = new InputService(new PhysicalInputMonitor());
                try { windows.Activate((nint)u.Handle, input); } catch (UcaException) { }
                Console.WriteLine($"type anything in the \"UCA S18 user\" window, without stopping, until this says done ({trials} trials per method)...");
                Console.Write(GiveBackBench.Run(input, (nint)u.Handle, (nint)t.Handle, trials));
                Console.WriteLine("done");
                return 0;
            }
            finally
            {
                foreach (var p in new[] { targetProc, userProc })
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
        }
        if (cmd == "launches")
        {
            // Spike S9: apps launched from this background process, with a fixture "user" window in front. Windows show
            // (only while the user is away, or with them watching); every launched window is closed again.
            var script = args.ElementAtOrDefault(1) ?? "tests/fixtures/s22-fixture.ps1";
            int trials = int.TryParse(args.ElementAtOrDefault(2), out var tr9) ? tr9 : 5;
            var apps = (args.ElementAtOrDefault(3) ?? "notepad,calc,explorer,splash").Split(',');
            if (!File.Exists(script)) { Console.WriteLine($"no fixture script {script}"); return 1; }
            string ps = $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.GetFullPath(script)}\"";
            var cases = new List<LaunchCase>();
            var folder = Path.Combine(Path.GetTempPath(), "uca-s9-folder"); // what the explorer case opens; removed at the end
            foreach (var app in apps)
            {
                // Never one the user has open: Notepad would bring back their tabs, Calculator their window.
                bool open = all.Any(w => app == "notepad" ? w.App == "notepad" : app == "calc" && w.Title is "Калькулятор" or "Calculator");
                if (open) { Console.WriteLine($"skipped {app}: the user has it open"); continue; }
                if (app == "explorer") Directory.CreateDirectory(folder);
                cases.Add(app switch
                {
                    "notepad" => new LaunchCase("notepad", "notepad.exe", "", (n, _) => n == "notepad"),
                    "calc" => new LaunchCase("calculator (UWP)", "calc.exe", "", (n, cls) => n == "calculatorapp" || n == "applicationframehost" && cls == "ApplicationFrameWindow"),
                    "explorer" => new LaunchCase("explorer folder", folder, "", (n, cls) => n == "explorer" && cls == "CabinetWClass"),
                    "splash" => new LaunchCase("topmost splash", "powershell.exe", $"{ps} -Title \"UCA S9 splash\" -TopMostMs 1500 -Seconds 60",
                        (n, t) => n == "powershell" && t == "title:UCA S9 splash", Kill: true),
                    _ => throw new UcaException(ErrorCodes.BadArgs, $"unknown app {app}: notepad, calc, explorer, splash"),
                });
            }
            using var frontProc = Process.Start(new ProcessStartInfo("powershell.exe", $"{ps} -Title \"UCA S9 front\" -Front -X 260 -Y 200 -Seconds 600")
                { UseShellExecute = false, CreateNoWindow = true })!;
            try
            {
                WindowInfo? front = null;
                for (var until = DateTime.UtcNow.AddSeconds(20); front is null && DateTime.UtcNow < until; Thread.Sleep(200))
                    front = windows.List().FirstOrDefault(x => x.Title == "UCA S9 front");
                if (front is null) { Console.WriteLine("the fixture user window did not show"); return 1; }
                var input = new InputService(new PhysicalInputMonitor());
                Console.Write(LaunchBench.Run(windows, input, (nint)front.Handle, cases, trials));
                return 0;
            }
            finally
            {
                try { if (!frontProc.HasExited) frontProc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                try { if (Directory.Exists(folder)) Directory.Delete(folder); } catch (IOException) { }
            }
        }
        if (cmd == "autosetfocus")
        {
            // Spike S22: two fixture windows show for the run (only while the user is away); both closed at the end.
            var script = args.ElementAtOrDefault(1) ?? "tests/fixtures/s22-fixture.ps1";
            int trials = int.TryParse(args.ElementAtOrDefault(2), out var tr) ? tr : 10;
            if (!File.Exists(script)) { Console.WriteLine($"no fixture script {script}"); return 1; }
            Process Fixture(string extra) => Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.GetFullPath(script)}\" {extra}") { UseShellExecute = false, CreateNoWindow = true })!;
            using var fixture = Fixture("-Title \"UCA S22 fixture\" -Seconds 300");
            using var frontProc = Fixture("-Title \"UCA S22 front\" -Front -X 200 -Y 160 -Seconds 300");
            try
            {
                WindowInfo? Wait(string title)
                {
                    for (var until = DateTime.UtcNow.AddSeconds(20); DateTime.UtcNow < until; Thread.Sleep(200))
                        if (windows.List().FirstOrDefault(x => x.Title == title) is { } w) return w;
                    return null;
                }
                if (Wait("UCA S22 fixture") is not { } t || Wait("UCA S22 front") is not { } f) { Console.WriteLine("fixture windows did not show"); return 1; }
                var input = new InputService(new PhysicalInputMonitor());
                Console.Write(AutoSetFocusBench.Run(windows, input, (nint)t.Handle, (nint)f.Handle, trials));
                return 0;
            }
            finally
            {
                foreach (var p in new[] { fixture, frontProc })
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
        }
        if (cmd == "signals")
        {
            // Spike S5, read-only: which changes of a window (any app) arrive as signals, per window state.
            var which = args.ElementAtOrDefault(1) ?? "notepad";
            var target = which.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(which[2..], System.Globalization.NumberStyles.HexNumber, null, out var hw)
                ? all.FirstOrDefault(x => x.Handle == hw) : all.FirstOrDefault(x => x.App == which);
            if (target is null) { Console.WriteLine($"no window {which} (an app name as `dev list` shows it, or 0xHWND)"); return 1; }
            int secs = int.TryParse(args.ElementAtOrDefault(2), out var s2) ? s2 : 60;
            Console.WriteLine($"{Format.Window(target)}\nlogging {secs} s; change the window meanwhile (in front, covered, minimized)...");
            Console.Write(SignalsProbe.Run(uia, (nint)target.Handle, target.Pid, secs));
            return 0;
        }
        if (cmd == "list")
        {
            Console.WriteLine("# ids below are local to this probe; the daemon numbers windows separately (use: dev mcp observe {})");
            foreach (var w in all) Console.WriteLine(Format.Window(w));
            return 0;
        }

        var key = args.ElementAtOrDefault(1) ?? "";
        var win = all.FirstOrDefault(w => w.Id == key) ?? all.FirstOrDefault(w => w.App == key && !w.Has(WindowFlags.Minimized)) ?? all.FirstOrDefault(w => w.App == key);
        if (win is null) { Console.WriteLine("no window " + key); return 1; }
        Console.WriteLine(Format.Window(win));
        var sw = Stopwatch.StartNew();
        if (cmd == "snap")
        {
            var root = uia.SnapshotSettled((nint)win.Handle, win.ClassName);
            var ms = sw.ElapsedMilliseconds;
            bool full = args.Contains("full");
            var (text, emitted, total) = Format.Tree(root, new TreeOptions(Full: full, MaxItems: args.Contains("all") ? 100_000 : 150,
                Bounds: args.Contains("bounds"), Viewport: win.Bounds, TrustOffscreen: !args.Contains("nooff")));
            Console.Write(text);
            Console.WriteLine($"-- {UiaService.Count(root)} nodes, {emitted}/{total} lines, {text.Length} chars, {ms} ms");
        }
        else if (cmd == "at")
        {
            // What a click at screen x,y would hit inside this window (also while covered); nothing is clicked.
            int x = int.Parse(args[2]), y = int.Parse(args[3]);
            var hit = uia.ElementAtIn((nint)win.Handle, x, y, n => Agent.ClicksInBackground(n) || Agent.IsField(n));
            Console.WriteLine(hit is null ? "nothing" : Format.ElementLine(hit.Node, bounds: true) + $" flags={hit.Node.Flags}");
            Console.WriteLine($"-- {sw.ElapsedMilliseconds} ms");
        }
        else if (cmd == "find")
        {
            var sel = new Selector { Role = args.ElementAtOrDefault(2) is { } r ? Roles.Normalize(r) : null, NameContains = args.ElementAtOrDefault(3) };
            foreach (var n in uia.Find((nint)win.Handle, sel, limit: 50)) Console.WriteLine(Format.ElementLine(n, bounds: true));
            Console.WriteLine($"-- {sw.ElapsedMilliseconds} ms");
        }
        return 0;
    }

    /// <summary>End-to-end through the real path: MCP client → `uca mcp` proxy → daemon. Args: tool json [tool json…].</summary>
    static async Task<int> McpCall(string[] calls)
    {
        var sw = Stopwatch.StartNew();
        var transport = new ModelContextProtocol.Client.StdioClientTransport(new()
        {
            Name = "uca", Command = Environment.ProcessPath!, Arguments = ["mcp"],
        });
        await using var client = await ModelContextProtocol.Client.McpClient.CreateAsync(transport);
        Console.WriteLine($"connected in {sw.ElapsedMilliseconds} ms; server instructions {client.ServerInstructions?.Length} chars");
        if (calls.Length == 0)
        {
            var tools = await client.ListToolsAsync();
            int schemaChars = 0, tokens = Tokens.Estimate(client.ServerInstructions);
            foreach (var t in tools)
            {
                var schema = t.ProtocolTool.InputSchema.GetRawText();
                var len = t.Description.Length + schema.Length;
                schemaChars += len;
                tokens += Tokens.Estimate(t.Description) + Tokens.Estimate(schema);
                Console.WriteLine($"{t.Name}: {len} chars");
            }
            Console.WriteLine($"total tool defs {schemaChars} chars; with instructions ~{tokens} tokens (per-script estimate)");
            return 0;
        }
        for (int i = 0; i + 1 < calls.Length; i += 2)
        {
            if (calls[i] == "sleep") { await Task.Delay(int.Parse(calls[i + 1])); continue; } // test pacing
            var args = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(calls[i + 1]);
            sw.Restart();
            var r = await client.CallToolAsync(calls[i], args);
            Console.WriteLine($"--- {calls[i]} {sw.ElapsedMilliseconds} ms{(r.IsError == true ? " (error)" : "")}");
            foreach (var c in r.Content)
            {
                if (c is ModelContextProtocol.Protocol.TextContentBlock tb) Console.WriteLine(tb.Text);
                else if (c is ModelContextProtocol.Protocol.ImageContentBlock ib) Console.WriteLine($"[image {ib.MimeType} {ib.Data.Length / 1024} KB base64]");
            }
        }
        return 0;
    }
}
