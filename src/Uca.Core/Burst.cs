namespace Uca.Core;

/// <summary>
/// What a burst has changed outside UCA and must undo: the user's window pinned TOPMOST, injected keys or buttons
/// still down, the agent's text on the clipboard. A crash in the middle would leave all of it behind.
/// </summary>
public sealed record BurstState(long Pinned, int PinnedPid, IReadOnlyList<ushort> Keys, bool Clipboard)
{
    public static readonly BurstState None = new(0, 0, [], false);
    public bool IsEmpty => Pinned == 0 && Keys.Count == 0 && !Clipboard;

    /// <summary>What is left once the window is unpinned and the keys released: only the user can fix the clipboard.</summary>
    public BurstState Leftover => Clipboard ? None with { Clipboard = true } : None;

    public string Serialize()
    {
        var sb = new System.Text.StringBuilder();
        if (Pinned != 0) sb.Append("pinned ").Append(Pinned).Append(' ').Append(PinnedPid).Append('\n');
        if (Keys.Count > 0) sb.Append("keys ").Append(string.Join(' ', Keys)).Append('\n');
        if (Clipboard) sb.Append("clipboard\n");
        return sb.ToString();
    }

    /// <summary>Tolerant: a torn or foreign line is skipped, never an exception during recovery.</summary>
    public static BurstState Parse(string text)
    {
        var s = None;
        foreach (var raw in text.Split('\n'))
        {
            var p = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "pinned" && p.Length == 3 && long.TryParse(p[1], out var h) && int.TryParse(p[2], out var pid))
                s = s with { Pinned = h, PinnedPid = pid };
            else if (p[0] == "keys")
                s = s with { Keys = [.. p.Skip(1).Select(k => ushort.TryParse(k, out var vk) ? vk : (ushort)0).Where(vk => vk != 0).Distinct()] };
            else if (p[0] == "clipboard") s = s with { Clipboard = true };
        }
        return s;
    }
}

/// <summary>
/// The burst-in-progress record, kept on disk at every change so a restarted daemon knows what the dead one left
/// behind. Best effort: a failed write never fails the action it describes.
/// </summary>
public sealed class BurstRecord(string? path)
{
    readonly Lock _gate = new();
    BurstState _s = BurstState.None;

    public BurstState State { get { lock (_gate) return _s; } }

    public void Pin(long hwnd, int pid) => Change(s => s with { Pinned = hwnd, PinnedPid = pid });
    public void Unpin(long hwnd) => Change(s => s.Pinned == hwnd ? s with { Pinned = 0, PinnedPid = 0 } : s);
    public void KeyDown(ushort vk) => Change(s => s.Keys.Contains(vk) ? s : s with { Keys = [.. s.Keys, vk] });
    public void KeyUp(ushort vk) => Change(s => s.Keys.Contains(vk) ? s with { Keys = [.. s.Keys.Where(k => k != vk)] } : s);
    public void ClipboardSwapped(bool swapped) => Change(s => s.Clipboard == swapped ? s : s with { Clipboard = swapped });
    /// <summary>Replaces the whole record and always writes it (recovery clears what the previous process left).</summary>
    public void Set(BurstState state) => Change(_ => state, force: true);

    public static BurstState Load(string path)
    {
        try { return File.Exists(path) ? BurstState.Parse(File.ReadAllText(path)) : BurstState.None; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return BurstState.None; }
    }

