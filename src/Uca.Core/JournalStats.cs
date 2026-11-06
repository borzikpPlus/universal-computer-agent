using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Uca.Core;

/// <summary>One journal line as `uca report` reads it.</summary>
public sealed record JournalEntry(DateTimeOffset Ts, JsonElement J)
{
    public string Kind => Str("kind") ?? "step";
    public string? Str(string n) => J.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public double? Num(string n) => J.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    /// <summary>true, or a count above 0.</summary>
    public bool Flag(string n) => J.TryGetProperty(n, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.Number && v.GetDouble() > 0);
    public bool Ok => !(J.TryGetProperty("ok", out var v) && v.ValueKind == JsonValueKind.False);

    public static JournalEntry? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var j = JsonDocument.Parse(line).RootElement.Clone();
            return j.ValueKind == JsonValueKind.Object && j.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.String
                   && DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? new(t, j) : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// `uca report --turns` (what the agent pays: tokens per call, images, the observe right after an act/wait/error that
/// the results should have made unneeded, the model's think time) and `--interference` (what the user feels: bursts
/// per active hour, input holds, tiers, activation paths, taskbar flashes, focus steals held, lost input, launches,
/// hook latency, GC pauses). Pure: counts and percentiles only, never an argument's text.
/// </summary>
public static class JournalStats
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const double MaxThinkMs = 300_000;

