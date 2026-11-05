using System.Text.RegularExpressions;

namespace Uca.Core;

public enum Risk { R0 = 0, R1 = 1, R2 = 2, R3 = 3 }

/// <summary>What an R3 action would do; policy rules may lift confirmation for specific kinds.</summary>
public static class Kinds
{
    public const string Send = "send", Delete = "delete", Pay = "pay", Install = "install", System = "system",
        Eval = "eval", Password = "password", Overwrite = "overwrite", Edit = "edit", Unknown = "unknown";

    /// <summary>Kinds a policy rule may name; "unknown" never can.</summary>
    public static readonly HashSet<string> Allowable = [Send, Delete, Pay, Install, System, Eval, Password, Overwrite, Edit];
}

public sealed record Verdict(Risk Risk, string Reason, string Kind);

/// <summary>Everything the classifier may look at. Built by the executor right before acting.</summary>
public sealed record ActionContext
{
    public required string Action { get; init; }
    public string? App { get; init; }
    public string? WindowTitle { get; init; }
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? Keys { get; init; }
    public string? Text { get; init; }
    public string? Op { get; init; }
    public bool TargetIsPassword { get; init; }
    /// <summary>The target is a screen point (capture/window coordinates), not a named element.</summary>
    public bool ByPoint { get; init; }
    /// <summary>Host of the page for browser targets (web.telegram.org…).</summary>
    public string? Host { get; init; }
}

/// <summary>
/// Model-independent risk classification. R3 (external or irreversible) always needs a human click.
/// When unsure the class goes up, never down. Heuristic by nature: see docs/ARCHITECTURE.md §15.
/// </summary>
public static partial class RiskClassifier
{
    // Apps where Enter / Ctrl+Enter in a text box sends something to other people.
    static readonly HashSet<string> Messengers = new(StringComparer.OrdinalIgnoreCase)
    {
        "telegram", "discord", "slack", "whatsapp", "whatsapp.root", "teams", "ms-teams", "msteams", "skype",
        "viber", "signal", "zoom", "outlook", "olk", "hxoutlook", "thunderbird", "element", "mattermost",
        "wechat", "weixin", "zulip", "rocket.chat", "lync", "vk messenger", "max",
    };

    static readonly string[] WebMessengers =
    [
        "web.telegram.org", "discord.com", "app.slack.com", "web.whatsapp.com", "teams.microsoft.com", "teams.live.com",
        "messenger.com", "vk.com", "web.max.ru", "chat.google.com", "web.skype.com", "app.element.io",
    ];

    static readonly string[] MailHosts =
    [
        "mail.google.com", "outlook.live.com", "outlook.office.com", "outlook.office365.com", "e.mail.ru", "mail.yandex.ru",
        "mail.proton.me", "mail.yahoo.com",
    ];

