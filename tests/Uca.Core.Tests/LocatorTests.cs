using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>Saved workflows name windows and elements by what survives a restart, never by session refs.</summary>
public class LocatorTests
{
    static readonly WindowInfo Tg = new("w5", 1, 10, "telegram", "Анна — Telegram", "Qt51517QWindowIcon", "app", new(0, 0, 800, 600), null, WindowFlags.None);
    static readonly Dictionary<string, string> NoVars = [];

    static ElementNode El(int id, string role, string name, string? aid = null, Rect bounds = default) =>
        new() { Id = id, Role = role, Name = name, AutomationId = aid, Bounds = bounds };

    static readonly JsonSerializerOptions Raw = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static string Q(Locator l) => l.Query()!.ToJsonString(Raw);
    static string W(Locator l) => l.Window().ToJsonString(Raw);

    [Fact]
    public void AutomationIdFirstThenNameAndNoTitleUnlessConfirmed()
    {
        var send = El(3, "button", "Отправить", "SendButton");
        var l = Locator.For(Tg, send, [El(1, "button", "Прикрепить", "Attach"), send], needTitle: false, NoVars)!;
        Assert.Equal("""{"role":"button","id":"SendButton"}""", Q(l));
        Assert.Equal("""{"process":"telegram","class":"Qt51517QWindowIcon"}""", W(l));

        var numeric = El(4, "button", "Отправить", "1234"); // a runtime counter, not an id
        Assert.Equal("""{"role":"button","name":"Отправить"}""", Q(Locator.For(Tg, numeric, [numeric], false, NoVars)!));
    }

    [Fact]
    public void AmbiguousNamesGiveNoLocator()
    {
        var a = El(1, "button", "Сохранить");
        Assert.Null(Locator.For(Tg, a, [a, El(2, "button", "Сохранить")], false, NoVars));
        Assert.Null(Locator.For(Tg, El(3, "button", "  "), [], false, NoVars));
        var ocr = El(4, "text", "Привет");
        ocr.Src = ElementSource.Ocr;
        Assert.Null(Locator.For(Tg, ocr, [ocr], false, NoVars)); // pixels
        Assert.Equal("""{"process":"telegram","class":"Qt51517QWindowIcon"}""", W(Locator.For(Tg, null, [], false, NoVars)!));
    }

