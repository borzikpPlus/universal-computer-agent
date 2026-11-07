using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Uca.Core;

namespace Uca.Host;

/// <summary>
/// `uca install`: copies the build to %LOCALAPPDATA%\UCA\bin (so rebuilding never fights a running daemon),
/// registers the native messaging host for Firefox/Chrome/Edge/Brave (HKCU only) and the MCP server in
/// Claude Code (user scope), and writes the uca-apps skill (P3.T12). `uca uninstall` reverses the registrations. Idempotent.
/// </summary>
static class Install
{
    const string HostName = "com.uca.bridge";
    const string FirefoxId = "uca@local";

    internal static readonly string[] HostKeys =
    [
        @"Software\Mozilla\NativeMessagingHosts\" + HostName,
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
    ];

    /// <summary>`install --rollback`: bin.prev (the version before the last install) goes back into bin.</summary>
    public static int Run(string[] args)
    {
        bool own = ConsoleWindow.Ensure(); // a GUI-subsystem exe: without this, a terminal shows none of the output below
        bool rollback = args.Contains("--rollback", StringComparer.OrdinalIgnoreCase);
        var bin = Path.Combine(Paths.Data, "bin");
        var exe = Path.Combine(bin, BinStore.Exe);
        var src = AppContext.BaseDirectory.TrimEnd('\\');
        // Run from the installed copy itself: copying a folder onto itself would rename its own files away.
        bool inPlace = string.Equals(Path.GetFullPath(src), Path.GetFullPath(bin), StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Paths.Data);
        File.WriteAllText(Paths.UpdatingFlag, DateTime.Now.ToString("O"));
        bool restored = false, kept = false;
        try
        {
            Program.Stop();
            if (rollback) restored = BinStore.Rollback(bin);
            else if (!inPlace)
            {
                // The version being replaced worked well enough to be installed: keep it for `install --rollback`.
                if (BinStore.ShouldKeepPrevious(src, bin))
                    try { BinStore.KeepPrevious(bin); kept = true; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The snapshot is a safety net, not the install: go ahead without it.
                        Console.WriteLine($"warning: previous version not kept ({ex.Message}); `install --rollback` may have nothing to restore");
                    }
                BinStore.Mirror(src, bin, prune: false);
            }
        }
        finally { File.Delete(Paths.UpdatingFlag); }
        if (rollback && !restored)
        {
            Console.WriteLine($"nothing to roll back to: no complete previous version in {BinStore.Prev(bin)}");
            Pause(own);
            return 1;
        }
        // Registrations are renewed below either way: the restored extension may carry another manifest key.
        Console.WriteLine(rollback ? $"rolled back: {BinStore.Prev(bin)} restored into {bin}"
                        : inPlace ? $"already in {bin}: files kept, registrations renewed"
                        : $"copied to {bin}" + (kept ? $" (previous version kept in {BinStore.Prev(bin)})" : ""));

        var ext = Path.Combine(bin, "extension");
        var chromiumId = ChromiumId(Path.Combine(ext, "manifest.json"));
        var nm = Path.Combine(Paths.Data, "native");
        Directory.CreateDirectory(nm);
        var ffManifest = Path.Combine(nm, HostName + ".firefox.json");
        var crManifest = Path.Combine(nm, HostName + ".chromium.json");
        WriteJson(ffManifest, new { name = HostName, description = "UCA browser bridge", path = exe, type = "stdio", allowed_extensions = new[] { FirefoxId } });
        WriteJson(crManifest, new { name = HostName, description = "UCA browser bridge", path = exe, type = "stdio", allowed_origins = new[] { $"chrome-extension://{chromiumId}/" } });
        foreach (var key in HostKeys)
        {
            using var k = Registry.CurrentUser.CreateSubKey(key);
            k.SetValue("", key.Contains("Mozilla") ? ffManifest : crManifest);
        }
        Console.WriteLine($"native host registered (Firefox id {FirefoxId}, Chromium id {chromiumId})");

        Claude("mcp remove uca -s user", quiet: true);
        var (ok, output) = Claude($"mcp add -s user uca -- \"{exe}\" mcp");
        Console.WriteLine(ok ? "Claude Code: MCP server 'uca' added (user scope); restart Claude Code sessions to load it"
                             : "Claude Code registration failed: " + output.Trim());
        foreach (var client in ClientsAsked(args))
            Console.WriteLine(RegisterClient(client, exe, ref ok));
        Console.WriteLine(WriteSkill());

        Console.WriteLine($"""

            Browser extension (one-time; optional: browsers also work without it, slower):
              Chrome/Edge/Brave: open chrome://extensions (edge://extensions), enable Developer mode,
                                 "Load unpacked" → {ext}
                                 It stays across browser restarts and reloads itself after later UCA updates
                                 (one loaded before this version needs one manual reload: ⟳ on its card).
              Firefox:           about:debugging#/runtime/this-firefox → "Load Temporary Add-on…" → {Path.Combine(ext, "manifest.json")}
                                 (temporary until Firefox restarts; a permanent install needs a Mozilla-signed XPI)
              Check it any time:  uca doctor
            """);
        Pause(own);
        return ok ? 0 : 1;
    }

