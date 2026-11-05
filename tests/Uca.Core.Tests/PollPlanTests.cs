using Uca.Core;

namespace Uca.Core.Tests;

public class AppClassTests
{
    [Theory]
    [InlineData("Telegram", "Qt51517QWindowIcon", AppClass.Qt)]
    [InlineData("Telegram", "Qt5152QWindowIcon", AppClass.Qt)]
    [InlineData("obs64", "Qt662QWindowIcon", AppClass.Qt)]
    [InlineData("qbittorrent", "Qt5QWindowIcon", AppClass.Qt)]
    [InlineData("vlc", "Qt5QWindowToolSaveBits", AppClass.Qt)]
    [InlineData("chrome", "Chrome_WidgetWin_1", AppClass.Chromium)]
    [InlineData("msedge", "Chrome_WidgetWin_1", AppClass.Chromium)]
    [InlineData("brave.exe", "Chrome_WidgetWin_1", AppClass.Chromium)]
    [InlineData(null, "Chrome_WidgetWin_1", AppClass.Chromium)]
    [InlineData("Code", "Chrome_WidgetWin_1", AppClass.Electron)]
    [InlineData("Discord", "Chrome_WidgetWin_1", AppClass.Electron)]
    [InlineData("Spotify", "Chrome_WidgetWin_0", AppClass.Electron)]
    [InlineData("firefox", "MozillaWindowClass", AppClass.Firefox)]
    [InlineData("thunderbird", "MozillaWindowClass", AppClass.Firefox)]
    [InlineData("firefox", "MozillaDialogClass", AppClass.Firefox)]
    [InlineData("ApplicationFrameHost", "ApplicationFrameWindow", AppClass.Xaml)]
    [InlineData("CalculatorApp", "Windows.UI.Core.CoreWindow", AppClass.Xaml)]
    [InlineData("WinUIGallery", "WinUIDesktopWin32WindowClass", AppClass.Xaml)]
    [InlineData("devenv", "HwndWrapper[DefaultDomain;;1b2c]", AppClass.Wpf)]
    [InlineData("KeePass", "WindowsForms10.Window.8.app.0.141b42a_r6_ad1", AppClass.WinForms)]
    [InlineData("idea64", "SunAwtFrame", AppClass.Java)]
    [InlineData("conhost", "ConsoleWindowClass", AppClass.Console)]
    [InlineData("WindowsTerminal", "CASCADIA_HOSTING_WINDOW_CLASS", AppClass.Console)]
    [InlineData("explorer", "CabinetWClass", AppClass.Win32)]
    [InlineData("notepad", "Notepad", AppClass.Win32)]
    [InlineData("rundll32", "#32770", AppClass.Win32)]
    [InlineData("WINWORD", "OpusApp", AppClass.Win32)]
    [InlineData(null, null, AppClass.Win32)]
    [InlineData("x", "", AppClass.Win32)]
    public void FingerprintsByClassAndProcess(string? process, string? cls, AppClass expected) =>
        Assert.Equal(expected, AppClasses.Classify(process, cls));

    [Fact]
    public void QtClassMatchingIsCaseSensitiveLikeWin32ClassNames() =>
        Assert.Equal(AppClass.Win32, AppClasses.Classify("x", "qt5QWindowIcon"));

    [Theory]
    [InlineData(AppClass.Chromium, true)]
    [InlineData(AppClass.Electron, true)]
    [InlineData(AppClass.Firefox, true)]
    [InlineData(AppClass.Qt, false)] // C6: poll-only
    [InlineData(AppClass.Xaml, false)]
    [InlineData(AppClass.Win32, false)]
    public void OnlyChromiumAndGeckoRaiseElementSignals(AppClass c, bool signals) => Assert.Equal(signals, AppClasses.HasElementSignals(c));

    [Fact]
    public void EveryClassHasASettingsKeyThatParsesBack()
    {
        foreach (var c in Enum.GetValues<AppClass>())
            Assert.Equal(c, Enum.Parse<AppClass>(AppClasses.Key(c), ignoreCase: true));
    }
}

