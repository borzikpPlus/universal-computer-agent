namespace Uca.Core;

/// <summary>
/// P3.T10a: the browser bridge's state for `uca doctor`. The route is Chrome/Edge/Brave "Load unpacked" from the
/// installed extension folder (persistent; the user chose it 2026-11-05); Firefox only takes it as a temporary add-on.
/// Connected: an extension speaking this UCA's <see cref="Protocol"/> is attached now. Stale: one is attached or
/// installed but older (or loaded from another folder). Missing: none is attached or installed.
/// </summary>
public static class BridgeDoctor
{
    /// <summary>
    /// The bridge protocol this UCA speaks; extension/background.js sends the same number in its hello. Bump both
    /// whenever the extension changes: an older one asks to be reloaded.
    /// </summary>
    public const int Protocol = 11;

    public enum State { Connected, Stale, Missing }

    /// <param name="Bridge">The protocol the attached extension said it speaks (0: an extension older than the number).</param>
    public sealed record Conn(string Browser, int Bridge);

    /// <summary>The extension as a Chromium browser profile has it installed (its Preferences files).</summary>
    public sealed record Profile(string Browser, string Name, string? Path, bool Disabled);

    /// <param name="HostProblem">Why the native host is not usable (not registered, manifest missing, wrong exe), null when it is.</param>
    /// <param name="Conns">The extensions attached now, from the running daemon; empty when it is not running.</param>
    public sealed record Facts(string? HostProblem, bool DaemonRunning, IReadOnlyList<Conn> Conns, IReadOnlyList<Profile> Profiles,
        string ExtensionDir);

    /// <summary>The settings page of a Chromium browser's extensions.</summary>
    public static string Page(string browser) => browser switch
    {
        "msedge" or "edge" => "edge://extensions",
        "brave" => "brave://extensions",
        _ => "chrome://extensions",
    };

    public static (State State, List<string> Lines) Diagnose(Facts f)
    {
        var lines = new List<string>();
        var states = new List<State>();
        if (f.HostProblem is { } hp) lines.Add($"native host: {hp} → run `uca install`");
        else lines.Add("native host: registered");
        lines.Add(f.DaemonRunning ? "daemon: running" : "daemon: not running (it starts with the first Claude Code session that uses UCA)");

        var conns = f.DaemonRunning ? f.Conns : [];
        var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in conns)
        {
            connected.Add(c.Browser);
            if (c.Bridge == Protocol)
            {
                lines.Add($"{c.Browser}: connected");
                states.Add(State.Connected);
            }
            else if (c.Bridge < Protocol)
            {
                lines.Add($"{c.Browser}: connected, but the extension is out of date (bridge {c.Bridge}, this UCA speaks {Protocol}): " +
                          $"reload it in {Page(c.Browser)} (UCA Browser Bridge → ⟳)");
                states.Add(State.Stale);
            }
            else
            {
                lines.Add($"{c.Browser}: connected, but the extension is newer than this UCA (bridge {c.Bridge}): run `uca install` from the current build");
                states.Add(State.Stale);
            }
        }

        foreach (var p in f.Profiles)
        {
            var where = $"{p.Browser} ({p.Name})";
            if (p.Path is null || !SamePath(p.Path, f.ExtensionDir))
            {
                lines.Add($"{where}: loaded from another folder ({p.Path ?? "unknown"}): remove it in {Page(p.Browser)} and Load unpacked {f.ExtensionDir}");
                states.Add(State.Stale);
            }
            else if (p.Disabled)
            {
                lines.Add($"{where}: installed but disabled: turn it on in {Page(p.Browser)}");
                states.Add(State.Missing);
            }
            else if (!connected.Contains(p.Browser))
                lines.Add($"{where}: installed; not connected now (the browser is closed, or the daemon is not running)");
        }

        if (conns.Count == 0 && f.Profiles.Count == 0)
        {
            lines.Add($"extension: not installed. Chrome/Edge/Brave: open chrome://extensions (edge://extensions), turn on Developer mode, Load unpacked {f.ExtensionDir}");
            states.Add(State.Missing);
        }
        if (!connected.Contains("firefox"))
            lines.Add("firefox: only as a temporary add-on (about:debugging → Load Temporary Add-on; gone when Firefox restarts)");

        var state = f.HostProblem is not null ? State.Missing
            : states.Contains(State.Connected) ? State.Connected
            : states.Contains(State.Stale) ? State.Stale
            : State.Missing;
        lines.Insert(0, "bridge: " + state.ToString().ToLowerInvariant() + (state == State.Missing ? " (browsers still work through UI Automation, slower)" : ""));
        return (state, lines);
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The daemon asks an attached extension to reload itself (it then picks up the files installed since) when it is
    /// older than this UCA, at most <see cref="ReloadAsks"/> times per browser brand in <see cref="ReloadEveryMs"/>: one
    /// whose folder holds old files too would otherwise reload forever. Several asks, not one: each profile of that
    /// brand runs an extension of its own, and nothing it says tells the profiles apart.
    /// </summary>
    /// <param name="askedTicks">When this brand was asked before (oldest first; the caller drops the expired ones).</param>
    public static bool ShouldAskReload(int bridge, IReadOnlyCollection<long> askedTicks, long now) =>
        bridge < Protocol && askedTicks.Count(t => now - t < ReloadEveryMs) < ReloadAsks;

    public const int ReloadEveryMs = 600_000, ReloadAsks = 4;
}
