using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P2.T12: an approval holds only for the context the dialog showed; it is re-read right before acting.</summary>
public class ConfirmContextTests
{
    static readonly ActionContext Discord = new()
    {
        Action = "click", App = "discord", WindowTitle = "#general | Коллега - Discord", Role = "button", Name = "Send",
    };

    static readonly ActionContext WebTg = new()
    {
        Action = "key", App = "firefox", Host = "web.telegram.org", WindowTitle = "Коллега – Telegram", Keys = "Enter",
        Role = "edit", Name = "Message",
    };

    [Fact]
    public void UnchangedContextKeepsTheApproval()
    {
        Assert.Null(ConfirmContext.Stale(Discord, Discord with { }));
        Assert.Null(ConfirmContext.Stale(WebTg, WebTg with { Host = "WEB.telegram.org" }, "https://web.telegram.org/a/#123", "https://web.telegram.org/a/#123"));
    }

    // Fake contexts: what was approved is not what is on screen when the action would run.
    [Fact]
    public void ChatSwitchedWhileDecidingIsStale()
    {
        var why = ConfirmContext.Stale(Discord, Discord with { WindowTitle = "#general | Соседка - Discord" });
        Assert.NotNull(why);
        Assert.Contains("window title", why);
        Assert.Contains("Соседка", why);
    }

    [Fact]
    public void WebChatSwitchedInTheFragmentIsStale()
    {
        // web.telegram.org keeps the title; only the address names the open chat.
        var why = ConfirmContext.Stale(WebTg, WebTg, "https://web.telegram.org/a/#123", "https://web.telegram.org/a/#456");
        Assert.NotNull(why);
        Assert.Contains("page", why);
    }

    [Fact]
    public void StaleMessageNamesNoAddress()
    {
        // The message is journaled: fragments carry chat ids and OAuth tokens.
        var why = ConfirmContext.Stale(WebTg, WebTg, "https://ex.com/cb#access_token=SECRET1", "https://ex.com/cb#access_token=SECRET2");
        Assert.NotNull(why);
        Assert.DoesNotContain("SECRET", why);
        Assert.DoesNotContain("/cb", why);
    }

    [Theory]
    [InlineData("Telegram", "telegram", true)]
    [InlineData("(3) WhatsApp", "whatsapp.root", true)]
    [InlineData("", "telegram", true)]
    [InlineData("#general | Коллега - Discord", "discord", false)]
    [InlineData("Коллега – Telegram", "firefox", false)]
    public void TitleWithoutTheChatIsRecognised(string title, string app, bool justApp) =>
        Assert.Equal(justApp, ConfirmContext.TitleIsJustTheApp(title, app));

    [Fact]
    public void QueryChangeIsStaleButNotShown()
    {
        // watch?v=A and watch?v=B are different videos; the dialog shows only that a query exists.
        Assert.NotNull(ConfirmContext.Stale(WebTg, WebTg, "https://www.youtube.com/watch?v=A", "https://www.youtube.com/watch?v=B"));
        Assert.Equal("https://www.youtube.com/watch?…", ConfirmContext.Address("https://www.youtube.com/watch?v=A&token=secret"));
        Assert.Equal("https://web.telegram.org/a/#-100123", ConfirmContext.Address("https://web.telegram.org/a/#-100123"));
        Assert.Null(ConfirmContext.Address(null));
    }

    [Theory]
    [InlineData("app")]
    [InlineData("host")]
    [InlineData("name")]
    [InlineData("role")]
    [InlineData("password")]
    public void AnyReReadFactThatDiffersIsStale(string what)
    {
        var now = what switch
        {
            "app" => WebTg with { App = "chrome" },
            "host" => WebTg with { Host = "evil.example" },
            "name" => WebTg with { Name = "Search" },
            "role" => WebTg with { Role = "button" },
            _ => WebTg with { TargetIsPassword = true },
        };
        Assert.NotNull(ConfirmContext.Stale(WebTg, now));
        Assert.NotNull(ConfirmContext.Stale(WebTg with { Host = null }, WebTg)); // the site became known: not what was shown
    }

    [Fact]
    public void ChangedVerdictAloneIsStale()
    {
        // The same screen, judged differently: the action must not run under a judgement the user did not see.
        var tg = new ActionContext { Action = "key", App = "telegram", Role = "edit", Name = "Message", Keys = "Enter" };
        Assert.Equal(Kinds.Send, RiskClassifier.Classify(tg).Kind);
        var why = ConfirmContext.Stale(tg, tg with { Keys = "a" });
        Assert.NotNull(why);
        Assert.Contains("now reads as", why);
    }