public class PollSettingsTests
{
    [Fact]
    public void DefaultsAreTwentyPercentAndTenForQt()
    {
        var d = PollSettings.Defaults;
        Assert.Equal(0.20, d.DutyFor(AppClass.Chromium));
        Assert.Equal(0.20, d.DutyFor(AppClass.Win32));
        Assert.Equal(0.10, d.DutyFor(AppClass.Qt)); // the user's choice, 2026-11-05
    }

    [Fact]
    public void FileOverridesPerClassAndDefault()
    {
        var s = PollSettings.Parse("""{"duty":{"default":0.15,"qt":0.05,"Electron":0.3}}""");
        Assert.Equal(0.15, s.DutyFor(AppClass.Win32));
        Assert.Equal(0.05, s.DutyFor(AppClass.Qt));
        Assert.Equal(0.30, s.DutyFor(AppClass.Electron));
    }

    [Theory]
    [InlineData("""{"duty":{"qt":0.9}}""")]      // above the 50% ceiling
    [InlineData("""{"duty":{"qt":0}}""")]        // zero would stop polling, and divide by zero
    [InlineData("""{"duty":{"qt":-1}}""")]
    [InlineData("""{"duty":{"qt":"5%"}}""")]
    [InlineData("""{"duty":{"tg":0.3}}""")]      // unknown class
    [InlineData("""{"duty":{"7":0.3}}""")]       // a number is no class name
    [InlineData("""{"duty":5}""")]
    [InlineData("""{}""")]
    public void BadEntriesKeepTheDefaults(string json)
    {
        var s = PollSettings.Parse(json);
        Assert.Equal(0.10, s.DutyFor(AppClass.Qt));
        Assert.Equal(0.20, s.DutyFor(AppClass.Win32));
    }

    [Fact]
    public void MissingOrBrokenFileMeansDefaults()
    {
        Assert.Same(PollSettings.Defaults, PollSettings.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "poll.json")));
        var f = Path.GetTempFileName();
        try
        {
            File.WriteAllText(f, "{not json");
            Assert.Same(PollSettings.Defaults, PollSettings.Load(f));
        }
        finally { File.Delete(f); }
    }
}

public class UiaBudgetTests
{
    long _now = 1_000_000;
    UiaBudget Budget() => new(() => _now);

    [Fact]
    public void RestedProcessAllowsAShortBurst()
    {
        var b = Budget();
        Assert.Equal(0, b.DelayMs(42)); // never seen
        b.Charge(42, AppClass.Qt, 300);
        Assert.Equal(0, b.DelayMs(42)); // 600 - 300 >= 0
        b.Charge(42, AppClass.Qt, 300);
        Assert.Equal(0, b.DelayMs(42));
        b.Charge(42, AppClass.Qt, 300);
        Assert.Equal(3000, b.DelayMs(42)); // 300 ms of debt at 10% takes 3 s to repay
    }

    [Fact]
    public void DebtIsRepaidAtTheDutyCapAndTheBurstIsCapped()
    {
        var b = Budget();
        b.Charge(7, AppClass.Win32, 1600); // level -1000 at 20%
        Assert.Equal(5000, b.DelayMs(7));
        _now += 2000;
        Assert.Equal(3000, b.DelayMs(7));
        _now += 3_600_000; // a long rest fills only up to the burst
        b.Charge(7, AppClass.Win32, (long)UiaBudget.BurstMs + 100);
        Assert.Equal(500, b.DelayMs(7));
    }

    [Fact]
    public void UrgentWorkSpendsTheBurstButLeavesNoDebt()
    {
        var b = Budget();
        b.Charge(9, AppClass.Qt, 4000, urgent: true); // a 4 s observe of Telegram
        Assert.Equal(0, b.DelayMs(9));                // the wait after it checks at once
        Assert.Equal(4000, b.SpentMs(9));
        b.Charge(9, AppClass.Qt, 300);                // that check
        Assert.Equal(3000, b.DelayMs(9));             // then the usual 10% pace
        b.Charge(9, AppClass.Qt, 1000, urgent: true); // urgent work never adds to a wait's debt
        Assert.Equal(3000, b.DelayMs(9));
    }

