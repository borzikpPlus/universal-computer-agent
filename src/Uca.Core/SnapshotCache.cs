namespace Uca.Core;

/// <summary>
/// A window's last read, reused by the next observe of it (P2.T7) only while nothing can have changed it: at most
/// <see cref="TtlMs"/> old, no window-level change since (ChangeTracker version), no element event in it since
/// (watched Chromium/Firefox), and no action of UCA's on it since. Never used for acting, nor for changes:true or
/// full reads; the answer says it is cached and how old. The longer freshness the roadmap allows for windows a signal
/// spike rated high-trust (S5) is not done: that spike has not run.
/// </summary>
public sealed class SnapshotCache<T>(Func<long>? clock = null) where T : class
{
    public const int TtlMs = 2000;

    sealed record Entry(T Value, long Tick, int Pid, long Version);

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    readonly Dictionary<long, Entry> _entries = [];

    public void Put(long hwnd, int pid, long version, T value)
    {
        lock (_lock)
        {
            if (_entries.Count > 64) foreach (var k in _entries.Where(e => _clock() - e.Value.Tick > TtlMs).Select(e => e.Key).ToList()) _entries.Remove(k);
            _entries[hwnd] = new Entry(value, _clock(), pid, version);
        }
    }

    /// <summary>The cached read and its age, if it still stands; else null (and it is dropped).</summary>
    public (T Value, long AgeMs)? Get(long hwnd, int pid, long version, long lastSignal)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(hwnd, out var e)) return null;
            long now = _clock();
            if (now - e.Tick > TtlMs || e.Pid != pid || e.Version != version || lastSignal >= e.Tick)
            {
                _entries.Remove(hwnd);
                return null;
            }
            return (e.Value, now - e.Tick);
        }
    }

    /// <summary>UCA acted on the window (or it closed): its next read is live.</summary>
    public void Drop(long hwnd)
    {
        lock (_lock) _entries.Remove(hwnd);
    }
}
