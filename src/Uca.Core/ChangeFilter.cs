using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// Which element-line changes a {changed:…} wait counts. A chat keeps moving on its own (a typing indicator, "5 min
/// ago" ticking over, the caret's focus, a progress bar): none of that is the reply the model waits for. Removals do
/// not count either, and an element the app re-created with an identical line (a provider with unstable RuntimeIds)
/// is the same element, not news.
/// </summary>
public static partial class ChangeFilter
{
    /// <summary>Lines of after (ids, in after's order) that are new or changed in a way that matters since before.</summary>
    /// <param name="role">Only lines of this role count (a chat reply: "text", a dialog: "button"…).</param>
    public static List<int> Significant(IReadOnlyDictionary<int, string> before, IReadOnlyDictionary<int, string> after, string? role = null)
    {
        var want = role is null ? null : Roles.Normalize(role);
        // Vanished lines by content: an "added" line equal to one of them is the old element under a new id.
        var vanished = new Dictionary<string, int>();
        foreach (var (id, line) in before)
            if (!after.ContainsKey(id)) vanished[Normalize(line)] = vanished.GetValueOrDefault(Normalize(line)) + 1;
        var result = new List<int>();
        foreach (var (id, line) in after)
        {
            if (want is not null && RoleOf(line) != want) continue;
            if (Noise(line)) continue;
            var now = Normalize(line);
            if (before.TryGetValue(id, out var old))
            {
                if (Normalize(old) != now && !TimeOnly(line)) result.Add(id);
                continue;
            }
            if (vanished.GetValueOrDefault(now) is > 0 and var n) { vanished[now] = n - 1; continue; }
            result.Add(id);
        }
        return result;
    }

    /// <summary>Roles whose lines change by themselves while an app works.</summary>
    static readonly HashSet<string> Restless = ["status", "progress"];

    /// <summary>State tokens that flip without the content changing: the caret moving, a selection, scrolling.</summary>
    static readonly HashSet<string> Flips = ["focus", "sel", "offscreen"];

    static bool Noise(string line)
    {
        if (Restless.Contains(RoleOf(line))) return true;
        var name = NameOf(line);
        if (name is null) return false;
        return Typing().IsMatch(name);
    }

    /// <summary>
    /// Nothing but a relative time ("5 min ago", "вчера"): an existing stamp re-rendering. Only for an element that was
    /// already there: a brand-new line saying just "today" may be the reply itself (a re-created stamp matches its
    /// vanished twin through Normalize instead).
    /// </summary>
    static bool TimeOnly(string line) => NameOf(line) is { } name && name.Trim().Length > 0 &&
        RelativeTime().Replace(name, "").Trim(' ', '.', ',', '·', '•', '-').Length == 0;

    /// <summary>The line without its id, flip-flags or relative times: what the user would see as the same.</summary>
    internal static string Normalize(string line)
    {
        int sp = line.IndexOf(' ');
        var body = sp > 0 && line[0] == 'e' ? line[(sp + 1)..] : line;
        int q = body.LastIndexOf('"');
        var head = q >= 0 ? body[..(q + 1)] : "";
        var tail = (q >= 0 ? body[(q + 1)..] : body).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !Flips.Contains(t));
        return RelativeTime().Replace(head, "~t") + " " + string.Join(' ', tail);
    }

    internal static string RoleOf(string line)
    {
        var parts = line.Split(' ', 3);
        return parts.Length > 1 ? parts[1] : "";
    }

    /// <summary>The quoted name: from the first quote to the first quote that ends a token.</summary>
    static string? NameOf(string line)
    {
        int q = line.IndexOf('"');
        if (q < 0) return null;
        for (int i = q + 1; i < line.Length; i++)
            if (line[i] == '"' && (i + 1 == line.Length || line[i + 1] == ' ')) return line[(q + 1)..i];
        return null;
    }

    [GeneratedRegex(@"(?:^|\s)(?:is |are )typing(?:\.\.\.|…)?$|\btyping(?:\.\.\.|…)$|печата(?:ет|ют)(?:\.\.\.|…)?$|набира(?:ет|ют)(?: сообщение)?(?:\.\.\.|…)?$|записыва(?:ет|ют) (?:аудио|голосовое|видео)\S*(?:\.\.\.|…)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Typing();

    [GeneratedRegex(@"\b\d+\s?(?:s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|wk|weeks?|mo|months?|y|yrs?|years?)\b(?:\s+ago)?|\b(?:an?|a few)\s(?:seconds?|minutes?|hours?|days?)\sago\b|\b(?:just now|yesterday|today)\b|\d+\s?(?:сек|с|мин|м|ч|час(?:а|ов)?|дн(?:я|ей)?|д|нед)\.?\s?назад|только что|вчера|сегодня",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeTime();
}
