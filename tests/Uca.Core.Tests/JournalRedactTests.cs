using System.Text.Json.Nodes;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>Typed text reaches the journal as {len, sha8} only, and old files can be rewritten the same way.</summary>
public class JournalRedactTests
{
    static string Redact(string json, bool secret = false) => JournalRedact.Args(JsonNode.Parse(json), secret)!.ToJsonString();

    static string Sha8(string s) => JournalRedact.Digest(s)["sha8"]!.GetValue<string>();

    [Fact]
    public void TypedTextBecomesLengthAndHash()
    {
        var r = Redact("""{"action":"type","target":"w3.e7","text":"Привет, мама, я дома"}""");
        Assert.DoesNotContain("мама", r);
        Assert.Contains("\"target\":\"w3.e7\"", r);
        Assert.Contains($"\"text\":{{\"len\":20,\"sha8\":\"{Sha8("Привет, мама, я дома")}\"}}", r);
        Assert.Matches("^[0-9a-f]{8}$", Sha8("x"));
        Assert.Equal(Sha8("same"), Sha8("same")); // repeats stay recognisable
    }

    [Fact]
    public void ValueQueryNamesAndPlanStepsAreHidden()
    {
        var r = Redact("""
            {"steps":[{"action":"set_value","target":"e4","value":"card 4111"},
                      {"wait":{"text":"Сообщение отправлено"}},
                      {"action":"click","query":{"role":"button","name~":"Ответить Анне"}}],
             "vars":{"msg":"secret plan"}}
            """);
        foreach (var leak in new[] { "4111", "отправлено", "Анне", "secret plan" }) Assert.DoesNotContain(leak, r);
        Assert.Contains("\"role\":\"button\"", r); // UI vocabulary stays for diagnostics
        Assert.Contains("\"action\":\"set_value\"", r);
    }

    [Fact]
    public void PasswordTextIsMaskedWithoutHash()
    {
        var r = Redact("""{"action":"type","text":"hunter2","vars":{"pw":"hunter2"},"target":"e2"}""", secret: true);
        Assert.Equal("""{"action":"type","text":"***","vars":{"pw":"***"},"target":"e2"}""", r);
    }

    [Fact]
    public void OtherLongStringsStayClippedAndArgsCapped()
    {
        var url = "https://example.com/" + new string('a', 300);
        var r = JsonNode.Parse(Redact($$"""{"action":"navigate","url":"{{url}}"}"""))!;
        Assert.Equal(120, r["url"]!.GetValue<string>().Length);

        var big = new JsonArray();
        for (int i = 0; i < 100; i++) big.Add(new JsonObject { ["action"] = "click", ["target"] = $"w1.e{i}", ["url"] = url });
        var capped = JournalRedact.Args(new JsonObject { ["steps"] = big }, false)!;
        Assert.Equal(["clipped"], capped.AsObject().Select(p => p.Key));
        // Already redacted before the cut: a scrub leaves it as it is (it used to digest it again each time).
        var line = new JsonObject { ["kind"] = "call", ["args"] = capped.DeepClone() }.ToJsonString();
        Assert.Same(line, JournalRedact.ScrubLine(line));
    }

    [Fact]
    public void ConditionDumpsAndSelectorStringsLoseTheirNames()
    {
        // A wait timeout quotes the condition's raw JSON: escaped Cyrillic, quotes made into ' by Clip, cut at 160.
        var args = """{"until":{"exists":{"window":"w9","name~":"Привет"}},"timeoutMs":100}""";
        var hidden = JournalRedact.HiddenIn(args);
        var escaped = System.Text.Json.JsonSerializer.SerializeToElement(System.Text.Json.JsonDocument.Parse(args).RootElement).GetProperty("until").GetRawText();
        Assert.Contains("\\u041F", escaped); // as the daemon re-serializes a call's args
        foreach (var cut in new[] { 200, 60, 50 })
        {
            var m = JournalRedact.Text("condition not met in 100ms: " + Format.Clip(escaped, cut), hidden)!;
            Assert.DoesNotContain("\\u041F", m);
            Assert.DoesNotContain("Прив", m);
        }
        var msg = JournalRedact.Text("condition not met in 100ms: " + Format.Clip(escaped, 200), hidden)!;
        Assert.Contains("'window':'w9'", msg); // refs stay
        // Selector dumps hide their names by position: names that came from ${x} were never in the args.
        var run = JournalRedact.Text("3 ERR TARGET_NOT_FOUND: {role:button,name:Анна Петрова} not found in w5; {process:telegram,title~:Ян}")!;
        Assert.DoesNotContain("Анна", run);
        Assert.DoesNotContain("Ян", run);
        Assert.Contains("{role:button,name:#", run);
        Assert.Contains("{process:telegram,title~:#", run);
        Assert.Equal(run, JournalRedact.Text(run));
        // Booleans, numbers and prose stay; a hidden word does not cut a longer one apart.
        Assert.Equal("use observe {target:'t3',text:true}, max:20", JournalRedact.Text("use observe {target:'t3',text:true}, max:20"));
        Assert.Equal("w5.e3 menuitem 'File'", JournalRedact.Text("w5.e3 menuitem 'File'", ["menu"]));
    }

