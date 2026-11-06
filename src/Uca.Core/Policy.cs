using System.Text.RegularExpressions;

namespace Uca.Core;

public enum Risk { R0 = 0, R1 = 1, R2 = 2, R3 = 3 }

/// <summary>What an R3 action would do; policy rules may lift confirmation for specific kinds.</summary>
public static class Kinds
{
    public const string Send = "send", Delete = "delete", Pay = "pay", Install = "install", System = "system",
        Eval = "eval", Password = "password", Overwrite = "overwrite", Edit = "edit", Command = "command", Unknown = "unknown";

    /// <summary>Kinds a policy rule may name; "unknown" never can.</summary>
    public static readonly HashSet<string> Allowable = [Send, Delete, Pay, Install, System, Eval, Password, Overwrite, Edit, Command];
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
    /// <summary>launch: what is started (path, command, Start-menu name or URL). Its arguments go in <see cref="Text"/>.</summary>
    public string? Launch { get; init; }
    public bool TargetIsPassword { get; init; }
    /// <summary>The target is a screen point (capture/window coordinates), not a named element.</summary>
    public bool ByPoint { get; init; }
    /// <summary>
    /// Text read by OCR at the target. Pixels can be misread or planted, so it may only raise the risk, and it never
    /// appears in a verdict's reason (reasons reach the journal).
    /// </summary>
    public string? OcrText { get; init; }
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

    /// <summary>
    /// Social sites whose message and comment boxes post on Enter (P3.T10c made "\n" a real Enter in tabs too). Only the
    /// Enter rules apply to them: browsing there (clicks by point, "edit" buttons) is not judged like a chat.
    /// </summary>
    static readonly string[] PostOnEnterHosts = ["facebook.com", "instagram.com", "linkedin.com", "x.com", "twitter.com", "ok.ru"];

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

