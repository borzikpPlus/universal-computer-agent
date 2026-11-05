namespace Uca.Core;

/// <summary>
/// Where a call runs. <see cref="Queue"/> orders calls: one at a time, first come first served (a window, or a whole
/// Qt process, whose UI thread answers every window). <see cref="Process"/> is what one hung call quarantines.
/// </summary>
public readonly record struct ExecKey(long Queue, long Process)
{
    /// <summary>
    /// Qt answers UI Automation for all its windows on one UI thread, so its windows share the process's queue (negative,
    /// so it never meets a window handle). A window without an owner (gone) gets its own pseudo process, so a hang
    /// there never quarantines every other dead window.
    /// </summary>
    public static ExecKey ForWindow(long hwnd, long pid, string windowClass)
    {
        long process = pid != 0 ? pid : -hwnd;
        return windowClass.StartsWith("Qt", StringComparison.Ordinal) && pid != 0 ? new(-pid, process) : new(hwnd, process);
    }
}

/// <summary>Counters for diagnostics and tests. Threads = Live + Stuck, never above workers + maxAbandoned.</summary>
public readonly record struct ExecutorStats(int Live, int Stuck, int Threads, int Queued, int Quarantined);

/// <summary>
/// Dedicated worker threads for calls into other processes that may never return (a hung UI Automation provider).
/// Per key: FIFO, one call in flight. Every call has a deadline: one that expires while queued fails with APP_BUSY
/// naming the call ahead of it (never TIMEOUT, which callers read as "condition not met"); one that expires while
/// running abandons its worker (the call cannot be interrupted), fails with APP_HUNG and quarantines the process, so
/// later calls into it fail fast instead of piling up threads, until every hung call of that process has returned.
/// There is no early lift (a ping can be answered while the provider stays stuck): a process can only hold the
/// workers that were already running its calls when it hung, never one more per retry. An abandoned worker is
/// replaced while fewer than maxAbandoned extra threads exist; past that the pool shrinks, and with no live worker
/// left calls fail at once. A call made from inside a worker (a snapshot that resolves a ref) runs inline under the
/// outer deadline.
/// </summary>
public sealed class KeyedExecutor
{
    sealed class Item(KeyedExecutor owner, long id, string what, ExecKey key, Func<object?> work)
    {
        public readonly KeyedExecutor Owner = owner;
        public readonly long Id = id;
        public readonly string What = what;
        public readonly ExecKey Key = key;
        public readonly Func<object?> Work = work;
        public readonly TaskCompletionSource<object?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int State; // 0 queued, 1 running, 2 finished
        public volatile bool Expired;
        public long StartedAt;
        public Worker? Worker;
        public Timer? Timer;
        public override string ToString() => $"call #{Id} {What}";
    }

    sealed class Worker { public Item? Current; public bool Stuck; }

    sealed class Lane(ExecKey key)
    {
        public readonly ExecKey Key = key;
        public readonly LinkedList<Item> Queue = new();
        public Item? Running;
        public bool Ready;
    }

    [ThreadStatic] static Item? t_item;

    readonly object _gate = new();
    readonly Dictionary<ExecKey, Lane> _lanes = [];
    readonly Queue<Lane> _ready = new();
    readonly HashSet<Worker> _live = [], _stuck = [];
    readonly Dictionary<long, Item> _quarantine = [];
    readonly int _workers, _maxAbandoned;
    readonly string _name;
    readonly Action<Thread>? _configure;
    long _nextId, _threadNo;

