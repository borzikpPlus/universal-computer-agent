namespace Uca.Core;

/// <summary>
/// Cache keyed by an id the OS reuses (window handles, process ids). Each entry remembers the generation it belongs
/// to (a window's owning PID, a process's start time): the same id with another generation is a miss, so a reused
/// id never inherits a dead object's data. Storing under a new generation replaces the stale entry.
/// </summary>
public sealed class ReuseSafeCache<TId, T>(int pruneAbove = 256) where TId : notnull
{
    readonly Lock _lock = new();
    readonly Dictionary<TId, (long Gen, T Value)> _map = [];

    public int Count { get { lock (_lock) return _map.Count; } }

    public bool TryGet(TId id, long gen, out T value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(id, out var e) && e.Gen == gen)
            {
                value = e.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    /// <summary>
    /// Stores a value. Past the size bound, ids <paramref name="alive"/> reports gone are dropped first; without
    /// a liveness check the cache starts over (every entry can be recomputed).
    /// </summary>
    public void Set(TId id, long gen, T value, Func<TId, bool>? alive = null)
    {
        lock (_lock)
        {
            if (_map.Count >= pruneAbove && !_map.ContainsKey(id))
            {
                if (alive is null) _map.Clear();
                else foreach (var k in _map.Keys.Where(k => !alive(k)).ToList()) _map.Remove(k);
            }
            _map[id] = (gen, value);
        }
    }

    /// <summary>The object behind the id is gone (window destroyed): forget every generation of it.</summary>
    public void Forget(TId id)
    {
        lock (_lock) _map.Remove(id);
    }
}

/// <summary>How a window's tree is read. Probe: first sight was big and slow, the visible walk is tried once.</summary>
public enum WalkPlan { Full, Visible, Probe }

/// <summary>
/// Decisions behind UiaService's snapshot strategy and the Chromium/Electron settle loop, kept here so they are
/// testable without a desktop.
/// </summary>
public static class SnapshotPolicy
{
    /// <summary>Nodes a never-settled Chromium/Electron tree must reach: fewer means it is still being built.</summary>
    public const int MinSettledNodes = 60;

    /// <summary>A settled tree that drops below this share of its settled size has collapsed (AutoDisableAccessibility).</summary>
    public const double CollapseRatio = 0.25;

    /// <summary>
    /// After the first full read, which is returned as is: first contact pays for one read only. Small or fast
    /// trees stay on full reads; a big slow one tries the visible walk on the next read.
    /// </summary>
    public static WalkPlan AfterFirstRead(long fullMs, int nodes) => fullMs < 200 || nodes < 1500 ? WalkPlan.Full : WalkPlan.Probe;

    /// <summary>The visible walk is kept only when clearly faster than the full read it replaces.</summary>
    public static WalkPlan AfterProbe(long fullMs, long visibleMs) => visibleMs < fullMs * 0.7 ? WalkPlan.Visible : WalkPlan.Full;

    /// <summary>
    /// Node count a read must reach to need no settle re-reads. Unknown window: <see cref="MinSettledNodes"/>.
    /// Settled before: a quarter of that count, so re-observing a settled window never sleeps unless its tree
    /// collapsed.
    /// </summary>
    public static int SettleTarget(int? settledNodes) =>
        settledNodes is int n ? (int)Math.Ceiling(n * CollapseRatio) : MinSettledNodes;

    public static bool NeedsSettle(int? settledNodes, int nodes) => nodes < SettleTarget(settledNodes);
}