    [Fact]
    public void CountersAndTimesKeepOnlyTheirHead()
    {
        Assert.Equal("Входящие", Locator.StableHead("Входящие (12)"));
        Assert.Equal("Встреча", Locator.StableHead("Встреча 10:30"));
        Assert.Null(Locator.StableHead("Hello"));
        Assert.Null(Locator.StableHead("Ок 5")); // too short a head to be told apart
        Assert.Null(Locator.StableHead("+7 (999) 123-45-67")); // a phone number has no head of its own
        var inbox = El(1, "listitem", "Входящие (12)");
        var l = Locator.For(Tg, inbox, [inbox, El(2, "listitem", "Отправленные")], false, NoVars)!;
        var rx = new System.Text.RegularExpressions.Regex(l.NameRegex!);
        Assert.Matches(rx, "Входящие (13)");
        Assert.DoesNotMatch(rx, "Входящие"); // only the number may differ
        Assert.DoesNotMatch(rx, "Входящие архив 2");
        // "Иван Петров 2" never stands for the plain "Иван Петров" (another chat).
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(Locator.CounterPattern("Иван Петров 2")!), "Иван Петров");
        // Two meetings share the head: the exact name tells them apart.
        var m1 = El(3, "listitem", "Встреча 10:30");
        Assert.Equal("""{"role":"listitem","name":"Встреча 10:30"}""", Q(Locator.For(Tg, m1, [m1, El(4, "listitem", "Встреча 12:00")], false, NoVars)!));
    }

    [Fact]
    public void ConfirmedStepsAndArgumentsAreNeverLoosened()
    {
        var pay = El(1, "button", "Pay 500");
        Assert.Equal("""{"role":"button","name":"Pay 500"}""", Q(Locator.For(Tg, pay, [pay], needTitle: true, NoVars)!)); // not "Pay 5000" too
        var inbox = El(2, "listitem", "Inbox (12)");
        Assert.Equal("""{"role":"listitem","name":"${box}"}""",
            Q(Locator.For(Tg, inbox, [inbox], false, new Dictionary<string, string> { ["box"] = "Inbox (12)" })!));
    }

    [Fact]
    public void PositionalIdsOfListItemsKeepTheirName()
    {
        var row = El(1, "listitem", "Анна", "row-3");
        Assert.Equal("""{"role":"listitem","id":"row-3","name":"Анна"}""", Q(Locator.For(Tg, row, [row], false, NoVars)!));
        var unnamed = El(2, "listitem", "", "row-4");
        Assert.Null(Locator.For(Tg, unnamed, [unnamed], false, NoVars)); // a position alone could be any chat later
    }

    [Fact]
    public void AWindowTheAppHasTwiceNeedsItsTitle()
    {
        var other = Tg with { Id = "w6", Handle = 2, Title = "Боб — Telegram" };
        var l = Locator.For(Tg, null, [], false, NoVars, [Tg, other])!;
        Assert.Equal("Анна — Telegram", l.TitleContains);
        var twin = Tg with { Id = "w7", Handle = 3 }; // the same title: nothing tells them apart
        Assert.Null(Locator.For(Tg, null, [], false, NoVars, [Tg, twin]));
        Assert.Null(Locator.For(Tg, null, [], false, NoVars, [Tg, Tg with { Id = "w8", Handle = 4, Title = "Анна — Telegram (2)" }]));
    }

    [Fact]
    public void TitlesTakeParametersAsWholeWordsOnly()
    {
        var w = Tg with { Title = "Annual report — Ann" };
        var l = Locator.For(w, null, [], needTitle: true, new Dictionary<string, string> { ["to"] = "Ann" })!;
        Assert.Equal("Annual report — ${to}", l.TitleContains);
    }

    [Fact]
    public void PlanValuesStayParameters()
    {
        var vars = new Dictionary<string, string> { ["chat"] = "Анна", ["x"] = "ok" };
        var item = El(1, "listitem", "анна");
        Assert.Equal("""{"role":"listitem","name":"${chat}"}""", Q(Locator.For(Tg, item, [item], false, vars)!));
        // A confirmed action keeps its literal element, and needs its window's title (with the value as its ${var}).
        var send = El(2, "button", "Анна");
        var l = Locator.For(Tg, send, [send], needTitle: true, vars)!;
        Assert.Equal("""{"role":"button","name":"Анна"}""", Q(l));
        Assert.Equal("${chat} — Telegram", l.TitleContains);
    }

    [Fact]
    public void NestedWrapperPicksTheInnerField()
    {
        var outer = El(1, "edit", "Сообщение", bounds: new(0, 500, 800, 60));
        var inner = El(2, "edit", "Сообщение", bounds: new(10, 510, 700, 40));
        Assert.Equal("""{"role":"edit","name":"Сообщение"}""", Q(Locator.For(Tg, inner, [outer, inner], false, NoVars)!));
        Assert.Null(Locator.For(Tg, outer, [outer, inner], false, NoVars)); // the replay would pick the inner one
    }
}

public class PlanRewriteTests
{
    static readonly Locator Send = new("telegram", "Qt", null, "button", "SendButton", null, null);
    static readonly Locator TgWin = new("telegram", "Qt", null, null, null, null, null);

    static JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void RecordedRefsBecomeLocatorsAndParamsStay()
    {
        var steps = J("""
            [{"action":"click","target":"w5.e12"},
             {"read":{"target":"w5.e3"},"prop":"name","as":"x"},
             {"action":"type","text":"${msg}"},
             {"action":"click","target":"w5","at":[10,20]},
             {"action":"click","target":"w5","at":[30,40]}]
            """);
        var name = new Locator("telegram", "Qt", null, "text", null, "Анна", null);
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator> { ["/0"] = Send, ["/1"] = name, ["/3"] = Send, ["/4"] = TgWin });
        Assert.Equal(4, r.Rewritten);
        Assert.Empty(r.KeptRefs);
        var s = r.Steps.EnumerateArray().ToList();
        Assert.Equal("""{"action":"click","window":{"process":"telegram","class":"Qt"},"query":{"role":"button","id":"SendButton"}}""", s[0].GetRawText());
        Assert.Equal("""{"read":{"window":{"process":"telegram","class":"Qt"},"query":{"role":"text","name":"Анна"}},"prop":"name","as":"x"}""",
            JsonSerializer.Serialize(JsonDocument.Parse(s[1].GetRawText()), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("""{"action":"type","text":"${msg}"}""", s[2].GetRawText());
        Assert.False(s[3].TryGetProperty("at", out _)); // the point hit this element: acted on through it
        Assert.Equal("[30,40]", s[4].GetProperty("at").GetRawText()); // window-only: the point stays (window-relative)

        var again = PlanRewrite.Rewrite(r.Steps, new Dictionary<string, Locator> { ["/0"] = Send, ["/1"] = name, ["/3"] = Send, ["/4"] = TgWin });
        Assert.Equal(0, again.Rewritten);
        Assert.Equal(r.Steps.GetRawText(), again.Steps.GetRawText());
    }

    [Fact]
    public void AnElementScopeIsNeverWidenedToItsWindow()
    {
        // foreach inside one pane: a window-only locator would make it act on every pane's Delete buttons.
        var steps = J("""[{"foreach":{"target":"w5.e40","query":{"role":"button","name":"Delete"}},"steps":[{"action":"click","target":"${item}"}]}]""");
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator> { ["/0"] = TgWin });
        Assert.Equal(0, r.Rewritten);
        Assert.Equal(["step 1: w5.e40"], r.Unsafe); // and the save refuses it
    }

