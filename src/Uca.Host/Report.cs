using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Uca.Core;

namespace Uca.Host;

/// <summary>
/// Diagnostics over the journal: `uca log` (live, human-readable tail) and `uca report [days]` (error rates by
/// tool/app/action, slow calls, recent failures with their args). Opened from the tray they get their own window;
/// with redirected output (scripts, Claude) they just print.
/// </summary>
static class Report
{
    static readonly string Dir = Path.Combine(Paths.Data, "journal");

    sealed record Entry(DateTimeOffset Ts, JsonElement J)
    {
        public string Kind => A.Str(J, "kind") ?? "step";
        public string S(string n) => A.Str(J, n) ?? "";
        public long Ms => A.Get(J, "ms") is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : 0;
        public bool Ok => A.Bool(J, "ok", dflt: true);
    }

    static IEnumerable<Entry> Read(DateTime fromDay)
    {
        if (!Directory.Exists(Dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(Dir, "*.jsonl").Order())
        {
            if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day < fromDay.Date)
                continue;
            foreach (var line in ReadShared(f))
                if (Parse(line) is { } e) yield return e;
        }
    }

    static IEnumerable<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, Encoding.UTF8);
        while (r.ReadLine() is { } l) yield return l;
    }

    static Entry? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var j = JsonDocument.Parse(line).RootElement.Clone();
            return DateTimeOffset.TryParse(A.Str(j, "ts"), out var ts) ? new Entry(ts, j) : null;
        }
        catch (JsonException) { return null; }
    }

    // ---- uca report ----------------------------------------------------------------------------------------------

    public static int RunReport(string[] args)
    {
        bool own = ConsoleWindow.Ensure();
        int days = args.Select(a => int.TryParse(a, out var n) ? n : (int?)null).FirstOrDefault(n => n is not null) is int d ? Math.Clamp(d, 1, 60) : 1;
        bool turns = args.Contains("--turns"), interference = args.Contains("--interference");
        var from = DateTime.Today.AddDays(1 - days);
        var all = Read(from).ToList();
        var calls = all.Where(e => e.Kind == "call").ToList();
        var steps = all.Where(e => e.Kind == "step").ToList();
        var sb = new StringBuilder();
        sb.Append($"UCA — отчёт за {(days == 1 ? "сегодня" : $"{days} дн.")} (с {from:dd.MM.yyyy})\n");
        if (all.Count == 0) { sb.Append("журнал пуст\n"); return Finish(sb, own); }

        var basis = calls.Count > 0 ? calls : steps;
        int errs = basis.Count(e => !e.Ok);
        sb.Append($"Вызовов {basis.Count} (сессий {basis.Select(e => e.S("sid")).Distinct().Count()}), с ошибкой {errs} ({100.0 * errs / Math.Max(1, basis.Count):0.#} %)\n");
        var clients = calls.Select(e => e.S("client")).Where(c => c.Length > 0).Distinct().ToList();
        if (clients.Count > 0) sb.Append("Клиенты: ").Append(string.Join(", ", clients)).Append('\n');

        sb.Append("\nИнструменты:\n");
        foreach (var g in basis.GroupBy(e => e.S("tool")).OrderByDescending(g => g.Count()))
        {
            var ms = g.Select(e => e.Ms).Order().ToList();
            sb.Append($"  {g.Key,-9} {g.Count(),4}   p50 {ms[ms.Count / 2],5} мс   p95 {ms[Math.Min(ms.Count - 1, (int)(ms.Count * 0.95))],6} мс   ошибок {g.Count(e => !e.Ok)}\n");
        }

        var failed = steps.Where(e => !e.Ok).ToList();
        if (failed.Count > 0)
        {
            sb.Append("\nОшибки действий по приложению:\n");
            foreach (var g in failed.GroupBy(e => (App: e.S("app") is { Length: > 0 } a ? a : "?", Act: e.S("action"), Code: e.S("code")))
                         .OrderByDescending(g => g.Count()).Take(15))
                sb.Append($"  {g.Key.App,-22} {g.Key.Act,-10} {g.Key.Code,-22} ×{g.Count()}  {Format.Clip(g.Last().S("msg"), 90)}\n");
        }

        var slow = basis.Where(e => e.Ms > 3000).OrderByDescending(e => e.Ms).Take(8).ToList();
        if (slow.Count > 0)
        {
            sb.Append("\nМедленные вызовы (> 3 с):\n");
            foreach (var e in slow) sb.Append($"  {e.Ts.LocalDateTime:HH:mm:ss} {e.S("tool"),-8} {e.Ms,7} мс  {Format.Clip(ArgsOf(e), 110)}\n");
        }

        var recent = basis.Where(e => !e.Ok).TakeLast(12).ToList();
        if (recent.Count > 0)
        {
            sb.Append("\nПоследние ошибки:\n");
            foreach (var e in recent)
            {
                sb.Append($"  {e.Ts.LocalDateTime:dd.MM HH:mm:ss} {e.S("tool")} {e.S("action")} {e.S("app")} {e.S("target")} → {e.S("code")}: {Format.Clip(e.S("msg"), 160)}\n");
                if (ArgsOf(e) is { Length: > 2 } callArgs) sb.Append("      args: ").Append(Format.Clip(callArgs, 220)).Append('\n');
                if (e.S("ctx") is { Length: > 0 } ctx) sb.Append("      ctx:  ").Append(Format.Clip(ctx, 220)).Append('\n');
            }
        }
        if (turns || interference)
        {
            var entries = all.Select(e => new JournalEntry(e.Ts, e.J)).ToList();
            if (turns) sb.Append(JournalStats.Turns(entries));
            if (interference) sb.Append(JournalStats.Interference(entries));
        }
        sb.Append($"\nЖурнал: {Dir}\n");
        return Finish(sb, own);
    }

    static string ArgsOf(Entry e) => A.Get(e.J, "args") is { } a ? a.GetRawText() : "";

    static int Finish(StringBuilder sb, bool own)
    {
        Console.Out.Write(sb.ToString());
        if (own)
        {
            Console.Out.Write("\nEnter — закрыть");
            Console.In.ReadLine();
        }
        return 0;
    }

    // ---- uca log ---------------------------------------------------------------------------------------------------

    public static int RunLog(string[] args)
    {
        ConsoleWindow.Ensure();
        int back = int.TryParse(args.FirstOrDefault(), out var n) ? n : 30;
        Console.Title = "UCA — живой журнал";
        foreach (var e in Read(DateTime.Today).TakeLast(back)) Print(e);
        Console.Out.WriteLine("— жду новые события (Ctrl+C — выход) —");

        string? file = null;
        long pos = 0;
        while (true)
        {
            var today = Path.Combine(Dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl");
            if (today != file)
            {
                pos = file is null && File.Exists(today) ? new FileInfo(today).Length : 0;
                file = today;
            }
            if (File.Exists(file))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length > pos)
                {
                    fs.Position = pos;
                    using var r = new StreamReader(fs, Encoding.UTF8);
                    string? line;
                    while ((line = r.ReadLine()) is not null) if (Parse(line) is { } e) Print(e);
                    pos = fs.Length;
                }
            }
            Thread.Sleep(300);
        }
    }

    static void Print(Entry e)
    {
        var t = e.Ts.LocalDateTime.ToString("HH:mm:ss");
        var outcome = e.Ok ? $"ok {e.Ms} мс" : $"{e.S("code")}: {Format.Clip(e.S("msg"), 140)}";
        var what = e.S("action").Length > 0 ? e.S("action") : e.S("tool");
        var via = e.S("via").Length > 0 ? "via=" + e.S("via") : "";
        string line = e.Kind == "call"
            ? $"{t} {e.S("tool"),-8} {Format.Clip(ArgsOf(e), 110)}  → {outcome}"
            : $"{t}   · {what} {e.S("app")} {Format.Clip(e.S("target"), 60)} {via} → {outcome}";
        var old = Console.ForegroundColor;
        Console.ForegroundColor = !e.Ok ? ConsoleColor.Red : e.Kind == "call" ? ConsoleColor.Gray : ConsoleColor.DarkGray;
        Console.Out.WriteLine(line);
        Console.ForegroundColor = old;
    }

    // ---- uca journal scrub ---------------------------------------------------------------------------------------

    /// <summary>
    /// `uca journal scrub`: rewrites the journal files already on disk so that what older builds kept of typed text
    /// (up to 120 characters) becomes {len, sha8}, like new entries. Never run implicitly: the user asks for it.
    /// Today's file stays locked while the daemon runs (`uca stop` first to include it).
    /// </summary>
    public static int RunJournal(string[] args)
    {
        if (args.FirstOrDefault()?.ToLowerInvariant() != "scrub")
        {
            Console.Error.WriteLine("uca journal scrub");
            return 2;
        }
        bool own = ConsoleWindow.Ensure();
        var r = JournalRedact.ScrubDirectory(Dir);
        var sb = new StringBuilder();
        sb.Append($"журнал: файлов {r.Files}, переписано {r.ChangedFiles} (записей {r.ChangedLines})\n");
        if (r.Skipped.Count > 0)
            sb.Append($"пропущены (заняты, сначала uca stop): {string.Join(", ", r.Skipped)}\n");
        Finish(sb, own);
        return r.Skipped.Count > 0 ? 1 : 0;
    }

    /// <summary>Removes journal days older than the retention window (runs at daemon start).</summary>
    public static void Prune(int keepDays = 30)
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var f in Directory.EnumerateFiles(Dir, "*.jsonl"))
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day < DateTime.Today.AddDays(-keepDays))
                try { File.Delete(f); } catch (IOException) { }
    }
}

/// <summary>uca.exe is a GUI-subsystem app; CLI views either write to redirected output or open their own console.</summary>
static class ConsoleWindow
{
    [DllImport("kernel32.dll")] static extern bool AllocConsole();
    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern uint GetFileType(nint h);

    /// <returns>true when a new console window was created (caller may wait before closing it).</returns>
    public static bool Ensure()
    {
        var h = GetStdHandle(-11);
        if (h != 0 && h != -1 && GetFileType(h) != 0)
        {
            Console.OutputEncoding = Encoding.UTF8;
            return false; // output is redirected (pipe/file) or we already have a console
        }
        AllocConsole();
        Console.OutputEncoding = Encoding.UTF8;
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        Console.SetIn(new StreamReader(Console.OpenStandardInput()));
        return true;
    }
}
