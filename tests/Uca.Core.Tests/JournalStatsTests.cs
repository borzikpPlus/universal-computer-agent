using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>`uca report --turns / --interference` over synthetic journal lines: counts and percentiles, never args.</summary>
public class JournalStatsTests
{
    static int _sec;

    /// <summary>A journal line one second after the previous one (fields as JSON members, without braces).</summary>
    static JournalEntry L(string fields, string hour = "10")
    {
        var ts = $"2026-11-06T{hour}:00:{_sec++ % 60:00}+01:00";
        return JournalEntry.Parse("{" + fields + $",\"ts\":\"{ts}\"}}")!;
    }

    static JournalEntry Call(string sid, string tool, int tok = 100, bool ok = true, string extra = "") =>
        L($"\"kind\":\"call\",\"sid\":\"{sid}\",\"tool\":\"{tool}\",\"out_tok\":{tok},\"ok\":{(ok ? "true" : "false")}{extra}");

    [Fact]
    public void PercentileIsNearestRank()
    {
        double[] xs = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        Assert.Equal(5, JournalStats.Pct(xs, 50));
        Assert.Equal(10, JournalStats.Pct(xs, 95));
        Assert.Equal(1, JournalStats.Pct(xs, 0));
        Assert.Equal(0, JournalStats.Pct([], 50));
    }

    [Fact]
    public void ParseNeedsAnObjectWithATimestamp()
    {
        Assert.Null(JournalEntry.Parse("not json"));
        Assert.Null(JournalEntry.Parse("""{"kind":"call"}"""));
        Assert.Null(JournalEntry.Parse("[1]"));
        Assert.Equal("step", JournalEntry.Parse("""{"ts":"2026-11-06T10:00:00+01:00"}""")!.Kind);
    }

    [Fact]
    public void TokensPerToolAtP50AndP95()
    {
        var all = new[] { 100, 200, 300, 400, 5000 }.Select(t => Call("s", "observe", t)).Append(Call("s", "act", 50)).ToList();
        var r = JournalStats.Turns(all);
        Assert.Contains("observe   p50    300  p95   5000  (n=5)", r);
        Assert.Contains("act       p50     50  p95     50  (n=1)", r);
    }

    [Fact]
    public void ImageTokensCountAndImagesPerSession()
    {
        var all = new List<JournalEntry>
        {
            Call("a", "capture", 10, extra: ",\"img_tok\":990,\"images\":1"),
            Call("b", "observe", 10),
        };
        var r = JournalStats.Turns(all);
        Assert.Contains("capture   p50   1000", r);
        Assert.Contains("картинок на сессию: 0.5 (всего 1, сессий 2)", r);
    }

    [Fact]
    public void TokensByApp()
    {
        var all = new List<JournalEntry> { Call("s", "observe", 400, extra: ",\"app\":\"telegram\""), Call("s", "observe", 10) };
        Assert.Contains("telegram       p50    400", JournalStats.Turns(all));
    }

    [Fact]
    public void ObserveAfterActCountsOnlyInTheSameSession()
    {
        var all = new List<JournalEntry>
        {
            Call("a", "act"), Call("b", "observe"), // b's observe is not a's follow-up
            Call("a", "act"), Call("a", "observe"),
            Call("a", "run"), Call("a", "act"),
        };
        Assert.Contains("observe сразу после act/run: 25 % (1/4)", JournalStats.Turns(all)); // 2/4 if b's counted
    }

    [Fact]
    public void ObserveAfterWaitAndAfterAnError()
    {
        var all = new List<JournalEntry>
        {
            Call("a", "wait"), Call("a", "observe"),
            Call("a", "wait"), Call("a", "act"),
            Call("a", "act", ok: false), Call("a", "observe"),
        };
        var r = JournalStats.Turns(all);
        Assert.Contains("после wait: 50 % (1/2)", r);
        Assert.Contains("после ошибки: 100 % (1/1)", r);
    }

    [Fact]
    public void CaptureRightAfterObserve()
    {
        var all = new List<JournalEntry> { Call("a", "observe"), Call("a", "capture"), Call("a", "capture") };
        Assert.Contains("capture сразу после observe: 50 % (1/2)", JournalStats.Turns(all));
    }

    [Fact]
    public void ThinkGapP50AndP90InSeconds()
    {
        var all = new[] { 1000, 2000, 3000, 4000, 20000, 3_600_000 }.Select(g => Call("a", "act", extra: $",\"gap_ms\":{g}")).ToList();
        // The hour away is the user between tasks, not the model thinking.
        Assert.Contains("пауза модели между вызовами: p50 3 с, p90 20 с (n=5)", JournalStats.Turns(all));
        // Lines from before the token ledger are left out of the token percentiles.
        var old = JournalEntry.Parse("""{"kind":"call","sid":"a","tool":"act","ts":"2026-11-06T10:00:00+01:00"}""")!;
        Assert.Contains("act       p50    100  p95    100  (n=6)", JournalStats.Turns([.. all, old]));
    }

