namespace Uca.Core;

/// <summary>
/// One window's element ids (eN). An element keeps its id across snapshots for as long as its RuntimeId stays the
/// same; one the app re-created (new RuntimeId) can take its old id back through <see cref="Rebind"/>, so refs the
/// agent already holds keep working. TEl is the live element handle (a UIA element on Windows).
/// Its lock is the window's own: a snapshot reads the app first, outside any lock (a slow provider can take seconds),
/// then hands the whole read to <see cref="Commit"/>, so one window's read never stalls another's (P2.T1).
/// </summary>
public sealed class ElementRegistry<TEl>
{
    /// <summary>Above this many entries the next snapshot drops them all, to bound memory.</summary>
    public const int MaxEntries = 20_000;

    public sealed class Entry(TEl el, ElementNode node, string runtimeKey)
    {
        public TEl El { get; set; } = el;
        public ElementNode Node { get; set; } = node;
        public string RuntimeKey { get; set; } = runtimeKey;
        public bool Rebound { get; set; }
        /// <summary>When a read last saw it (TickCount64).</summary>
        public long Seen { get; set; } = Environment.TickCount64;
    }

    /// <summary>One element a snapshot read, not yet given an id.</summary>
    public readonly record struct Seen(string RuntimeKey, TEl El, ElementNode Node);

    readonly Lock _lock = new();
    readonly Dictionary<string, int> _idsByRuntime = [];
    readonly Dictionary<int, Entry> _entries = [];
    int _nextId = 1;

    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Records el under its RuntimeId key (the key's earlier id, or the next free one) and stamps node.Id.</summary>
    public Entry Register(string runtimeKey, TEl el, ElementNode node)
    {
        lock (_lock) return RegisterLocked(runtimeKey, el, node);
    }

    Entry RegisterLocked(string runtimeKey, TEl el, ElementNode node)
    {
        if (!_idsByRuntime.TryGetValue(runtimeKey, out var id)) _idsByRuntime[runtimeKey] = id = _nextId++;
        node.Id = id;
        return _entries[id] = new Entry(el, node, runtimeKey);
    }

    /// <summary>
    /// Registers one snapshot's read at once (entries in read order). With <paramref name="trim"/> (a new snapshot),
    /// a huge registry is dropped first, in the same critical section, so a concurrent read cannot drop this one
    /// halfway. Below the cap refs the agent got earlier stay usable (an action's follow-up read must not void them;
    /// Resolve refreshes or rebinds each one). RuntimeId->id is always kept, so elements seen again get their old ids
    /// back and new ones never reuse an id.
    /// </summary>
    public List<Entry> Commit(IReadOnlyList<Seen> read, bool trim)
    {
        var entries = new List<Entry>(read.Count);
        lock (_lock)
        {
            if (trim && _entries.Count > MaxEntries) _entries.Clear();
            foreach (var s in read) entries.Add(RegisterLocked(s.RuntimeKey, s.El, s.Node));
        }
        return entries;
    }

    /// <summary>A resolved ref's fresh element: fill rewrites its node, serialized with this window's other writers.</summary>
    public void Refresh(Entry e, TEl fresh, Action<ElementNode> fill)
    {
        lock (_lock)
        {
            fill(e.Node);
            e.El = fresh;
        }
    }

    public Entry? Get(int id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id);
    }

    /// <summary>
    /// The nodes of the entries a read saw within <paramref name="maxAgeMs"/> that still hold a live handle (a copy,
    /// read under the lock): what the window showed lately, not every control it ever had.
    /// </summary>
    public List<ElementNode> Nodes(long maxAgeMs)
    {
        long since = Environment.TickCount64 - maxAgeMs;
        lock (_lock) return [.. _entries.Values.Where(e => e.El is not null && e.Seen >= since).Select(e => e.Node)];
    }

    /// <summary>
    /// Drops every live element handle; ids, nodes and RuntimeIds stay. An idle window's provider can then free what
    /// UCA held (thousands of COM references keep Chromium's accessibility tree alive). A released entry has a null El:
    /// the caller looks it up again by its RuntimeId, and the next snapshot refreshes it anyway. Returns how many.
    /// </summary>
    public int Release()
    {
        lock (_lock)
        {
            int n = 0;
            foreach (var e in _entries.Values)
                if (e.El is not null) { e.El = default!; n++; }
            return n;
        }
    }

    /// <summary>
    /// The element behind id is gone and hitId is its unique look-alike: hitId's entry moves to id (and its RuntimeId
    /// now maps to id), so the agent's ref keeps pointing at "the same" control.
    /// </summary>
    public Entry Rebind(int id, int hitId)
    {
        lock (_lock)
        {
            // The hit can be gone already: a call abandoned past its deadline may still commit to this window.
            if (!_entries.TryGetValue(hitId, out var hit))
                throw new UcaException(ErrorCodes.StaleRef, $"e{id} changed while it was looked up again; call observe");
            _entries.Remove(hitId);
            _idsByRuntime[hit.RuntimeKey] = id;
            hit.Node.Id = id;
            hit.Rebound = true;
            _entries[id] = hit;
            return hit;
        }
    }
}
