using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// What an R3 approval was given for, and the check right before the action that it still holds. The user may take
/// minutes to decide; meanwhile a new message can switch the chat, the tab can navigate, the element can be replaced.
/// An approval covers only the context the dialog showed: a different one is refused as CONFIRMATION_STALE and asked
/// anew, never carried over. When unsure it counts as changed.
/// </summary>
public static partial class ConfirmContext
{
    /// <summary>
    /// Null while the approval still holds, else what changed. <paramref name="now"/> is <paramref name="approved"/> with
    /// the facts re-read from the screen; the action's own arguments (keys, text) are the same by construction.
    /// The verdict is compared too, so the action is never run under a judgement the user did not see.
    /// </summary>
    public static string? Stale(ActionContext approved, ActionContext now, string? approvedUrl = null, string? nowUrl = null)
    {
        if (!string.Equals(approved.App, now.App, StringComparison.OrdinalIgnoreCase)) return Changed("app", approved.App, now.App);
        if (!string.Equals(approved.Host, now.Host, StringComparison.OrdinalIgnoreCase)) return Changed("site", approved.Host, now.Host);
        // The whole address, query included: watch?v=A and watch?v=B are different videos to comment under. The message
        // is journaled, so it names no address: paths and fragments carry chat ids and OAuth tokens (#access_token=…).
        if (approvedUrl != nowUrl) return "the page address changed (same site)";
        if (Title(approved.WindowTitle) != Title(now.WindowTitle)) return Changed("window title", approved.WindowTitle, now.WindowTitle);
        if (approved.Role != now.Role || approved.Name != now.Name)
            return Changed("target", $"{approved.Role} \"{approved.Name}\"", $"{now.Role} \"{now.Name}\"");
        if (approved.TargetIsPassword != now.TargetIsPassword) return "the target turned into or out of a password field";
        var (was, is_) = (RiskClassifier.Classify(approved), RiskClassifier.Classify(now));
        if (was.Risk != is_.Risk || was.Kind != is_.Kind) return $"the action now reads as {is_.Risk} {is_.Kind}: {is_.Reason}";
        return null;
    }

    static string Changed(string what, string? was, string? now) =>
        $"the {what} changed (approved: \"{Format.Clip(was ?? "", 60)}\", now: \"{Format.Clip(now ?? "", 60)}\")";

    /// <summary>
    /// A window title without the noise that changes on its own while the user decides: unread counters at either end
    /// ("(3) WhatsApp", "Telegram (12)") and an unsaved-changes mark ("*notes.txt"). A counter inside the title stays:
    /// "Report (2).docx" and "Report (3).docx" are different files.
    /// </summary>
    public static string Title(string? title) => title is null ? "" : TitleNoise().Replace(title, "").Trim();

    /// <summary>
    /// The window title names only the app ("Telegram", "(3) WhatsApp"): it does not show the open chat, so a chat
    /// switch changes nothing the re-check can read (the conversation header is not read yet).
    /// </summary>
    public static bool TitleIsJustTheApp(string? title, string? app)
    {
        var t = Title(title);
        return t.Length == 0 || app is not null && app.StartsWith(t, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^\s*(?:[*●•]\s*)?(?:[(\[]\d+\+?[)\]]\s*)?|\s*[(\[]\d+\+?[)\]]\s*$")]
    private static partial Regex TitleNoise();

    /// <summary>
    /// The page address as the dialog shows it: scheme, host, path and fragment (web messengers keep the open chat there,
    /// web.telegram.org/a/#-100…). The query is only marked: it can be long or carry tokens.
    /// </summary>
    public static string? Address(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        return u.GetLeftPart(UriPartial.Path) + (u.Query.Length > 1 ? "?…" : "") + u.Fragment;
    }
}