    void Change(Func<BurstState, BurstState> f, bool force = false)
    {
        lock (_gate)
        {
            var next = f(_s);
            if (ReferenceEquals(next, _s) && !force) return;
            _s = next;
            if (path is null) return;
            try
            {
                if (next.IsEmpty) { File.Delete(path); return; }
                // Write-then-rename: a crash during the write leaves the previous record, never half of one.
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, next.Serialize());
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>What to undo for a burst record: computed here, carried out by the Windows side.</summary>
public sealed record BurstRecovery(long Unpin, IReadOnlyList<ushort> KeyUps, bool ClipboardNote)
{
    /// <param name="pidOf">Owner process of a window, null when it no longer exists.</param>
    /// <param name="isTopmost">Whether a window is TOPMOST now.</param>
    /// <param name="isDown">Whether the system still holds a key or button down.</param>
    public static BurstRecovery Plan(BurstState s, Func<long, int?> pidOf, Func<long, bool> isTopmost, Func<ushort, bool> isDown)
    {
        // The handle may since belong to another window, and a window that is no longer topmost was released already:
        // unpinning either would clear a TOPMOST the user chose.
        long unpin = s.Pinned != 0 && pidOf(s.Pinned) == s.PinnedPid && isTopmost(s.Pinned) ? s.Pinned : 0;
        // Only keys UCA pressed, and only those still down: a stray key-up is input too.
        var ups = s.Keys.Where(isDown).ToList();
        return new BurstRecovery(unpin, ups, s.Clipboard);
    }
}

/// <summary>
/// Reporting what an action changed is evidence, not the action: once the action is done, a failure here must not
/// turn it into an error the model would "fix" by doing it again (a second sent message).
/// </summary>
public static class Evidence
{
    public const string Unavailable = "effects unavailable\n";

    public static async Task<string> Safe(Func<Task<string>> describe, Action<Exception>? log = null)
    {
        try { return await describe(); }
        catch (Exception ex) { return Failed(ex, log); }
    }

    public static string Safe(Func<string> describe, Action<Exception>? log = null)
    {
        try { return describe(); }
        catch (Exception ex) { return Failed(ex, log); }
    }

    static string Failed(Exception ex, Action<Exception>? log)
    {
        if (ex is not (UcaException or OperationCanceledException)) log?.Invoke(ex); // expected ones are not bugs
        return Unavailable;
    }
}

/// <summary>
/// The installed binaries and the previous set kept beside them (bin.prev), so `uca install --rollback` can bring
/// back the last version that worked. Files held open by a running process are renamed aside (Windows allows that).
/// </summary>
public static class BinStore
{
    public const string Exe = "uca.exe";
    const string Aside = ".old-";

    public static string Prev(string bin) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(bin)) + ".prev";

    /// <summary>Written beside bin.prev once the snapshot is complete: an interrupted one is a mix of two versions.</summary>
    public static string PrevComplete(string bin) => Prev(bin) + ".complete";

    /// <summary>
    /// Whether installing from src onto bin should first keep bin as bin.prev: not when src is bin (nothing changes)
    /// or bin.prev itself (the snapshot would overwrite the very files being installed), nor when bin is empty, nor
    /// when bin already holds this build (a reinstall would overwrite the real previous version with it).
    /// </summary>
    public static bool ShouldKeepPrevious(string src, string bin) =>
        !Same(src, bin) && !Same(src, Prev(bin)) && File.Exists(Path.Combine(bin, Exe)) && !Holds(bin, src);

    public static void KeepPrevious(string bin)
    {
        var done = PrevComplete(bin);
        File.Delete(done);
        Mirror(bin, Prev(bin), prune: true);
        File.WriteAllText(done, DateTime.Now.ToString("O"));
    }

    /// <summary>False, with nothing touched, when there is no complete previous version to go back to.</summary>
    public static bool Rollback(string bin)
    {
        var prev = Prev(bin);
        if (!File.Exists(PrevComplete(bin)) || !File.Exists(Path.Combine(prev, Exe))) return false;
        Mirror(prev, bin, prune: true);
        return true;
    }

    /// <summary>
    /// Whether every file of src is already in bin, same size and last-write time (File.Copy keeps the time): the
    /// same build installed again.
    /// </summary>
    static bool Holds(string bin, string src)
    {
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, f);
            if (Path.GetFileName(rel).Contains(Aside)) continue;
            FileInfo a = new(f), b = new(Path.Combine(bin, rel));
            if (!b.Exists || a.Length != b.Length || a.LastWriteTimeUtc != b.LastWriteTimeUtc) return false;
        }
        return true;
    }

    /// <summary>Copies from onto to; prune also removes what from does not have, so to becomes an exact copy.</summary>
    public static void Mirror(string from, string to, bool prune)
    {
        Directory.CreateDirectory(to);
        foreach (var old in Directory.EnumerateFiles(to, "*" + Aside + "*", SearchOption.AllDirectories))
            TryDelete(old);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, src);
            if (Path.GetFileName(rel).Contains(Aside)) continue; // a renamed-aside leftover is not part of any version
            wanted.Add(rel);
            var dst = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            try { File.Copy(src, dst, overwrite: true); }
            catch (IOException)
            {
                MoveAside(dst);
                File.Copy(src, dst);
            }
        }
        if (!prune) return;
        foreach (var dst in Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).ToList())
        {
            var rel = Path.GetRelativePath(to, dst);
            if (wanted.Contains(rel) || Path.GetFileName(rel).Contains(Aside)) continue;
            if (!TryDelete(dst)) MoveAside(dst);
        }
        foreach (var dir in Directory.EnumerateDirectories(to, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) try { Directory.Delete(dir); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void MoveAside(string path) => File.Move(path, path + Aside + DateTime.Now.Ticks);

    static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);
}