    public static int Uninstall()
    {
        bool own = ConsoleWindow.Ensure();
        // Running Claude Code sessions still have a proxy: without this flag they would start the daemon again.
        try { File.WriteAllText(Paths.ExitFlag, DateTime.Now.ToString("O")); } catch (IOException) { }
        Program.Stop();
        foreach (var key in HostKeys) Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        Claude("mcp remove uca -s user", quiet: true);
        foreach (var (client, path) in ClientConfigs)
            try
            {
                if (File.Exists(path()) && McpClientConfig.WithoutServer(File.ReadAllText(path()), "uca") is { } rest)
                {
                    WriteKeepingCopy(path(), rest);
                    Console.WriteLine($"{client}: MCP server 'uca' removed from {path()}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                Console.WriteLine($"{client}: {path()} left as it is ({ex.Message})");
            }
        RemoveSkill();
        Console.WriteLine($"registrations removed; files kept in {Paths.Data}");
        Pause(own);
        return 0;
    }

    /// <summary>
    /// P5.T1: MCP clients besides Claude Code that `install --client &lt;name&gt;` registers UCA with (stdio), by the config
    /// file each one reads. Uninstall takes the entry out of every one that has it.
    /// </summary>
    static readonly Dictionary<string, Func<string>> ClientConfigs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-desktop"] = () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude_desktop_config.json"),
    };

    /// <summary>The names after each --client (repeatable).</summary>
    static List<string> ClientsAsked(string[] args) =>
        [.. args.Select((a, i) => (a, i)).Where(x => x.a.Equals("--client", StringComparison.OrdinalIgnoreCase) && x.i + 1 < args.Length)
               .Select(x => args[x.i + 1])];

    /// <returns>The line to print; <paramref name="ok"/> turns false on failure.</returns>
    static string RegisterClient(string client, string exe, ref bool ok)
    {
        if (!ClientConfigs.TryGetValue(client, out var path))
        {
            ok = false;
            return $"unknown --client {client}; supported: {string.Join(", ", ClientConfigs.Keys)}";
        }
        var file = path();
        try
        {
            var json = McpClientConfig.WithServer(File.Exists(file) ? File.ReadAllText(file) : null, "uca", exe, ["mcp"]);
            WriteKeepingCopy(file, json);
            return $"{client}: MCP server 'uca' written to {file}; restart {client} to load it";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            ok = false;
            return $"{client}: {file} left as it is, nothing written ({ex.Message})";
        }
    }

    /// <summary>The user's own file: the previous content stays next to it (.bak), and the new one replaces it in one move.</summary>
    static void WriteKeepingCopy(string file, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
        var tmp = file + ".uca-tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>Where Claude Code looks for user skills: ~/.claude/skills, or under CLAUDE_CONFIG_DIR when that is set.</summary>
    static string SkillFile() =>
        Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"),
            "skills", AppsSkill.Name, "SKILL.md");

    /// <summary>P3.T12: the uca-apps skill, rewritten on every install unless the user edited it (no marker line).</summary>
    static string WriteSkill()
    {
        var file = SkillFile();
        try
        {
            if (!AppsSkill.ShouldWrite(File.Exists(file) ? File.ReadAllText(file) : null))
                return $"skill {AppsSkill.Name}: {file} has your own edits, kept";
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            // Write-then-rename: a torn file would have no marker and count as the user's from then on.
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, AppsSkill.Render(typeof(Install).Assembly.GetName().Version?.ToString(3) ?? "0.1.0"));
            File.Move(tmp, file, overwrite: true);
            return $"skill {AppsSkill.Name} written to {file}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"skill {AppsSkill.Name} not written: {ex.Message}";
        }
    }

    /// <summary>Removes the generated skill (an edited one stays) and its folder when nothing else is in it.</summary>
    static void RemoveSkill()
    {
        var file = SkillFile();
        try
        {
            if (!File.Exists(file) || !AppsSkill.ShouldWrite(File.ReadAllText(file))) return;
            File.Delete(file);
            var dir = Path.GetDirectoryName(file)!;
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A console window opened just for this command would vanish with the output still unread.</summary>
    static void Pause(bool ownConsole)
    {
        if (!ownConsole) return;
        Console.WriteLine("\nEnter — закрыть");
        Console.ReadLine();
    }

    /// <summary>Chromium derives an unpacked extension's id from its public key: sha256 → first 16 bytes → 'a'..'p'.</summary>
    internal static string ChromiumId(string manifestPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var der = Convert.FromBase64String(doc.RootElement.GetProperty("key").GetString()!);
        var hash = SHA256.HashData(der);
        var sb = new StringBuilder(32);
        foreach (var b in hash.AsSpan(0, 16))
        {
            sb.Append((char)('a' + (b >> 4)));
            sb.Append((char)('a' + (b & 0xF)));
        }
        return sb.ToString();
    }

    static void WriteJson(string path, object o) =>
        File.WriteAllText(path, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true }));

    static (bool Ok, string Output) Claude(string args, bool quiet = false)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c claude " + args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            if (!quiet && p.ExitCode != 0) Console.WriteLine(output);
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }
}