    [Fact]
    public void TheAgentsOwnQueryOnAWindowRefStays()
    {
        var steps = J("""
            [{"read":{"target":"w5","query":{"role":"menuitem","name/":"^(Файл|File)$"}},"prop":"name","as":"m"},
             {"action":"click","target":"w5.e3","query":{"role":"button"}}]
            """);
        var file = new Locator("notepad", "Notepad", null, "menuitem", null, "Файл", null);
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator> { ["/0"] = file, ["/1"] = Send });
        var read = r.Steps[0].GetProperty("read");
        Assert.Equal("^(Файл|File)$", read.GetProperty("query").GetProperty("name/").GetString());
        Assert.Equal("notepad", read.GetProperty("window").GetProperty("process").GetString());
        // A query inside an element ref: only the element it picked then can stand for it.
        Assert.Equal("SendButton", r.Steps[1].GetProperty("query").GetProperty("id").GetString());
    }

    [Fact]
    public void NestedStepsAreFoundByPointer()
    {
        var steps = J("""
            [{"if":{"exists":{"role":"button"}},"then":[{"action":"click","target":"e4"}]},
             {"retry":2,"steps":[{"action":"click","target":"w5.e7"}]},
             {"foreach":{"target":"w5","query":{"role":"listitem"}},"steps":[{"read":{"target":"${item}"},"show":true}]}]
            """);
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator> { ["/0/then/0"] = Send, ["/1/steps/0"] = Send, ["/2"] = TgWin });
        Assert.Equal(3, r.Rewritten);
        Assert.DoesNotContain("\"target\":\"w", r.Steps.GetRawText());
        Assert.DoesNotContain("\"target\":\"e", r.Steps.GetRawText());
        var each = r.Steps[2].GetProperty("foreach");
        Assert.Equal("""{"query":{"role":"listitem"},"window":{"process":"telegram","class":"Qt"}}""", each.GetRawText()); // its own query stays
        Assert.Empty(r.KeptRefs);
    }

    [Fact]
    public void ConfirmedStepGetsTheTitleOnItsOwnWindowSelector()
    {
        var steps = J("""[{"action":"click","window":{"process":"telegram"},"query":{"role":"button","name":"Отправить"}},{"action":"click","window":{"process":"telegram","title~":"Боб"},"query":{"role":"button"}}]""");
        var titled = TgWin with { TitleContains = "${chat} — Telegram" };
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator> { ["/0"] = titled, ["/1"] = titled });
        Assert.Equal(1, r.Rewritten); // the second already names its window's title: left as the agent wrote it
        var s = r.Steps.EnumerateArray().ToList();
        Assert.Equal("${chat} — Telegram", s[0].GetProperty("window").GetProperty("title~").GetString());
        Assert.Equal("Боб", s[1].GetProperty("window").GetProperty("title~").GetString());
    }

    [Fact]
    public void RefsNoLocatorReplacedAreListed()
    {
        var steps = J("""
            [{"action":"click","target":"w9.e1"},
             {"wait":{"gone":"w3"}},
             {"action":"drag","target":"w2.e1","to":"w2.e5"},
             {"retry":2,"steps":[{"action":"click","target":"c7.o3"}]},
             {"action":"click","target":"${item}"},
             {"action":"key","keys":"Enter"}]
            """);
        var r = PlanRewrite.Rewrite(steps, new Dictionary<string, Locator>());
        Assert.Equal(["step 1: w9.e1", "step 2: w3", "step 3: w2.e1", "step 3: w2.e5", "step 4: c7.o3"], r.KeptRefs);
        // A window ref fails once its window is gone; element and capture numbers start over and would name others.
        Assert.Equal(["step 1: w9.e1", "step 3: w2.e1", "step 3: w2.e5", "step 4: c7.o3"], r.Unsafe);
        Assert.True(PlanRewrite.IsWindowRef("e12"));
        Assert.False(PlanRewrite.IsWindowRef("t3.e2"));
        Assert.False(PlanRewrite.IsWindowRef("${item}"));
    }
}