    [Fact]
    public void ProcessesHaveSeparateBuckets()
    {
        var b = Budget();
        b.Charge(1, AppClass.Qt, 5000);
        Assert.True(b.DelayMs(1) > 0);
        Assert.Equal(0, b.DelayMs(2));
        Assert.Equal(5000, b.SpentMs(1));
        Assert.Equal(0, b.SpentMs(2));
    }

    [Fact]
    public void SettingsFileCapApplies()
    {
        var b = Budget();
        b.Settings = PollSettings.Parse("""{"duty":{"qt":0.05}}""");
        b.Charge(3, AppClass.Qt, 700);
        Assert.Equal(2000, b.DelayMs(3)); // 100 ms of debt at 5%
    }

    [Fact]
    public void PidZeroAndNegativeCostsAreIgnored()
    {
        var b = Budget();
        b.Charge(0, AppClass.Qt, 10_000);
        b.Charge(5, AppClass.Qt, -10_000);
        Assert.Equal(0, b.DelayMs(0));
        Assert.Equal(0, b.SpentMs(5));
    }
}

public class PollPlanTests
{
    [Theory]
    [InlineData(0, 40)]
    [InlineData(999, 40)]
    [InlineData(1000, 120)]
    [InlineData(14_999, 120)]
    [InlineData(15_000, 500)]
    [InlineData(299_000, 500)]
    public void IntervalsSlowDownInLongWaits(long elapsed, int expected) => Assert.Equal(expected, PollPlan.IntervalMs(elapsed));

    [Fact]
    public void BudgetDelayPassesThrough() => Assert.Equal(1234, PollPlan.DelayMs(1234, now: 100, lastCheck: 100, lastKeyInApp: null));

    [Fact]
    public void TypingInTheAppDefersUntilTwoSecondsOfQuiet()
    {
        Assert.Equal(1500, PollPlan.DelayMs(0, now: 10_000, lastCheck: 9_900, lastKeyInApp: 9_500));
        Assert.Equal(0, PollPlan.DelayMs(0, now: 10_000, lastCheck: 9_900, lastKeyInApp: 7_000)); // typed 3 s ago
        Assert.Equal(4000, PollPlan.DelayMs(4000, now: 10_000, lastCheck: 9_900, lastKeyInApp: 9_500)); // budget is longer
    }

    [Fact]
    public void NeitherBudgetNorTypingBlindsAWaitBeyondTheFloor()
    {
        Assert.Equal(10_000, PollPlan.DelayMs(60_000, now: 5_000, lastCheck: 5_000, lastKeyInApp: null));
        Assert.Equal(2_000, PollPlan.DelayMs(60_000, now: 13_000, lastCheck: 5_000, lastKeyInApp: 12_999));
        Assert.Equal(0, PollPlan.DelayMs(60_000, now: 16_000, lastCheck: 5_000, lastKeyInApp: 15_999)); // overdue
    }