    [Theory]
    [InlineData("WhatsApp", "(3) WhatsApp")]
    [InlineData("Telegram", "Telegram (12)")]
    [InlineData("[2] Slack | general", "Slack | general")]
    [InlineData("notes.txt - Notepad", "*notes.txt - Notepad")]
    [InlineData("● main.cs - Visual Studio Code", "main.cs - Visual Studio Code")]
    public void TitleNoiseThatChangesOnItsOwnIsNotStale(string approved, string now) =>
        Assert.Null(ConfirmContext.Stale(Discord with { WindowTitle = approved }, Discord with { WindowTitle = now }));

    [Theory]
    [InlineData("Report (2).docx - Word", "Report (3).docx - Word")] // a counter inside the title is part of the name
    [InlineData("Inbox (3) - me@mail - Gmail", "Inbox (4) - me@mail - Gmail")] // stricter than needed, never looser
    [InlineData("Коллега", "Коллега 2")]
    public void TitleChangesInsideTheNameAreStale(string approved, string now) =>
        Assert.NotNull(ConfirmContext.Stale(Discord with { WindowTitle = approved }, Discord with { WindowTitle = now }));

    /// <summary>
    /// Policy equivalence: whenever the re-check lets an approval stand, the risk classifier and the user's policy rules
    /// decide the re-read context exactly as they decided the approved one. Normalising title noise never hides a
    /// change that either of them would see.
    /// </summary>
    [Fact]
    public void AcceptedReReadsAreJudgedLikeTheApprovedContext()
    {
        var rules = PolicyRules.Parse("""
            { "allow": [ { "app": "telegram", "kind": "send" }, { "host": "web.telegram.org", "kind": "send", "title~": "Коллега" },
                         { "app": "discord", "kind": "send", "title~": "general" }, { "app": "notepad", "kind": "overwrite" } ] }
            """);
        ActionContext[] approved =
        [
            Discord, WebTg, WebTg with { WindowTitle = "Соседка – Telegram" },
            new() { Action = "key", App = "telegram", WindowTitle = "Telegram", Role = "edit", Name = "Message", Keys = "Enter" },
            new() { Action = "key", App = "notepad", WindowTitle = "a.txt - Notepad", Keys = "Ctrl+S" },
            new() { Action = "click", App = "chrome", WindowTitle = "Inbox - Gmail", Role = "button", Name = "Delete" },
            new() { Action = "click", App = "msedge", WindowTitle = "WhatsApp", Role = "button", Name = "Send", ByPoint = true },
        ];
        string[] titleNoise = ["(1) {0}", "{0} (7)", "*{0}", "● {0}", "[12] {0}", "{0}", "  {0} ", "(99+) {0}"];
        string[] otherTitles = ["Соседка – Telegram", "#random | Коллега - Discord", "b.txt - Notepad", "Inbox (2) - Gmail"];
        int accepted = 0, refused = 0;
        foreach (var a in approved)
        foreach (var variant in titleNoise.Select(f => string.Format(f, a.WindowTitle)).Concat(otherTitles))
        {
            var now = a with { WindowTitle = variant };
            if (ConfirmContext.Stale(a, now) is not null) { refused++; continue; }
            accepted++;
            var (va, vn) = (RiskClassifier.Classify(a), RiskClassifier.Classify(now));
            Assert.Equal((va.Risk, va.Kind), (vn.Risk, vn.Kind));
            Assert.Equal(rules.Match(a, va.Kind)?.ToString(), rules.Match(now, vn.Kind)?.ToString());
        }
        Assert.True(accepted >= approved.Length * 6 && refused >= approved.Length * 3, $"accepted {accepted}, refused {refused}");
    }

    [Fact]
    public void ApprovalOnAnotherChatNeverMatchesItsPolicy()
    {
        // The chat-scoped rule matched neither context here, so a dialog was shown; the re-read chat differs: refused.
        var rules = PolicyRules.Parse("""{ "allow": [ { "host": "web.telegram.org", "kind": "send", "title~": "Коллега" } ] }""");
        var mama = WebTg with { WindowTitle = "Соседка – Telegram" };
        Assert.Null(rules.Match(mama, Kinds.Send));
        Assert.NotNull(ConfirmContext.Stale(mama, WebTg));
        Assert.NotNull(ConfirmContext.Stale(WebTg, mama));
    }
}