    // Shells, interpreters and installers: started with arguments they run whatever those say.
    static readonly HashSet<string> CommandRunners = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "powershell_ise", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msiexec",
        "bash", "wsl", "sh", "python", "pythonw", "py", "node", "reg", "schtasks", "sc", "netsh", "bcdedit", "certutil",
        "bitsadmin", "winget", "choco", "scoop", "taskkill", "shutdown", "diskpart", "cipher", "wmic", "msbuild",
        "installutil", "forfiles", "robocopy", "curl", "wget",
        // Hosts that start another command line (wt, conhost, pcalua) or run code/hooks/builds (dotnet, git).
        "wt", "windowsterminal", "openconsole", "conhost", "pcalua", "dotnet", "git", "git-bash", "git-cmd",
    };

    // Started directly, these run code or change the system: scripts, installers, shortcuts to anything.
    static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".msi", ".msp", ".msix",
        ".appx", ".scr", ".reg", ".cpl", ".msc", ".pif", ".com", ".url", ".application", ".lnk", ".py", ".pyw",
    };

    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "browser", "yandex", "arc",
    };

    // Elements a space or Enter "presses" when they have the focus.
    static bool Pressable(string? role) => role is "button" or "menuitem" or "link" or "split" or "check" or "radio" or "tabitem";

    // Danger words by kind; whole words only ("Sender", "Deleted items", "Installed apps" stay harmless).
    const string W1 = @"(?<![\p{L}])(?:", W2 = @")(?![\p{L}])";
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(W1 + @"delete|erase|wipe|reset|remove|discard|move to trash|clear history|empty recycle bin|удалить|стереть|сбросить|очистить корзину|очистить историю|(?:format|форматировать)\s+(?:the\s+)?(?:disk|drive|volume|partition|диск|том|раздел)" + W2, Ci)]
    private static partial Regex DeleteWords();

    // Checked before SendWords: "Send Gift" / "Отправить звёзды" spend money, so a "send" policy rule must not cover them.
    [GeneratedRegex(W1 + @"pay|buy|purchase|checkout|place (?:your )?order|order now|transfer|confirm purchase|donate|"
                    + @"send (?:money|cash|payment|(?:a )?gifts?|stars|(?:a )?tip|crypto|ton|usdt)|gift (?:premium|stars)|"
                    + @"оплатить|купить|заказать|оформить заказ|перевести|подтвердить оплату|задонатить|пожертвовать|подарить|"
                    + @"отправить (?:деньги|подарок|подарки|звёзды|звезды|чаевые)" + W2, Ci)]
    private static partial Regex PayWords();

    [GeneratedRegex(W1 + @"install|uninstall|установить" + W2, Ci)]
    private static partial Regex InstallWords();

    [GeneratedRegex(W1 + @"search|поиск|искать|найти" + W2, Ci)]
    private static partial Regex SearchName();

    [GeneratedRegex(W1 + @"send|post|publish|tweet|share|submit|forward|sign and send|отправить|опубликовать|поделиться|переслать" + W2, Ci)]
    private static partial Regex SendWords();

    // Web messengers in a browser window that UCA drives through UI Automation, when the extension cannot name the site.
    [GeneratedRegex(W1 + @"whatsapp|telegram|discord|slack|messenger|microsoft teams|skype" + W2, Ci)]
    private static partial Regex MessengerTitle();

    // A URL or protocol link ("https://…", "ms-settings:", "steam://…"); a drive letter "C:\" is not one.
    [GeneratedRegex(@"^[a-z][a-z0-9+.\-]+:", Ci)]
    private static partial Regex UriScheme();

    [GeneratedRegex(@"^\s*(edit|изменить|редактировать)(?![\p{L}])", Ci)]
    private static partial Regex EditWord();

    static Verdict Ok(Risk r = Risk.R1, string reason = "") => new(r, reason, "");
    static Verdict Ask(string kind, string reason) => new(Risk.R3, reason, kind);

    public static Verdict Classify(ActionContext c)
    {
        if (!string.IsNullOrWhiteSpace(c.OcrText))
        {
            // Judged without the OCR text and with it: the higher verdict wins, so a misread or planted label can make
            // an action ask, never make one that asks pass ("unnamed spot in a messenger" stays unnamed to the gate).
            var plain = Classify(c with { OcrText = null });
            var seen = Classify(c with { OcrText = null, Name = string.Join(' ', new[] { c.Name, c.OcrText }.Where(x => !string.IsNullOrWhiteSpace(x))) });
            if (seen.Risk <= plain.Risk) return plain;
            return seen with { Reason = $"the text read by OCR there looks like {(seen.Kind.Length > 0 ? seen.Kind : seen.Risk.ToString())}" };
        }
        string app = c.App ?? "";
        bool messenger = IsMessenger(c);
        // Their search box is no message box (the site's own label: a page elsewhere cannot pose as these hosts).
        bool postsOnEnter = messenger || HostIn(c.Host, PostOnEnterHosts) && !(c.Role is "edit" or "combo" && SearchName().IsMatch(c.Name ?? ""));
        bool mail = HostIn(c.Host, MailHosts) || IsMailTitle(c.WindowTitle);
        bool system = SystemApps.Contains(app);

        switch (c.Action)
        {
            case "focus" or "hover" or "scroll" or "capture" or "observe" or "wait":
                return Ok();
            case "window":
                return c.Op == "close" ? Ok(Risk.R2, "close window") : Ok();
            case "launch":
                return Launch(c);
            case "navigate" or "tab":
                // Closing a tab loses its unsent input and history, like closing a window: R2, which the act log records.
                return c.Action == "tab" && c.Op == "close" ? Ok(Risk.R2, "close tab") : Ok();
            case "eval":
                return Ask(Kinds.Eval, "runs JavaScript inside the page (can read and send its data)");
            case "drag":
                // A drag that ends on the element it started from is a click: the executor classifies that one as "click".
                return app.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? Ok(Risk.R2, "drag in Explorer moves files") : Ok();
        }

        if (c.TargetIsPassword && c.Action is "type" or "set_value")
            return Ask(Kinds.Password, "typing into a password field");

        if (c.Action is "type" or "set_value")
        {
            var text = c.Text ?? "";
            if (postsOnEnter && text.Contains('\n'))
                return Ask(Kinds.Send, $"text with Enter in {AppName(c)} sends a message");
            if (system && c.Action == "set_value") return Ask(Kinds.System, "changes a system setting");
            // Typing at a point clicks it first; a space or Enter typed into a button presses it.
            if ((c.ByPoint || Pressable(c.Role) && text.AsSpan().IndexOfAny(' ', '\n') >= 0) && ByLabel(c, messenger, system, "click") is { } v)
                return v;
            return Ok();
        }

        if (c.Action is "key" or "hotkey")
        {
            var chords = KeySyntax.Parse(c.Keys ?? "");
            foreach (var k in chords)
            {
                bool enter = k.Key == "enter";
                if (postsOnEnter && enter && !k.Has("shift"))
                    return Ask(Kinds.Send, $"Enter in {AppName(c)} sends a message");
                if (enter && k.Has("ctrl") && (postsOnEnter || mail))
                    return Ask(Kinds.Send, "Ctrl+Enter sends");
                if (k.Key == "delete" && (app.Equals("explorer", StringComparison.OrdinalIgnoreCase) || k.Has("shift")))
                    return Ask(Kinds.Delete, "deletes files");
                if (k.Key == "f4" && k.Has("alt")) return Ok(Risk.R2, "closes window");
                if (k.Key == "s" && k.Has("ctrl") && !k.Has("shift"))
                    return ExistingFile(c.WindowTitle) is { } file
                        ? Ask(Kinds.Overwrite, $"Ctrl+S overwrites the existing file \"{file}\"")
                        : Ok(Risk.R2, "saves a new document (Save As dialog)");
            }
            // The focus is inside a frame of another origin the bridge could not read (a payment form): what Enter or
            // Space would press there is unknown, so the user decides.
            if (c.Role == "frame" && chords.Any(k => k.Key is "enter" or "space"))
                return Ask(Kinds.Unknown, "Enter/Space goes into a frame of another origin that UCA cannot read");
            // Enter or Space on a focused button presses it (a key never clicks a screen point, so ByPoint is moot). Only
            // pressable elements: a page or a file item named "How to reset…" is not a button.
            if (!c.ByPoint && Pressable(c.Role) && chords.Any(k => k.Key is "enter" or "space") && ByLabel(c, messenger, system, "click") is { } pressed)
                return pressed;
            return system ? Ok(Risk.R2, "keys in system settings") : Ok();
        }

        // click, double_click, right_click, invoke, toggle, select, expand, collapse.
        // expand/collapse/toggle/select fall back to a real click when the element lacks their pattern: judge them as clicks.
        if (c.Action == "right_click") return Ok();
        return ByLabel(c, messenger, system, c.Action) ?? Ok();
    }

    /// <summary>What pressing the target element would do, judged by its name (null: nothing risky).</summary>
    static Verdict? ByLabel(ActionContext c, bool messenger, bool system, string action)
    {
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
        if (system && action is "toggle" or "select" or "click" or "expand" or "collapse" && c.Role is "check" or "radio" or "combo" or "slider" or "button")
            return Ask(Kinds.System, "changes a system setting");
        // A click by coordinates in a messenger whose target can't be named could be "send" or anything else.
        if (messenger && c.ByPoint && label.Length == 0)
            return Ask(Kinds.Unknown, $"click by coordinates on an unnamed element in {AppName(c)}");
        return null;
    }

    /// <summary>
    /// Starting a program, with a file to open or a web page, is everyday work. What runs arbitrary code is not: a shell,
    /// interpreter or installer given arguments, a script/installer/shortcut file, a non-web link (its handler does what
    /// the link says). <see cref="ActionContext.Launch"/> is what <see cref="LaunchResolver"/> resolved: the file, link, PATH
    /// command or Start-menu entry target that really starts.
    /// </summary>
    static Verdict Launch(ActionContext c)
    {
        var what = (c.Launch ?? "").Trim().Trim('"');
        bool web = what.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || what.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (web) return Ok(Risk.R2, "opens a web page");
        if (UriScheme().IsMatch(what))
            return Ask(Kinds.Command, $"opens the link \"{Format.Clip(what, 60)}\" (its handler app does what the link says)");
        // Paths only (the executor resolves PATH commands and existing files to full paths): a Start-menu name such as
        // "Node.js" merely looks like a script.
        if (what.IndexOfAny(['\\', '/']) >= 0 && ScriptExtensions.Contains(Path.GetExtension(what)))
            return Ask(Kinds.Command, $"runs \"{Format.Clip(Path.GetFileName(what), 40)}\" (a script, installer or shortcut)");
        if (!string.IsNullOrWhiteSpace(c.Text) && CommandRunners.Contains(Path.GetFileNameWithoutExtension(what)))
            return Ask(Kinds.Command, $"starts {Path.GetFileNameWithoutExtension(what)} with arguments (it runs whatever they say)");
        // Explorer opens its argument with the default handler: given a script, installer, shortcut or non-web link, it runs it.
        if (Path.GetFileNameWithoutExtension(what).Equals("explorer", StringComparison.OrdinalIgnoreCase) && ExplorerRuns(c.Text) is { } v)
            return v;
        return Ok(Risk.R2, "launch app");
    }

    static Verdict? ExplorerRuns(string? args)
    {
        var pieces = (args ?? "").Split([' ', '\t', '"', ','], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            // A web page opens in the browser, as when launched directly ("example.com" is not a .com program).
            if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;
            if (UriScheme().IsMatch(p) && !p.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return Ask(Kinds.Command, $"explorer opens the link \"{Format.Clip(p, 60)}\" (its handler app does what the link says)");
            // "/select,C:\x.bat" only selects the file in its folder.
            bool selected = i > 0 && pieces[i - 1].Equals("/select", StringComparison.OrdinalIgnoreCase);
            if (!selected && ScriptExtensions.Contains(Path.GetExtension(p)))
                return Ask(Kinds.Command, $"explorer opens \"{Format.Clip(Path.GetFileName(p), 40)}\" (a script, installer or shortcut runs)");
        }
        return null;
    }

    /// <summary>
    /// A press with neither an element nor a point: given a bare window the executor would press its centre, a spot
    /// nobody named, so the gate could not judge it (whatever lies there: Send, Delete…). The caller refuses it.
    /// Pattern actions count too: without their pattern they fall back to a real click; a drag presses at its source.
    /// </summary>
    public static bool BlindPress(string action, bool hasElement, bool hasPoint) =>
        !hasElement && !hasPoint
        && action is "click" or "double_click" or "right_click" or "invoke" or "toggle" or "expand" or "collapse" or "select" or "drag";

    public static bool IsMessenger(ActionContext c) =>
        Messengers.Contains(c.App ?? "") || HostIn(c.Host, WebMessengers)
        || c.Host is null && Browsers.Contains(c.App ?? "") && c.WindowTitle is { } t && MessengerTitle().IsMatch(t);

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
