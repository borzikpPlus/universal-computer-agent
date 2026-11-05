using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// What a launch request will really start. Resolved once, before the risk gate, so the gate judges exactly what the
/// executor runs (a partial Start-menu match is judged as its entry's target, not as the word typed), and the slow
/// Start-menu enumeration never runs inside a burst while the user's input is held back.
/// </summary>
/// <param name="AppsFolder">Started through explorer.exe shell:AppsFolder (an AUMID or a Start-menu entry), which
/// takes no arguments; otherwise ShellExecute of <paramref name="Target"/> with <paramref name="Args"/>.</param>
/// <param name="Target">The path, link, command or AppsFolder id that starts.</param>
/// <param name="Entry">The Start-menu display name it was found under, if any.</param>
public sealed record LaunchPlan(bool AppsFolder, string Target, string? Args, string? Entry = null)
{
    /// <summary>Process-like name of what starts: the risk check's app and the window the launch waits for.</summary>
    public string App => Path.GetFileNameWithoutExtension(Target).ToLowerInvariant();

    /// <summary>What the risk gate judges: the target that starts and the arguments it really gets.</summary>
    public ActionContext Context() => new() { Action = "launch", App = App, Launch = Target, Text = Args };
}

public static partial class LaunchResolver
{
    /// <summary>
    /// Path or existing file, then link ("ms-settings:"), then AUMID ("Pkg!App"), then a bare name: an exact Start-menu
    /// name, a PATH command, a unique partial Start-menu match. A Start-menu entry given arguments runs the name as a
    /// command instead (AppsFolder cannot pass them). <paramref name="startMenu"/> is only called for bare names.
    /// </summary>
    public static LaunchPlan Resolve(string app, string? args, Func<IReadOnlyList<(string Name, string Path)>> startMenu,
        Func<string, string?> onPath, Func<string, string?> existingFile)
    {
        if (string.IsNullOrWhiteSpace(app)) throw new UcaException(ErrorCodes.BadArgs, "launch needs app");
        if (existingFile(app) is { } file) return new(false, file, args);
        if (app.IndexOfAny(['\\', '/']) >= 0 || Link().IsMatch(app)) return new(false, app, args);
        if (app.Contains('!')) return new(true, app, null);

        var apps = startMenu();
        var hit = apps.FirstOrDefault(a => a.Name.Equals(app, StringComparison.OrdinalIgnoreCase));
        var exe = onPath(app);
        if (hit.Name is null && exe is null)
        {
            var partial = apps.Where(a => a.Name.Contains(app, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count > 1)
                throw new UcaException(ErrorCodes.AmbiguousTarget, $"'{app}' matches several apps")
                {
                    Context = string.Join("; ", partial.Take(8).Select(a => a.Name)),
                };
            if (partial.Count == 1) hit = partial[0];
        }
        if (hit.Name is not null && args is null) return new(true, hit.Path, null, hit.Name);
        return new(false, exe ?? app, args);
    }

    // A protocol link with no spaces ("ms-settings:display", "mailto:a@b"); "Foo: Bar" stays a Start-menu name.
    [GeneratedRegex(@"^[a-z][a-z0-9+.\-]+:\S*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Link();
}
