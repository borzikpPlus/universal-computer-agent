using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Uca.Host;

/// <summary>
/// `uca install`: copies the build to %LOCALAPPDATA%\UCA\bin (so rebuilding never fights a running daemon),
/// registers the native messaging host for Firefox/Chrome/Edge/Brave (HKCU only) and the MCP server in
/// Claude Code (user scope). `uca uninstall` reverses the registrations. Idempotent.
/// </summary>
static class Install
{
    const string HostName = "com.uca.bridge";
    const string FirefoxId = "uca@local";

    static readonly string[] HostKeys =
    [
        @"Software\Mozilla\NativeMessagingHosts\" + HostName,
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
    ];

    public static int Run()
    {
        bool own = ConsoleWindow.Ensure(); // a GUI-subsystem exe: without this, a terminal shows none of the output below
        var bin = Path.Combine(Paths.Data, "bin");
        var exe = Path.Combine(bin, "uca.exe");
        var src = AppContext.BaseDirectory.TrimEnd('\\');
        // Run from the installed copy itself: copying a folder onto itself would rename its own files away.
        bool inPlace = string.Equals(Path.GetFullPath(src), Path.GetFullPath(bin), StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Paths.Data);
        File.WriteAllText(Paths.UpdatingFlag, DateTime.Now.ToString("O"));
        try
        {
            Program.Stop();
            if (!inPlace) CopyDir(src, bin);
        }
        finally { File.Delete(Paths.UpdatingFlag); }
        Console.WriteLine(inPlace ? $"already in {bin}: files kept, registrations renewed" : $"copied to {bin}");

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

        Console.WriteLine($"""

            Browser extension (one-time):
              Chrome/Edge/Brave: open chrome://extensions (edge://extensions), enable Developer mode,
                                 "Load unpacked" → {ext}
              Firefox:           about:debugging#/runtime/this-firefox → "Load Temporary Add-on…" → {Path.Combine(ext, "manifest.json")}
                                 (temporary until Firefox restarts; a permanent install needs a Mozilla-signed XPI)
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
        Console.WriteLine($"registrations removed; files kept in {Paths.Data}");
        Pause(own);
        return 0;
    }

    /// <summary>A console window opened just for this command would vanish with the output still unread.</summary>
    static void Pause(bool ownConsole)
    {
        if (!ownConsole) return;
        Console.WriteLine("\nEnter — закрыть");
        Console.ReadLine();
    }

    /// <summary>Chromium derives an unpacked extension's id from its public key: sha256 → first 16 bytes → 'a'..'p'.</summary>
    static string ChromiumId(string manifestPath)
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

    /// <summary>Files held open by a running native host are renamed aside (Windows allows that) and replaced.</summary>
    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var old in Directory.EnumerateFiles(to, "*.old-*", SearchOption.AllDirectories))
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        foreach (var src in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(to, Path.GetRelativePath(from, src));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            try { File.Copy(src, dst, overwrite: true); }
            catch (IOException)
            {
                File.Move(dst, dst + ".old-" + DateTime.Now.Ticks);
                File.Copy(src, dst);
            }
        }
    }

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