    /// <summary>
    /// The host's wait loop on a fake clock: check (charged to the shared bucket), wait the poll interval, then wait
    /// PollPlan.DelayMs until it says go. Returns the UIA time spent and each waiter's check times.
    /// </summary>
    static (long Spent, List<long>[] Checks) Simulate(int waiters, double duty, long costMs, long durationMs, long[]? keyTicks = null)
    {
        long now = 0;
        var budget = new UiaBudget(() => now) { Settings = new PollSettings { Duty = new Dictionary<AppClass, double> { [AppClass.Qt] = duty } } };
        const long pid = 4242;
        var checks = Enumerable.Range(0, waiters).Select(_ => new List<long>()).ToArray();
        // (time, waiter, isCheck): plan events compute the delay after the poll interval, like the host after its await.
        var queue = new PriorityQueue<(int W, bool Check), (long T, int Seq)>();
        int seq = 0;
        for (int w = 0; w < waiters; w++) queue.Enqueue((w, true), (w * 7, seq++)); // waits start a few ms apart
        while (queue.TryDequeue(out var ev, out var at))
        {
            now = at.T;
            if (now > durationMs) break;
            var list = checks[ev.W];
            if (ev.Check)
            {
                list.Add(now);
                budget.Charge(pid, AppClass.Qt, costMs);
                queue.Enqueue((ev.W, false), (now + PollPlan.IntervalMs(now - list[0]), seq++));
            }
            else
            {
                long? key = keyTicks?.Where(k => k <= now).DefaultIfEmpty(long.MinValue).Max() is long k && k != long.MinValue ? k : null;
                long d = PollPlan.DelayMs(budget.DelayMs(pid), now, list[^1], key);
                queue.Enqueue((ev.W, d == 0), (now + d, seq++)); // after a pause the plan is asked again
            }
        }
        return (budget.SpentMs(pid), checks);
    }

