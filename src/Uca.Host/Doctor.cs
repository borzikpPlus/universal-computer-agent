using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using Uca.Core;

namespace Uca.Host;

/// <summary>
/// `uca doctor` (P3.T10a): whether the browser bridge works and what to do when it does not. Read-only: the native
/// host registration, the running daemon's attached extensions (bridge.json) and the Chromium profiles that have the
/// extension installed (their Preferences files, only the extension's own entry).
/// </summary>
static class Doctor
{
    public static int Run()
    {
        bool own = ConsoleWindow.Ensure();
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var bin = Path.Combine(Paths.Data, "bin");
        var ext = Path.Combine(bin, "extension");
        string? id = null;
        try { id = Install.ChromiumId(Path.Combine(ext, "manifest.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or KeyNotFoundException) { }
        bool daemon = EventWaitHandle.TryOpenExisting(Paths.StopEvent, out var ev);
        ev?.Dispose();
        var facts = new BridgeDoctor.Facts(
            id is null ? $"no installed extension in {ext}" : HostProblem(Path.Combine(bin, BinStore.Exe), id),
            daemon, AttachedNow(), id is null ? [] : Profiles(id), ext);
        var (state, lines) = BridgeDoctor.Diagnose(facts);
        foreach (var l in lines) Console.WriteLine(l);
        if (own)
        {
            Console.WriteLine("\nEnter — закрыть");
            Console.ReadLine();
        }
        return state == BridgeDoctor.State.Connected ? 0 : 1;
    }

    /// <summary>The first thing that keeps a browser from starting the native host, null when every registration is sound.</summary>
    static string? HostProblem(string exe, string chromiumId)
    {
        foreach (var key in Install.HostKeys)
        {
            var browser = key.Contains("Mozilla") ? "Firefox" : key.Contains("Chrome") ? "Chrome" : key.Contains("Edge") ? "Edge" : "Brave";
            using var k = Registry.CurrentUser.OpenSubKey(key);
            if (k?.GetValue("") is not string manifest) return $"not registered for {browser}";
            if (!File.Exists(manifest)) return $"{browser}: its manifest {manifest} is missing";
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                var path = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() : null;
                if (path is null || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                    return $"{browser}: it starts {path ?? "nothing"}, not {exe}";
                if (!File.Exists(path)) return $"{path} is missing";
                if (doc.RootElement.TryGetProperty("allowed_origins", out var origins)
                    && !origins.EnumerateArray().Any(o => o.GetString() == $"chrome-extension://{chromiumId}/"))
                    return $"{browser}: it does not allow the installed extension (id {chromiumId})";
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException) { return $"{browser}: unreadable manifest {manifest}"; }
        }
        return null;
    }

    /// <summary>The extensions attached to the running daemon, from the bridge.json it keeps; empty when that file is an older daemon's.</summary>
    static List<BridgeDoctor.Conn> AttachedNow()
    {
        try
        {
            var file = BrowserHub.StatusFile;
            if (!File.Exists(file)) return [];
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var r = doc.RootElement;
            int pid = r.GetProperty("pid").GetInt32();
            var started = r.GetProperty("started").GetString();
            using var p = Process.GetProcessById(pid);
            if (!string.Equals(p.ProcessName, "uca", StringComparison.OrdinalIgnoreCase) || BrowserHub.Stamp(p.StartTime) != started) return [];
            return [.. r.GetProperty("conns").EnumerateArray().Select(c => new BridgeDoctor.Conn(
                c.GetProperty("browser").GetString() ?? "browser", c.TryGetProperty("bridge", out var b) ? b.GetInt32() : 0))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
                                       or InvalidOperationException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            return []; // no daemon with that pid any more, or a torn file
        }
    }

    /// <summary>Chrome, Edge and Brave profiles that have the extension installed: where from, and whether it is turned off.</summary>
    static List<BridgeDoctor.Profile> Profiles(string id)
    {
        var list = new List<BridgeDoctor.Profile>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (browser, dir) in new[]
                 {
                     ("chrome", @"Google\Chrome\User Data"), ("msedge", @"Microsoft\Edge\User Data"), ("brave", @"BraveSoftware\Brave-Browser\User Data"),
                 })
        {
            var root = Path.Combine(local, dir);
            if (!Directory.Exists(root)) continue;
            foreach (var prof in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(prof);
                if (name != "Default" && !name.StartsWith("Profile ", StringComparison.Ordinal)) continue;
                // Unpacked extensions are kept in Secure Preferences by current versions, in Preferences by older ones.
                foreach (var file in new[] { "Secure Preferences", "Preferences" })
                    if (Entry(Path.Combine(prof, file), id) is { } e)
                    {
                        list.Add(new(browser, name, e.Path, e.Disabled));
                        break;
                    }
            }
        }
        return list;
    }

    static (string? Path, bool Disabled)? Entry(string file, string id)
    {
        if (!File.Exists(file)) return null;
        try
        {
            // The browser keeps the file open while it runs: read it shared, never lock it.
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("extensions", out var x) || !x.TryGetProperty("settings", out var settings)
                || !settings.TryGetProperty(id, out var e) || e.ValueKind != JsonValueKind.Object)
                return null;
            var path = e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            bool disabled = e.TryGetProperty("disable_reasons", out var dr)
                            && (dr.ValueKind == JsonValueKind.Number ? dr.GetInt32() != 0 : dr.ValueKind == JsonValueKind.Array && dr.GetArrayLength() > 0)
                            || e.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Number && st.GetInt32() == 0;
            return (path, disabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }
}
