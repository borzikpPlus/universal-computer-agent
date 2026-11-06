namespace Uca.Core;

public enum ChangeKind : byte { Shown, Hidden, Destroyed, DialogStart, DialogEnd, Name, Foreground, ShownTopmost }

/// <summary>
/// What a tool call changed on the screen by itself (P0.T3b): foreground changes, topmost windows shown, the cursor
/// moved. Counted only for a quiet call (no physical input from <see cref="QuietBeforeMs"/> before it to its end):
/// with the user at work their own clicks and switches cannot be told from UCA's.
/// </summary>
public static class CallProbe
{
    /// <summary>The user idle this long before the call: an app they launched or clicked is not still coming up.</summary>
    public const int QuietBeforeMs = 3000;

    public sealed record Summary(bool Quiet, int Foreground, int Topmost, bool CursorMoved);

    /// <param name="pids">Processes whose windows the call worked on: an app's own toast or a launch of the user's is not counted.</param>
    public static Summary Of(IReadOnlyList<ChangeTracker.Change> during, long startTick, long lastPhysicalInput,
        (int X, int Y) cursorStart, (int X, int Y) cursorEnd, IReadOnlySet<int> pids)
    {
        bool quiet = lastPhysicalInput < startTick - QuietBeforeMs;
        if (!quiet) return new(false, 0, 0, false);
        return new(true, during.Count(c => c.Kind == ChangeKind.Foreground && pids.Contains(c.Pid)),
            during.Count(c => c.Kind == ChangeKind.ShownTopmost && pids.Contains(c.Pid)), cursorStart != cursorEnd);
    }
}

/// <summary>
/// Window-level changes as they happen (P2.T6), between the snapshots that Δ lines compare: a typed ring of the last
/// <see cref="Capacity"/> events with a sequence number, and a version per top-level window that any of its events
/// bumps (what a snapshot cache checks, P2.T7). A session keeps a cursor, so each change reaches one Δ only: a dialog
/// that opened and closed between two calls, invisible to both snapshots, is reported once. Recorded on the events
/// thread: no allocation but a window's first version entry.
/// </summary>
public sealed class ChangeTracker
{
    public const int Capacity = 4096;

    public readonly record struct Change(long Seq, long Tick, ChangeKind Kind, long Hwnd, int Pid);

    readonly Change[] _ring = new Change[Capacity];
    readonly Dictionary<long, long> _versions = [];
    readonly Lock _lock = new();
    long _seq;

    /// <summary>The sequence number of the latest change (a new session's cursor starts here).</summary>
    public long Seq { get { lock (_lock) return _seq; } }

    public void Record(ChangeKind kind, long hwnd, int pid, long tick)
    {
        lock (_lock)
        {
            if (kind == ChangeKind.Destroyed) _versions.Remove(hwnd);
            else _versions[hwnd] = _versions.GetValueOrDefault(hwnd) + 1;
            // Title changes (terminal spinners, browsers) would fill the ring in minutes: they bump versions only.
            if (kind == ChangeKind.Name) return;
            long seq = ++_seq;
            _ring[seq % Capacity] = new Change(seq, tick, kind, hwnd, pid);
        }
    }

    /// <summary>Changes after the cursor were overwritten before it read them.</summary>
    public bool Lost(long cursor)
    {
        lock (_lock) return _seq - cursor > Capacity;
    }

    /// <summary>How often this window changed so far (0: never seen, or destroyed since).</summary>
    public long Version(long hwnd)
    {
        lock (_lock) return _versions.GetValueOrDefault(hwnd);
    }

    /// <summary>The changes after <paramref name="cursor"/> still in the ring (older ones were overwritten), oldest first.</summary>
    public List<Change> Since(long cursor)
    {
        lock (_lock)
        {
            var list = new List<Change>();
            for (long s = Math.Max(cursor + 1, _seq - Capacity + 1); s <= _seq; s++) list.Add(_ring[s % Capacity]);
            return list;
        }
    }

    /// <summary>
    /// Dialogs that opened after the cursor, closed again (a dialog end, hide or destroy of that window after its
    /// start) and are in neither snapshot: each window once, with its process. One still open that a snapshot does not
    /// list (it came up while the list was taken, or the list skips its kind) is not called closed.
    /// </summary>
    public static List<(long Hwnd, int Pid)> Transient(IReadOnlyList<Change> since, Func<long, bool> inPrev, Func<long, bool> inNow)
    {
        var result = new List<(long, int)>();
        foreach (var start in since.Where(c => c.Kind == ChangeKind.DialogStart && !inPrev(c.Hwnd) && !inNow(c.Hwnd)))
        {
            if (result.Any(r => r.Item1 == start.Hwnd)) continue;
            bool closed = since.Any(c => c.Hwnd == start.Hwnd && c.Seq > start.Seq
                                         && c.Kind is ChangeKind.DialogEnd or ChangeKind.Hidden or ChangeKind.Destroyed);
            if (closed) result.Add((start.Hwnd, start.Pid));
        }
        return result;
    }
}