    /// <param name="configure">Called on each new thread before it starts (apartment, priority).</param>
    public KeyedExecutor(int workers, int maxAbandoned, string name, Action<Thread>? configure = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workers, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAbandoned);
        (_workers, _maxAbandoned, _name, _configure) = (workers, maxAbandoned, name, configure);
        lock (_gate) for (int i = 0; i < workers; i++) Spawn();
    }

    /// <summary>True on a worker whose current call passed its deadline: long walks stop early to free the thread.</summary>
    public static bool CurrentExpired => t_item?.Expired == true;

    /// <summary>True when called from one of this executor's workers (a nested call runs inline).</summary>
    public bool OnWorker => t_item?.Owner == this;

    /// <summary>Our calls running in <paramref name="process"/> now, and whether a hung call quarantines it.</summary>
    public (int Running, bool Quarantined) Load(long process)
    {
        lock (_gate) return (_lanes.Values.Count(l => l.Running?.Key.Process == process), _quarantine.ContainsKey(process));
    }

    public ExecutorStats Stats
    {
        get
        {
            lock (_gate) return new(_live.Count, _stuck.Count, _live.Count + _stuck.Count, _lanes.Values.Sum(l => l.Queue.Count), _quarantine.Count);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a worker and blocks until it returns, fails or misses its deadline. It blocks on
    /// the completion source itself, not on an async wrapper whose continuation would first need a pool thread.
    /// </summary>
    public T Run<T>(ExecKey key, string what, TimeSpan deadline, Func<T> work) =>
        t_item?.Owner == this ? work() : (T)Enqueue(key, what, deadline, () => work()).Done.Task.GetAwaiter().GetResult()!;

    public async Task<T> RunAsync<T>(ExecKey key, string what, TimeSpan deadline, Func<T> work)
    {
        if (t_item?.Owner == this) return work();
        return (T)(await Enqueue(key, what, deadline, () => work()).Done.Task.ConfigureAwait(false))!;
    }

    Item Enqueue(ExecKey key, string what, TimeSpan deadline, Func<object?> work)
    {
        Item item;
        lock (_gate)
        {
            if (_quarantine.TryGetValue(key.Process, out var q)) throw Quarantined(what, q);
            if (_live.Count == 0)
                throw new UcaException(ErrorCodes.AppHung,
                    $"{what}: all {_stuck.Count} worker threads are stuck in apps that stopped answering ({string.Join(", ", _stuck.Select(w => w.Current))}); retry once they recover", retryable: true);
            item = new Item(this, ++_nextId, what, key, work);
            if (!_lanes.TryGetValue(key, out var lane)) _lanes[key] = lane = new Lane(key);
            lane.Queue.AddLast(item);
            MakeReady(lane);
            item.Timer = new Timer(static s => { var it = (Item)s!; it.Owner.Expire(it); }, item, deadline, Timeout.InfiniteTimeSpan);
        }
        return item;
    }

    static UcaException Quarantined(string what, Item q) => new(ErrorCodes.AppHung,
        $"{what}: the app stopped answering ({q} hung {Environment.TickCount64 - q.StartedAt} ms ago); retry after it recovers", retryable: true);

    // ---- Workers (all under _gate) -------------------------------------------------------------------------------

    void Spawn()
    {
        var w = new Worker();
        _live.Add(w);
        var t = new Thread(() => Loop(w)) { IsBackground = true, Name = $"{_name}-{++_threadNo}" };
        _configure?.Invoke(t);
        t.Start();
    }

    void MakeReady(Lane lane)
    {
        if (lane.Ready || lane.Running is not null || lane.Queue.Count == 0) return;
        lane.Ready = true;
        _ready.Enqueue(lane);
        Monitor.PulseAll(_gate);
    }

    void Loop(Worker w)
    {
        while (true)
        {
            Item item;
            lock (_gate)
            {
                Lane lane;
                while (true)
                {
                    while (_ready.Count == 0) Monitor.Wait(_gate);
                    lane = _ready.Dequeue();
                    lane.Ready = false;
                    if (lane.Queue.Count > 0 && lane.Running is null) break; // its calls expired while it waited
                }
                item = lane.Queue.First!.Value;
                lane.Queue.RemoveFirst();
                lane.Running = item;
                (item.State, item.Worker, item.StartedAt, w.Current) = (1, w, Environment.TickCount64, item);
            }

            object? result = null;
            Exception? error = null;
            t_item = item;
            try { result = item.Work(); }
            catch (Exception ex) { error = ex; }
            t_item = null;

            bool exit = false;
            lock (_gate)
            {
                item.State = 2;
                item.Timer?.Dispose();
                w.Current = null;
                if (w.Stuck)
                {
                    // The hung call came back: the app answers again once its last hung call is back. Rejoin the
                    // pool if it shrank, else leave.
                    _stuck.Remove(w);
                    w.Stuck = false;
                    if (!_stuck.Any(o => o.Current?.Key.Process == item.Key.Process)) _quarantine.Remove(item.Key.Process);
                    if (_live.Count < _workers) _live.Add(w);
                    else exit = true;
                }
                else if (_lanes.TryGetValue(item.Key, out var lane) && lane.Running == item)
                {
                    lane.Running = null;
                    if (lane.Queue.Count == 0) _lanes.Remove(item.Key);
                    else MakeReady(lane);
                }
            }
            if (error is null) item.Done.TrySetResult(result);
            else item.Done.TrySetException(error);
            if (exit) return;
        }
    }

    void Expire(Item item)
    {
        Exception fail;
        var dropped = new List<Item>();
        lock (_gate)
        {
            if (item.State == 2) return;
            item.Expired = true;
            _lanes.TryGetValue(item.Key, out var lane);
            if (item.State == 0)
            {
                lane!.Queue.Remove(item);
                if (lane.Queue.Count == 0 && lane.Running is null) _lanes.Remove(item.Key);
                var ahead = lane.Running is { } r ? $"{r}, running for {Environment.TickCount64 - r.StartedAt} ms" : "earlier calls";
                fail = new UcaException(ErrorCodes.AppBusy, $"{item.What}: still queued behind {ahead} at its deadline", retryable: true);
            }
            else
            {
                // Running past its deadline: the provider holds the thread. Give the thread up, free the lane,
                // and fail fast everything else queued for that process.
                var w = item.Worker!;
                _live.Remove(w);
                _stuck.Add(w);
                w.Stuck = true;
                if (lane is not null && lane.Running == item)
                {
                    lane.Running = null;
                    if (lane.Queue.Count == 0) _lanes.Remove(item.Key);
                }
                _quarantine.TryAdd(item.Key.Process, item); // the first hung call names the quarantine
                foreach (var l in _lanes.Values.Where(l => l.Key.Process == item.Key.Process).ToList())
                {
                    foreach (var d in l.Queue) d.State = 2; // their own timers find them finished
                    dropped.AddRange(l.Queue);
                    l.Queue.Clear();
                    if (l.Running is null) _lanes.Remove(l.Key);
                }
                if (_live.Count + _stuck.Count < _workers + _maxAbandoned) Spawn();
                fail = new UcaException(ErrorCodes.AppHung,
                    $"{item.What}: the app did not answer within its deadline ({item} abandoned after {Environment.TickCount64 - item.StartedAt} ms); observe before retrying", retryable: true);
            }
        }
        item.Timer?.Dispose();
        item.Done.TrySetException(fail);
        foreach (var d in dropped)
        {
            d.Timer?.Dispose();
            d.Done.TrySetException(Quarantined(d.What, item));
        }
    }
}
