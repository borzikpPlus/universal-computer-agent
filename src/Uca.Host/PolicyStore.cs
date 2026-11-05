using System.Security.Cryptography;
using System.Text;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// %LOCALAPPDATA%\UCA\policy.json, watched live. Anything that runs as the user (Claude's own file tools included)
/// can edit the file, so new permissions take effect only after the user physically clicks "Разрешить" in the UCA
/// window; the approved content hash is remembered. Removing rules or the file applies at once — tightening is free.
/// </summary>
public sealed class PolicyStore : IDisposable
{
    public static readonly string File = Path.Combine(Paths.Data, "policy.json");
    static readonly string ApprovedFile = Path.Combine(Paths.Data, "policy.approved");

    readonly UiThread _ui;
    readonly Journal _journal;
    FileSystemWatcher? _watcher;
    System.Threading.Timer? _debounce;
    int _dialogOpen;
    volatile PolicyRules _active = PolicyRules.Empty;

    public PolicyStore(UiThread ui, Journal journal)
    {
        _ui = ui;
        _journal = journal;
    }

    public PolicyRules Active => _active;

    public void Start()
    {
        Directory.CreateDirectory(Paths.Data);
        _debounce = new System.Threading.Timer(_ => _ = LoadAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(Paths.Data, "policy.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler kick = (_, _) => _debounce.Change(500, Timeout.Infinite);
        _watcher.Changed += kick;
        _watcher.Created += kick;
        _watcher.Deleted += kick;
        _watcher.Renamed += (_, _) => _debounce.Change(500, Timeout.Infinite);
        _ = LoadAsync();
    }

    async Task LoadAsync()
    {
        try
        {
            if (!System.IO.File.Exists(File))
            {
                if (_active.Allow.Count > 0) Note(true, "policy.json removed: every R3 action asks again");
                _active = PolicyRules.Empty;
                return;
            }
            var json = await System.IO.File.ReadAllTextAsync(File);
            var hash = Hash(json);
            PolicyRules rules;
            try { rules = PolicyRules.Parse(json); }
            catch (UcaException ex)
            {
                Note(false, "policy.json rejected: " + ex.Message + " (previous rules stay in force)");
                return;
            }
            if (!Loosens(rules) || (System.IO.File.Exists(ApprovedFile) && (await System.IO.File.ReadAllTextAsync(ApprovedFile)).Trim() == hash))
            {
                Apply(rules, "policy.json loaded");
                return;
            }
            if (Interlocked.Exchange(ref _dialogOpen, 1) == 1) return;
            try
            {
                var answer = await _ui.ConfirmAsync("UCA: новые разрешения для агента",
                    rules.Describe() + "\n\nВсё остальное по-прежнему требует подтверждения. Файл: " + File, TimeSpan.FromMinutes(10));
                // The file may have changed while the dialog was open: what was approved is the content shown.
                if (answer == true && System.IO.File.Exists(File) && Hash(await System.IO.File.ReadAllTextAsync(File)) == hash)
                {
                    await System.IO.File.WriteAllTextAsync(ApprovedFile, hash);
                    Apply(rules, "approved by the user");
                }
                else if (answer == true) Note(false, "policy.json changed while the approval dialog was open; asking again");
                else Note(false, "new rules not approved by the user; previous rules stay in force");
            }
            finally { Interlocked.Exchange(ref _dialogOpen, 0); }
            var now = System.IO.File.Exists(File) ? Hash(await System.IO.File.ReadAllTextAsync(File)) : "";
            if (now != hash) _debounce?.Change(200, Timeout.Infinite);
        }
        catch (IOException) { _debounce?.Change(1000, Timeout.Infinite); } // file still being written
        catch (Exception ex) { Log.Error(ex, "policy load"); } // fire-and-forget: never fail silently
    }

    /// <summary>True when the new rules allow anything the active ones do not.</summary>
    bool Loosens(PolicyRules next) => next.Allow.Any(r => !_active.Allow.Contains(r));

    static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    /// <summary>Every change of what runs without asking is journaled (uca log / report show it).</summary>
    void Apply(PolicyRules rules, string why)
    {
        bool changed = !rules.Allow.SequenceEqual(_active.Allow);
        _active = rules;
        if (changed) Note(true, $"{why}; now in force: {rules.Describe().Replace('\n', ' ')}");
    }

    void Note(bool ok, string msg)
    {
        _journal.Write(new() { ["kind"] = "policy", ["ok"] = ok, ["msg"] = msg });
        Log.Write("policy: " + msg);
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
    }
}
