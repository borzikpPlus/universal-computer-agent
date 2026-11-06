namespace Uca.Core;

/// <summary>
/// P1.T12: some apps switch into a screen-reader mode once an accessibility client reads them, and behave differently
/// for the user from then on (VS Code: "Screen Reader Optimized" in its status bar). On UCA's first read of such an app
/// per daemon run, a sign of it in the tree already read becomes one note for the agent to pass on. UCA never changes
/// the app's settings or the system's screen-reader flag.
/// </summary>
public static class ScreenReaderMode
{
    static readonly (string App, string Name, string[] Marks, string Off)[] Known =
    [
        ("code", "VS Code", ["Screen Reader Optimized", "Оптимизировано для средства чтения с экрана"], "editor.accessibilitySupport: off"),
    ];

    /// <summary>Whether this app is one to check (so the first read of others costs nothing).</summary>
    public static bool Watched(string app) => Known.Any(k => k.App == app);

    /// <summary>A tree this big is a whole read, not the partial one of a first Electron contact: its answer counts.</summary>
    public const int WholeTreeNodes = 200;

    public static string? Note(string app, ElementNode root)
    {
        // The status item itself (its exact name, as a control): the phrase in a chat or in search results is not it.
        foreach (var (a, name, marks, off) in Known)
            if (a == app && root.Descendants().Any(n => n.Role is "button" or "link" or "text"
                    && marks.Any(m => n.Name.Trim().Equals(m, StringComparison.OrdinalIgnoreCase))))
                return $"(note for the user: {name} shows screen-reader mode in its status bar; it may have switched to it because UI " +
                       $"Automation reads it, and behaves differently in it. They can turn it off ({off}); UCA never changes it.)\n";
        return null;
    }
}
