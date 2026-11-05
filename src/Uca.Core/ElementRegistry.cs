namespace Uca.Core;

/// <summary>
/// One window's element ids (eN). An element keeps its id across snapshots for as long as its RuntimeId stays the
/// same; one the app re-created (new RuntimeId) can take its old id back through <see cref="Rebind"/>, so refs the
/// agent already holds keep working. TEl is the live element handle (a UIA element on Windows).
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
    }

    readonly Lock _lock = new();
    readonly Dictionary<string, int> _idsByRuntime = [];
    readonly Dictionary<int, Entry> _entries = [];
    int _nextId = 1;

    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Records el under its RuntimeId key (the key's earlier id, or the next free one) and stamps node.Id.</summary>
    public Entry Register(string runtimeKey, TEl el, ElementNode node)
    {
        lock (_lock)
        {
            if (!_idsByRuntime.TryGetValue(runtimeKey, out var id)) _idsByRuntime[runtimeKey] = id = _nextId++;
            node.Id = id;
            return _entries[id] = new Entry(el, node, runtimeKey);
        }
    }

    public Entry? Get(int id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id);
    }

    /// <summary>
    /// The element behind id is gone and hitId is its unique look-alike: hitId's entry moves to id (and its RuntimeId
    /// now maps to id), so the agent's ref keeps pointing at "the same" control.
    /// </summary>
    public Entry Rebind(int id, int hitId)
    {
        lock (_lock)
        {
            var hit = _entries[hitId];
            _entries.Remove(hitId);
            _idsByRuntime[hit.RuntimeKey] = id;
            hit.Node.Id = id;
            hit.Rebound = true;
            _entries[id] = hit;
            return hit;
        }
    }

    /// <summary>
    /// Before a new snapshot. Refs the agent got earlier stay usable (an action's follow-up read must not void them;
    /// Resolve refreshes or rebinds each one); only a huge registry is dropped. RuntimeId->id is kept, so elements
    /// seen again get their old ids back and new ones never reuse an id.
    /// </summary>
    public void Trim()
    {
        lock (_lock) if (_entries.Count > MaxEntries) _entries.Clear();
    }
}