    /// <summary>Nearest-rank percentile of an ascending list (0 when empty).</summary>
    public static double Pct(IReadOnlyList<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p / 100 * sorted.Count) - 1, 0, sorted.Count - 1)];

    static List<double> Sorted(IEnumerable<double?> xs) => [.. xs.Where(x => x is not null).Select(x => x!.Value).Order()];

    static string N(double x) => x >= 100 || x == Math.Floor(x) ? x.ToString("0", Inv) : x.ToString("0.#", Inv);

    static string Rate(int hit, int of) => of == 0 ? "—" : $"{100.0 * hit / of:0} % ({hit}/{of})";

    public static string Turns(IReadOnlyList<JournalEntry> all)
    {
        var calls = all.Where(e => e.Kind == "call").OrderBy(e => e.Ts).ToList();
        var sb = new StringBuilder("\nХод агента (--turns):\n");
        if (calls.Count == 0) return sb.Append("  нет вызовов\n").ToString();

        // Lines from before the token ledger carry no counts: left out, not counted as free.
        double? Tok(JournalEntry e) => e.Num("out_tok") is null && e.Num("img_tok") is null ? null : (e.Num("out_tok") ?? 0) + (e.Num("img_tok") ?? 0);
        var metered = calls.Where(e => Tok(e) is not null).ToList();
        sb.Append("  токенов на вызов:\n");
        foreach (var g in metered.GroupBy(e => e.Str("tool") ?? "?").OrderByDescending(g => g.Count()))
        {
            var t = Sorted(g.Select(Tok));
            sb.Append($"    {g.Key,-9} p50 {N(Pct(t, 50)),6}  p95 {N(Pct(t, 95)),6}  (n={g.Count()})\n");
        }
        var byApp = metered.Where(e => e.Str("app") is { Length: > 0 }).GroupBy(e => e.Str("app")!).OrderByDescending(g => g.Count()).Take(8).ToList();
        if (byApp.Count > 0)
        {
            sb.Append("  по приложению:\n");
            foreach (var g in byApp)
            {
                var t = Sorted(g.Select(Tok));
                sb.Append($"    {g.Key,-14} p50 {N(Pct(t, 50)),6}  p95 {N(Pct(t, 95)),6}  (n={g.Count()})\n");
            }
        }
        var sessions = calls.GroupBy(e => e.Str("sid") ?? "").ToList();
        int images = (int)calls.Sum(e => e.Num("images") ?? 0);
        sb.Append($"  картинок на сессию: {N((double)images / sessions.Count)} (всего {images}, сессий {sessions.Count})\n");

        // What came next in the same session: an observe right after an act/wait/error is the one the result should
        // have spared; a capture right after an observe read what observe could not.
        int actN = 0, actObs = 0, waitN = 0, waitObs = 0, errN = 0, errObs = 0, capN = 0, capAfterObs = 0;
        foreach (var s in sessions)
        {
            var list = s.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var tool = list[i].Str("tool");
                bool nextObserve = i + 1 < list.Count && list[i + 1].Str("tool") == "observe";
                if (!list[i].Ok) { errN++; if (nextObserve) errObs++; }
                else if (tool is "act" or "run") { actN++; if (nextObserve) actObs++; }
                else if (tool == "wait") { waitN++; if (nextObserve) waitObs++; }
                if (tool == "capture") { capN++; if (i > 0 && list[i - 1].Str("tool") == "observe") capAfterObs++; }
            }
        }
        sb.Append($"  observe сразу после act/run: {Rate(actObs, actN)}; после wait: {Rate(waitObs, waitN)}; после ошибки: {Rate(errObs, errN)}\n");
        sb.Append($"  capture сразу после observe: {Rate(capAfterObs, capN)}\n");
        // Over 5 minutes is the user away between tasks, not the model thinking.
        var gaps = Sorted(calls.Select(e => e.Num("gap_ms")).Where(g => g is > 0 and <= MaxThinkMs));
        if (gaps.Count > 0)
            sb.Append($"  пауза модели между вызовами: p50 {N(Pct(gaps, 50) / 1000)} с, p90 {N(Pct(gaps, 90) / 1000)} с (n={gaps.Count})\n");
        return sb.ToString();
    }

    public static string Interference(IReadOnlyList<JournalEntry> all)
    {
        var steps = all.Where(e => e.Kind == "step").ToList();
        var sb = new StringBuilder("\nПомехи пользователю (--interference):\n");
        var burstSteps = steps.Where(e => e.Num("bursts") > 0).ToList();
        int bursts = (int)burstSteps.Sum(e => e.Num("bursts") ?? 0);
        // Per hour UCA was in use (an hour with any call), not per hour of the journal: idle nights would dilute it.
        int hours = all.Where(e => e.Kind is "call" or "step").Select(e => e.Ts.ToUniversalTime().ToString("yyyyMMddHH", Inv)).Distinct().Count();
        sb.Append($"  всплесков {bursts}, в час работы {N(hours == 0 ? 0 : (double)bursts / hours)} (часов {hours})\n");
        if (burstSteps.Count > 0)
        {
            var hold = Sorted(burstSteps.Select(e => e.Num("hold_ms")));
            var wait = Sorted(burstSteps.Select(e => e.Num("idle_wait_ms")));
            sb.Append($"  удержание ввода: p50 {N(Pct(hold, 50))} мс, p95 {N(Pct(hold, 95))} мс; ожидание простоя p95 {N(Pct(wait, 95))} мс\n");
            sb.Append("  уровни: ").Append(Mix(burstSteps, "tier")).Append("; активация: ").Append(Mix(burstSteps, "act_path")).Append('\n');
            var back = Sorted(burstSteps.Select(e => e.Num("giveback_ms")));
            int backFailed = burstSteps.Count(e => e.J.TryGetProperty("giveback_ok", out var v) && v.ValueKind == JsonValueKind.False);
            sb.Append($"  возврат фокуса: p50 {N(Pct(back, 50))} мс, p95 {N(Pct(back, 95))} мс, не удался {backFailed}\n");
            // Lines from before flash_ours (2026-11-06) cannot tell whose flash it was: counted apart, not as UCA's.
            int flashSteps = burstSteps.Count(e => e.Flag("flash_seen")), ours = burstSteps.Count(e => e.Flag("flash_ours"));
            int unknown = burstSteps.Count(e => e.Flag("flash_seen") && !e.J.TryGetProperty("flash_ours", out _));
            sb.Append($"  вспышек панели задач {flashSteps} (из них окон, с которыми работал UCA, {ours}{(unknown > 0 ? $"; без разбора {unknown}" : "")}), " +
                      $"подмен буфера обмена {burstSteps.Count(e => e.Flag("clipboard_swap"))}\n");
            sb.Append($"  потеряно: клавиш {N(burstSteps.Sum(e => e.Num("dropped_keys") ?? 0))}, мыши {N(burstSteps.Sum(e => e.Num("dropped_mouse") ?? 0))}, " +
                      $"переполнений {N(burstSteps.Sum(e => e.Num("overflow") ?? 0))}\n");
        }
        // P0.T3b: what calls made with the user idle changed on the screen by themselves.
        var callsAll = all.Where(e => e.Kind == "call").ToList();
        sb.Append($"  в вызовах без пользователя: смен активного окна {N(callsAll.Sum(e => e.Num("fg_changes") ?? 0))}, " +
                  $"окон поверх всех {N(callsAll.Sum(e => e.Num("topmost_shown") ?? 0))}, курсор сдвинут {callsAll.Count(e => e.Flag("cursor_moved"))}\n");
        int days = all.Select(e => e.Ts.LocalDateTime.Date).Distinct().Count();
        int peeks = steps.Count(e => e.Flag("peek"));
        sb.Append($"  подглядываний {peeks}, в день {N(days == 0 ? 0 : (double)peeks / days)}\n");
        var guard = all.Where(e => e.Kind == "focus_guard").ToList();
        sb.Append($"  перехватов фокуса удержано {guard.Count}, фокус возвращён {guard.Count(e => e.Flag("back"))}; " +
                  $"борьба за фокус {N(all.Where(e => e.Kind == "focus_fight").Sum(e => e.Num("n") ?? 0))} " +
                  $"(переключились сами за {UserFocusTracker.FightMs / 1000} с после возврата)\n");
        var launches = all.Where(e => e.Kind == "launch").ToList();
        if (launches.Count > 0)
        {
            var ms = Sorted(launches.Select(e => e.Num("ms")));
            sb.Append($"  запусков {launches.Count}: забрали фокус {launches.Count(e => e.Flag("tookFocus"))}, впереди {launches.Count(e => e.Flag("front"))}, " +
                      $"p50 {N(Pct(ms, 50))} мс\n");
        }
        // The hook callback's own time in every window that had input; end to end only where a fixture measured it.
        List<double> HookP99(string m) => Sorted(all.Where(e => e.Kind == "hook_lat" && e.Num(m + "_n") > 0).Select(e => e.Num(m + "_p99_us")));
        var gc = Sorted(all.Where(e => e.Kind == "res").Select(e => e.Num("gc_pause_max_us")));
        foreach (var (m, what) in new[] { ("cb", "колбэк"), ("own", "своя часть колбэка (без чужих хуков после UCA)"), ("e2e", "сквозная") })
            if (HookP99(m) is { Count: > 0 } hook)
                sb.Append($"  хук, {what} p99: медиана окон {N(Pct(hook, 50))} мкс, худшее {N(hook[^1])} мкс (окон {hook.Count})\n");
        if (gc.Count > 0) sb.Append($"  пауза GC max {N(gc[^1])} мкс\n");
        return sb.ToString();
    }

    static string Mix(IEnumerable<JournalEntry> es, string key) =>
        string.Join(", ", es.GroupBy(e => e.Str(key) ?? "?").OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
}