    static long MaxGap(List<long> checks) => checks.Zip(checks.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max();

    [Theory]
    [InlineData(0.20)]
    [InlineData(0.10)]
    [InlineData(0.05)]
    public void OneTelegramWaitStaysWithinItsDuty(double duty)
    {
        const long five = 300_000, cost = 300; // a 5-minute wait, a Telegram search each check
        var (spent, checks) = Simulate(1, duty, cost, five);
        Assert.True(spent <= duty * five + UiaBudget.BurstMs + cost, $"spent {spent} ms at {duty:P0}");
        Assert.True(spent >= duty * five * 0.9, $"spent {spent} ms: the budget should be used, not wasted");
        Assert.True(MaxGap(checks[0]) <= PollPlan.FloorMs + 500);
    }

    [Fact]
    public void TwoConcurrentWaitersShareOneBudget()
    {
        const long five = 300_000, cost = 300;
        var (spent, checks) = Simulate(2, 0.10, cost, five);
        // Together, not each: two waits on Telegram cost what one did.
        Assert.True(spent <= 0.10 * five + UiaBudget.BurstMs + 2 * cost, $"spent {spent} ms");
        Assert.All(checks, c => Assert.True(MaxGap(c) <= PollPlan.FloorMs + 500, $"gap {MaxGap(c)} ms"));
        Assert.True(Math.Abs(checks[0].Count - checks[1].Count) <= 2, $"{checks[0].Count} vs {checks[1].Count}: both make progress");
    }

    [Fact]
    public void ManyWaitersFallBackToTheFloorAndNoMore()
    {
        // At 5% and 300 ms, four waiters would each wait 24 s: the 10 s floor keeps every one of them alive.
        var (spent, checks) = Simulate(4, 0.05, 300, 300_000);
        Assert.All(checks, c => Assert.True(MaxGap(c) <= PollPlan.FloorMs + 500, $"gap {MaxGap(c)} ms"));
        Assert.True(spent <= 4 * 300 * (300_000 / PollPlan.FloorMs + 2) + UiaBudget.BurstMs, $"spent {spent} ms");
    }

    [Fact]
    public void CheapChecksAreNotSlowedDown()
    {
        var (_, checks) = Simulate(1, 0.20, 5, 20_000);
        // 5 ms checks (a Chromium search) never drain the bucket: the poll interval alone sets the pace.
        Assert.True(MaxGap(checks[0]) <= 500 + 1, $"gap {MaxGap(checks[0])}");
    }

    [Fact]
    public void ChecksPauseWhileTheUserTypesInTheApp()
    {
        // Keystrokes every 300 ms from 20 s to 26 s: no check until 2 s after the last one.
        var keys = Enumerable.Range(0, 21).Select(i => 20_000L + i * 300).ToArray();
        var (_, checks) = Simulate(1, 0.20, 5, 40_000, keys);
        Assert.DoesNotContain(checks[0], t => t > 20_000 && t < 28_000);
        Assert.Contains(checks[0], t => t >= 28_000 && t < 29_000);
    }
}

public class RegexLiteralTests
{
    [Theory]
    [InlineData("Saved", "Saved")]
    [InlineData("^Saved$", "Saved")]
    [InlineData(@"\d+ new messages?", " new message")]
    [InlineData("colou?r", "colo")]
    [InlineData("ab*c", null)]           // "a" and "c": too short
    [InlineData("abc*de", "ab")]
    [InlineData("abc+de", "abc")]
    [InlineData("hello{2}x", "hello")]
    [InlineData("hello{0,2}x", "hell")]
    [InlineData("a{,2}bc", "a{,2}bc")]  // no quantifier: a literal brace in .NET
    [InlineData(@"Re: \[urgent\] report", "Re: [urgent] report")]
    [InlineData(@"price \$5\.00", "price $5.00")]
    [InlineData("(Hello|Hi) there", " there")]
    [InlineData("(?:new )?message from Anna", "message from Anna")]
    [InlineData("foo|barbaz", null)]       // alternation: no literal is required
    [InlineData("[abc]def[ghi]", "def")]
    [InlineData("[]x]yz", "yz")]
    [InlineData("[a-z-[aeiou]]consonant", "consonant")]
    [InlineData(@"\bInvoice\b", "Invoice")]
    [InlineData(@"\p{Lu}pper", "pper")]
    [InlineData(@"\x41BC", "BC")]
    [InlineData(@"\" + "u0041BC", "BC")]
    [InlineData(@"(?<n>\w+) wrote", " wrote")]
    [InlineData(@"(a)\1bb", "bb")]
    [InlineData("Привет.*мир", "Привет")]
    [InlineData("a+?bc", "bc")]
    [InlineData("x.y", null)]
    [InlineData(".*", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void LongestRequiredLiteral(string? pattern, string? expected) => Assert.Equal(expected, RegexLiteral.Required(pattern));

    [Theory]
    [InlineData("(?i)Saved")]       // inline options change how the rest reads
    [InlineData("(?x) a b c")]
    [InlineData("(?-i:Ab)cd")]
    [InlineData("(?# comment )text")]
    [InlineData("abc)")]
    [InlineData("(abc")]
    [InlineData("[abc")]
    public void GivesUpWhenUnsure(string pattern) => Assert.Null(RegexLiteral.Required(pattern));

    [Theory]
    [InlineData(@"\d+ new messages?", new[] { "3 new messages", "1 NEW MESSAGE" })]
    [InlineData("(Hello|Hi) there", new[] { "Hi there", "Hello there!" })]
    [InlineData("colou?r", new[] { "color", "colour" })]
    [InlineData("hello{0,2}x", new[] { "hellx", "hellox", "helloox" })]
    [InlineData("[a-z-[aeiou]]consonant", new[] { "bconsonant" })]
    public void EveryMatchContainsTheLiteral(string pattern, string[] samples)
    {
        var lit = RegexLiteral.Required(pattern)!;
        var rx = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var s in samples)
        {
            Assert.Matches(rx, s);
            Assert.Contains(lit, s, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public class SelectorSubstringTests
{
    static Selector Sel(string json) => Selector.FromJson(System.Text.Json.JsonDocument.Parse(json).RootElement)!;

    [Theory]
    [InlineData("""{"name":"Send"}""", null, true)]               // exact name: its own condition
    [InlineData("""{"name~":"send"}""", "send", true)]
    [InlineData("""{"name^":"Unread "}""", "Unread ", false)]
    [InlineData("""{"name/":"\\d+ unread"}""", " unread", false)]
    [InlineData("""{"name/":"a|b"}""", null, false)]
    [InlineData("""{"name~":"x","name/":"long literal"}""", "x", false)]
    [InlineData("""{"role":"button"}""", null, true)]
    public void ProviderSideNameFilter(string json, string? substring, bool decides)
    {
        var s = Sel(json);
        Assert.Equal(substring, s.NameSubstring);
        Assert.Equal(decides, s.ProviderDecidesName);
    }
}