    [Fact]
    public void BrokenArgsNeverBreakTheCallOrTheScrub()
    {
        Assert.Empty(JournalRedact.HiddenIn("""{"query":{"name":"A","name":"B"}}""")); // duplicate keys: no throw
        var dup = """{"kind":"call","args":{"query":{"name":"Анна","name":"Б"}}}""";
        Assert.DoesNotContain("Анна", JournalRedact.ScrubLine(dup));
    }

    [Fact]
    public void PolicyAllowancesHashTitleAndReasonButKeepTheRule()
    {
        var line = """{"kind":"policy_allow","action":"click","app":"telegram","title":"Анна — Telegram","what":"send","reason":"button \"Отправить\" sends","rule":"send в telegram (окно содержит «Анна»)"}""";
        var once = JournalRedact.ScrubLine(line);
        Assert.DoesNotContain("Анна — Telegram", once);
        Assert.DoesNotContain("Отправить", once);
        Assert.Contains("«Анна»", once); // the user's own rule, as written
        Assert.Same(once, JournalRedact.ScrubLine(once));
    }

    [Fact]
    public void ScrubRewritesOldEntriesAndIsIdempotent()
    {
        var old = """{"kind":"call","tool":"act","args":{"action":"type","text":"мой пароль от почты"},"ok":true,"ts":"2026-10-01T10:00:00+03:00"}""";
        var once = JournalRedact.ScrubLine(old);
        Assert.DoesNotContain("пароль", once);
        Assert.Contains("\"ts\":\"2026-10-01T10:00:00+03:00\"", once);
        Assert.StartsWith("""{"kind":"call","tool":"act","args":{"action":"type","text":{"len":19""", once);
        Assert.Same(once, JournalRedact.ScrubLine(once));
    }

    [Fact]
    public void ScrubLeavesCleanAndMaskedLinesAlone()
    {
        foreach (var line in new[]
        {
            """{"kind":"step","tool":"act","target":"w3.e7","ok":true}""",
            """{"kind":"call","args":{"action":"type","text":"***"}}""",
            """{"kind":"policy","msg":"правило добавлено"}""",
            "",
        })
            Assert.Same(line, JournalRedact.ScrubLine(line));
    }

    [Fact]
    public void ScrubDigestsCappedArgsAndUnreadableLines()
    {
        var capped = """{"kind":"call","args":"{'steps':[{'text':'частная переписка…","ok":true}""";
        var r = JournalRedact.ScrubLine(capped);
        Assert.DoesNotContain("переписка", r);
        Assert.Contains("\"args\":{\"len\":", r);

        var torn = """{"kind":"call","args":{"text":"обрыв""";
        Assert.Equal($$"""{"kind":"unreadable","len":{{torn.Length}}}""", JournalRedact.ScrubLine(torn));
    }

    [Fact]
    public void ScrubDirectoryRewritesOnlyFilesThatNeedIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uca-scrub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dirty = Path.Combine(dir, "2026-10-01.jsonl");
            var clean = Path.Combine(dir, "2026-10-02.jsonl");
            var other = Path.Combine(dir, "notes.txt");
            File.WriteAllLines(dirty,
            [
                """{"kind":"call","args":{"action":"type","text":"текст письма"},"ts":"t1"}""",
                """{"kind":"step","target":"w1","ts":"t2"}""",
            ]);
            File.WriteAllText(clean, """{"kind":"step","target":"w1","ts":"t3"}""" + "\n");
            File.WriteAllText(other, """{"args":{"text":"не журнал"}}""");
            var cleanStamp = File.GetLastWriteTimeUtc(clean).AddMinutes(-5);
            File.SetLastWriteTimeUtc(clean, cleanStamp);

            var r = JournalRedact.ScrubDirectory(dir);
            Assert.Equal((2, 1, 1, 0), (r.Files, r.ChangedFiles, r.ChangedLines, r.Skipped.Count));
            var lines = File.ReadAllLines(dirty);
            Assert.Equal(2, lines.Length);
            Assert.DoesNotContain("письма", lines[0]);
            Assert.Equal("""{"kind":"step","target":"w1","ts":"t2"}""", lines[1]);
            Assert.Equal(cleanStamp, File.GetLastWriteTimeUtc(clean)); // untouched
            Assert.Contains("не журнал", File.ReadAllText(other));
            Assert.Empty(Directory.EnumerateFiles(dir, "*.scrub"));

            Assert.Equal(0, JournalRedact.ScrubDirectory(dir).ChangedFiles); // second run: nothing left