    static bool HostIn(string? host, string[] list) =>
        host is not null && list.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    static readonly HashSet<string> SystemApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "systemsettings", "regedit", "mmc", "control", "taskmgr", "services", "gpedit", "secpol",
        "compmgmt", "devmgmt", "diskmgmt", "windowsupdate", "sysdm", "msconfig",
    };

    // Danger words by kind; whole words only ("Sender", "Deleted items", "Installed apps" stay harmless).
    const string W1 = @"(?<![\p{L}])(?:", W2 = @")(?![\p{L}])";
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(W1 + @"delete|erase|wipe|reset|empty recycle bin|удалить|стереть|сбросить|очистить корзину|(?:format|форматировать)\s+(?:the\s+)?(?:disk|drive|volume|partition|диск|том|раздел)" + W2, Ci)]
    private static partial Regex DeleteWords();

    [GeneratedRegex(W1 + @"pay|buy|purchase|checkout|place order|order now|transfer|confirm purchase|оплатить|купить|заказать|оформить заказ|перевести|подтвердить оплату" + W2, Ci)]
    private static partial Regex PayWords();

    [GeneratedRegex(W1 + @"install|uninstall|установить" + W2, Ci)]
    private static partial Regex InstallWords();

    [GeneratedRegex(W1 + @"send|post|publish|tweet|share|submit|sign and send|отправить|опубликовать|поделиться" + W2, Ci)]
    private static partial Regex SendWords();

    [GeneratedRegex(@"^\s*(edit|изменить|редактировать)(?![\p{L}])", Ci)]
    private static partial Regex EditWord();

    static Verdict Ok(Risk r = Risk.R1, string reason = "") => new(r, reason, "");
    static Verdict Ask(string kind, string reason) => new(Risk.R3, reason, kind);

    public static Verdict Classify(ActionContext c)
    {
        string app = c.App ?? "";
        bool messenger = IsMessenger(c);
        bool mail = HostIn(c.Host, MailHosts) || IsMailTitle(c.WindowTitle);
        bool system = SystemApps.Contains(app);

        switch (c.Action)
        {
            case "focus" or "hover" or "scroll" or "capture" or "observe" or "wait":
                return Ok();
            case "window":
                return c.Op == "close" ? Ok(Risk.R2, "close window") : Ok();
            case "launch":
                return Ok(Risk.R2, "launch app");
            case "navigate" or "tab":
                return Ok();
            case "eval":
                return Ask(Kinds.Eval, "runs JavaScript inside the page (can read and send its data)");
            case "drag":
                return app.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? Ok(Risk.R2, "drag in Explorer moves files") : Ok();
        }

        if (c.TargetIsPassword && c.Action is "type" or "set_value")
            return Ask(Kinds.Password, "typing into a password field");

        if (c.Action is "type" or "set_value")
        {
            if (messenger && c.Text is { } t && t.Contains('\n'))
                return Ask(Kinds.Send, $"text with Enter in {AppName(c)} sends a message");
            if (system && c.Action == "set_value") return Ask(Kinds.System, "changes a system setting");
            return Ok();
        }

        if (c.Action is "key" or "hotkey")
        {
            foreach (var k in KeySyntax.Parse(c.Keys ?? ""))
            {
                bool enter = k.Key == "enter";
                if (messenger && enter && !k.Has("shift"))
                    return Ask(Kinds.Send, $"Enter in {AppName(c)} sends a message");
                if (enter && k.Has("ctrl") && (messenger || mail))
                    return Ask(Kinds.Send, "Ctrl+Enter sends");
                if (k.Key == "delete" && (app.Equals("explorer", StringComparison.OrdinalIgnoreCase) || k.Has("shift")))
                    return Ask(Kinds.Delete, "deletes files");
                if (k.Key == "f4" && k.Has("alt")) return Ok(Risk.R2, "closes window");
                if (k.Key == "s" && k.Has("ctrl") && !k.Has("shift"))
                    return ExistingFile(c.WindowTitle) is { } file
                        ? Ask(Kinds.Overwrite, $"Ctrl+S overwrites the existing file \"{file}\"")
                        : Ok(Risk.R2, "saves a new document (Save As dialog)");
            }
            return system ? Ok(Risk.R2, "keys in system settings") : Ok();
        }

        // click, double_click, right_click, invoke, toggle, select, expand, collapse
        if (c.Action == "right_click" || c.Action is "expand" or "collapse") return Ok();
        var label = c.Name ?? "";
        var what = $"{c.Role ?? "element"} \"{Format.Clip(label, 40)}\"";
        if (DeleteWords().IsMatch(label)) return Ask(Kinds.Delete, what);
        if (PayWords().IsMatch(label)) return Ask(Kinds.Pay, what);
        if (InstallWords().IsMatch(label)) return Ask(Kinds.Install, what);
        if (SendWords().IsMatch(label)) return Ask(Kinds.Send, what);
        if (messenger && EditWord().IsMatch(label)) return Ask(Kinds.Edit, $"edits a sent message: {what}");
        if (SaveWord().IsMatch(label) && ExistingFile(c.WindowTitle) is { } f)
            return Ask(Kinds.Overwrite, $"\"{Format.Clip(label, 30)}\" overwrites the existing file \"{f}\"");
        if (YesWord().IsMatch(label) && c.WindowTitle is { } wt && ReplaceDialog().IsMatch(wt))
            return Ask(Kinds.Overwrite, $"confirms replacing a file (\"{Format.Clip(wt, 40)}\")");
        if (system && c.Action is "toggle" or "select" or "click" && c.Role is "check" or "radio" or "combo" or "slider" or "button")
            return Ask(Kinds.System, "changes a system setting");
        // A click by coordinates in a messenger whose target can't be named could be "send" or anything else.
        if (messenger && c.ByPoint && label.Length == 0)
            return Ask(Kinds.Unknown, $"click by coordinates on an unnamed element in {AppName(c)}");
        return Ok();
    }

    public static bool IsMessenger(ActionContext c) => Messengers.Contains(c.App ?? "") || HostIn(c.Host, WebMessengers);

    static string AppName(ActionContext c) => c.Host ?? c.App ?? "app";

    [GeneratedRegex(@"^\s*(save|сохранить)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SaveWord();

    [GeneratedRegex(@"^\s*(yes|да|ok|ок|replace|заменить|overwrite|перезаписать)(?![\p{L}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YesWord();

    [GeneratedRegex(@"confirm save|replace|overwrite|подтвердить сохранение|замен|перезапис", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReplaceDialog();

    // "report.docx — Word", "*main.py - Notepad++", "sample_lib.dll — Блокнот": a name with an extension before the app suffix.
    [GeneratedRegex(@"(?:^|[\s*•●])([^\\/:*?""<>|\s][^\\/:*?""<>|]*?\.[\p{L}\p{N}]{1,6})(?=\s*(?:$|[—–-]\s|\(|\[|•|\.\s))", RegexOptions.CultureInvariant)]
    private static partial Regex FileInTitle();

    /// <summary>File name shown in a window title (a saved document), or null for untitled/new documents.</summary>
    public static string? ExistingFile(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var m = FileInTitle().Match(title);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    static bool IsMailTitle(string? title) =>
        title is not null && (title.Contains("mail", StringComparison.OrdinalIgnoreCase) ||
                              title.Contains("почт", StringComparison.OrdinalIgnoreCase));
}