    static JournalEntry Burst(int hold, string tier, string path, string hour = "10", string extra = "") =>
        L($"\"kind\":\"step\",\"tool\":\"act\",\"bursts\":1,\"hold_ms\":{hold},\"idle_wait_ms\":0,\"tier\":\"{tier}\",\"act_path\":\"{path}\"," +
          $"\"giveback_ms\":300,\"giveback_ok\":true,\"flash_seen\":0,\"dropped_keys\":0,\"dropped_mouse\":0,\"overflow\":0{extra}", hour);

    [Fact]
    public void BurstsPerActiveHourAndHolds()
    {
        var all = new List<JournalEntry>
        {
            Burst(400, "keys", "plain", "10"), Burst(500, "keys", "plain", "10"), Burst(600, "front", "alt", "12"),
            Call("a", "observe"), // hour 10 again: two active hours in all
        };
        var r = JournalStats.Interference(all);
        Assert.Contains("всплесков 3, в час работы 1.5 (часов 2)", r);
        Assert.Contains("удержание ввода: p50 500 мс, p95 600 мс", r);
        Assert.Contains("уровни: keys 2, front 1; активация: plain 2, alt 1", r);
    }

    [Fact]
    public void FlashesLostInputGuardsAndLaunches()
    {
        var all = new List<JournalEntry>
        {
            Burst(400, "keys", "alt", extra: ",\"clipboard_swap\":true".Replace("\"flash_seen\":0", "")),
            L("\"kind\":\"step\",\"bursts\":1,\"hold_ms\":1,\"flash_seen\":1,\"dropped_keys\":2,\"giveback_ok\":false"),
            L("\"kind\":\"step\",\"bursts\":1,\"hold_ms\":1,\"flash_seen\":2,\"flash_ours\":1"),
            L("\"kind\":\"step\",\"bursts\":1,\"hold_ms\":1,\"flash_seen\":1,\"flash_ours\":0"),
            L("\"kind\":\"focus_guard\",\"app\":\"x\",\"back\":true"),
            L("\"kind\":\"focus_guard\",\"app\":\"x\",\"back\":false"),
            L("\"kind\":\"launch\",\"app\":\"notepad\",\"ms\":900,\"tookFocus\":true,\"front\":false"),
            L("\"kind\":\"hook_lat\",\"cb_n\":10,\"cb_p99_us\":800,\"e2e_n\":0,\"e2e_p99_us\":0,\"own_n\":10,\"own_p99_us\":100"),
            L("\"kind\":\"hook_lat\",\"cb_n\":5,\"cb_p99_us\":4000"),
            L("\"kind\":\"hook_lat\",\"cb_n\":0,\"cb_p99_us\":0"), // a window without input
            L("\"kind\":\"res\",\"gc_pause_max_us\":1200"),
        };
        var r = JournalStats.Interference(all);
        Assert.Contains("вспышек панели задач 3 (из них окон, с которыми работал UCA, 1; без разбора 1), подмен буфера обмена 1", r);
        Assert.Contains("потеряно: клавиш 2", r);
        Assert.Contains("не удался 1", r);
        Assert.Contains("перехватов фокуса удержано 2, фокус возвращён 1", r);
        Assert.Contains("запусков 1: забрали фокус 1, впереди 0, p50 900 мс", r);
        Assert.Contains("хук, колбэк p99: медиана окон 800 мкс, худшее 4000 мкс (окон 2)", r);
        Assert.Contains("хук, своя часть колбэка (без чужих хуков после UCA) p99: медиана окон 100 мкс, худшее 100 мкс (окон 1)", r);
        Assert.DoesNotContain("сквозная", r); // no fixture measured it
        Assert.Contains("пауза GC max 1200 мкс", r);
    }

    [Fact]
    public void NeverPrintsArgumentText()
    {
        var all = new List<JournalEntry>
        {
            Call("a", "act", extra: ",\"args\":{\"action\":\"type\",\"text\":\"секретный текст\"},\"msg\":\"текст ошибки\",\"target\":\"w5.e3 edit 'Имя'\""),
            L("\"kind\":\"step\",\"tool\":\"act\",\"bursts\":1,\"hold_ms\":5,\"target\":\"w5.e3 edit 'Имя'\",\"msg\":\"текст ошибки\""),
        };
        var text = JournalStats.Turns(all) + JournalStats.Interference(all);
        foreach (var leak in new[] { "секрет", "текст ошибки", "Имя" }) Assert.DoesNotContain(leak, text);
    }

    [Fact]
    public void EmptyJournalSaysSo()
    {
        Assert.Contains("нет вызовов", JournalStats.Turns([]));
        Assert.Contains("всплесков 0, в час работы 0 (часов 0)", JournalStats.Interference([]));
    }
}