            File.WriteAllLines(clean, ["""{"kind":"call","args":{"text":"сегодняшний"}}"""]);
            using (new FileStream(clean, FileMode.Append, FileAccess.Write, FileShare.Read)) // the daemon's writer
            {
                var locked = JournalRedact.ScrubDirectory(dir);
                Assert.Equal(["2026-10-02.jsonl"], locked.Skipped);
            }
            Assert.Contains("сегодняшний", File.ReadAllText(clean));
            Assert.Empty(Directory.EnumerateFiles(dir, "*.scrub"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ScrubTwiceKeepsDigestsOfPlainQueries()
    {
        var old = """{"kind":"call","tool":"observe","args":{"query":"Анна Петрова"},"ok":true}""";
        var once = JournalRedact.ScrubLine(old);
        Assert.DoesNotContain("Анна", once);
        Assert.Contains($"\"sha8\":\"{Sha8("Анна Петрова")}\"", once);
        Assert.Same(once, JournalRedact.ScrubLine(once)); // the digest is not digested again
    }

    [Fact]
    public void ConditionSelectorsAndWindowTitlesAreHidden()
    {
        var r = Redact("""
            {"until":{"all":[{"exists":{"window":{"process":"telegram","title~":"Анна"},"role":"listitem","name~":"привет"}},
                             {"fg":{"title":"Чат с Анной"}},{"exists":{"window":"w9","name":"Готово"}}]},
             "window":{"title~":"Договор.docx"}}
            """);
        foreach (var leak in new[] { "Анна", "привет", "Анной", "Готово", "Договор" }) Assert.DoesNotContain(leak, r);
        foreach (var kept in new[] { "\"role\":\"listitem\"", "\"process\":\"telegram\"", "\"window\":\"w9\"" }) Assert.Contains(kept, r);
    }

    [Fact]
    public void LabelsKeepRefsAndRolesButNotNames()
    {
        Assert.Equal($"w5.e3 button \"#{Sha8("Отправить")}\"", JournalRedact.Label("w5.e3 button \"Отправить\""));
        // A name holding quotes is hidden whole: it ends where the label goes on.
        var quoted = "w5@(10,20) → w5.e7 listitem \"Он сказал \"да\"\" (rebound)";
        Assert.Equal($"w5@(10,20) → w5.e7 listitem \"#{Sha8("Он сказал \"да\"")}\" (rebound)", JournalRedact.Label(quoted));
        Assert.Equal($"\"#{Sha8("notepad")}\" → \"#{Sha8("Блокнот")}\"", JournalRedact.Label("\"notepad\" → \"Блокнот\""));
        foreach (var plain in new[] { "w5.e3 ocr", "c7.o2@(10,20)", "desktop", "" }) Assert.Equal(plain, JournalRedact.Label(plain));
        var once = JournalRedact.Label(quoted);
        Assert.Equal(once, JournalRedact.Label(once));
    }

    [Fact]
    public void MessagesLoseWhatTheArgsHidAndTheNamesTheyQuote()
    {
        var hidden = JournalRedact.HiddenIn("""{"action":"click","query":{"role":"button","name~":"Ответить Анне"}}""");
        var msg = JournalRedact.Text("{role:button,name~:Ответить Анне} not found in w5; closest names it has", hidden);
        Assert.Equal($"{{role:button,name~:#{Sha8("Ответить Анне")}}} not found in w5; closest names it has", msg);
        var ctx = JournalRedact.Text("w5.e3 button \"Ответ Анне\"; w5.e9 listitem \"Анна: привет\"")!;
        Assert.DoesNotContain("Анн", ctx);
        Assert.StartsWith("w5.e3 button \"#", ctx);
        Assert.Equal(ctx, JournalRedact.Text(ctx, hidden));
        Assert.Equal("typed *** into w2.e4", JournalRedact.Text("typed hunter2 into w2.e4", ["hunter2"], secret: true));
        Assert.Equal("action is required", JournalRedact.Text("action is required", hidden));
    }

    [Fact]
    public void ScrubHidesOldLabelsAndMessages()
    {
        var step = """{"kind":"step","tool":"act","target":"w3.e7 listitem \"Анна: приезжай\"","ok":false,"msg":"w3.e7 listitem \"Анна: приезжай\" is offscreen"}""";
        var call = """{"kind":"call","tool":"act","args":{"action":"click","query":{"name":"Иван Иванов"}},"ok":false,"msg":" {name:Иван Иванов} not found in w2","ctx":"w2.e4 button \"Иван И.\""}""";
        foreach (var old in new[] { step, call })
        {
            var once = JournalRedact.ScrubLine(old);
            Assert.DoesNotContain("приезжай", once);
            Assert.DoesNotContain("Иван", once);
            Assert.Same(once, JournalRedact.ScrubLine(once));
        }
        var policy = """{"kind":"policy","ok":true,"msg":"send в telegram (окно содержит «Соседка»)"}""";
        Assert.Same(policy, JournalRedact.ScrubLine(policy)); // the user's own rule, kept as written
    }

    [Fact]
    public void JournalStillWritesRedactedArgs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uca-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var j = new Journal(dir))
                j.Write(new() { ["kind"] = "call", ["args"] = JournalRedact.Args(JsonNode.Parse("""{"text":"секрет"}"""), false) });
            var line = File.ReadAllText(Directory.EnumerateFiles(dir).Single());
            Assert.DoesNotContain("секрет", line);
            Assert.Contains("\"len\":6", line);
            Assert.Equal(line.TrimEnd(), JournalRedact.ScrubLine(line.TrimEnd())); // new entries need no scrub
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
