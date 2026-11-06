namespace Uca.Core;

/// <summary>What the events thread should do with one process's element hooks.</summary>
public enum WatchVerdict : byte { None, Hook, Unhook }

/// <summary>
/// Which processes get element-level WinEvents (P1.T19) and when their elements last changed. Only Chromium/Electron
/// and Firefox raise them (C6); UCA watches at most <see cref="MaxWatched"/> of the processes it acts on, lets one go
/// after <see cref="IdleMs"/> without use, and pauses one that floods (over <see cref="StormRate"/> events a second for
/// <see cref="StormMs"/>) for <see cref="PauseMs"/>. The events thread installs and removes the hooks; this class only
/// decides, and is what effects settle on (<see cref="SettleClock"/>). OnEvent runs per event on that thread: no
/// allocation.
/// </summary>
public sealed class ElementWatch(Func<long>? clock = null)
{
    public const int MaxWatched = 6, IdleMs = 120_000, StormRate = 500, StormMs = 2000, PauseMs = 60_000;
    const long Never = long.MinValue / 2;

    sealed class Proc
    {
        public long Used, LastSignal = Never, PausedUntil = Never, Bucket, StormSince = Never;
        public int InBucket;
        public bool Hooked;
    }

    readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    readonly Lock _lock = new();
    readonly Dictionary<int, Proc> _procs = [];

    /// <summary>
    /// UCA acts on (or reads) a window of this element-signalling process: watched from now. Hook = install its hooks;
    /// Evict = another process to unhook to stay within MaxWatched (0 when none).
    /// </summary>
    public (WatchVerdict Verdict, int Evict) Use(int pid)
    {
        if (pid == 0) return (WatchVerdict.None, 0);
        lock (_lock)
        {
            long now = _clock();
            if (_procs.TryGetValue(pid, out var p))
            {
                p.Used = now;
                if (p.Hooked || now < p.PausedUntil) return (WatchVerdict.None, 0);
                p.Hooked = true;
                return (WatchVerdict.Hook, 0);
            }
            int evict = 0;
            if (_procs.Count >= MaxWatched)
            {
                evict = _procs.MinBy(kv => kv.Value.Used).Key; // the one used longest ago
                _procs.Remove(evict);
            }
            _procs[pid] = new Proc { Used = now, Hooked = true, Bucket = now };
            return (WatchVerdict.Hook, evict);
        }
    }

    /// <summary>
    /// One element event of a watched process. Unhook: it floods, pause it now (its hooks off for PauseMs). Events of a
    /// process not watched (a hook being removed) or paused are not signals.
    /// </summary>
    public WatchVerdict OnEvent(int pid)
    {
        lock (_lock)
        {
            if (!_procs.TryGetValue(pid, out var p) || !p.Hooked) return WatchVerdict.None;
            long now = _clock();
            if (now - p.Bucket >= 1000)
            {
                // The second that ended: a flood continues the storm, anything less ends it; a silent second too.
                bool stormy = p.InBucket > StormRate && now - p.Bucket < 2000;
                p.StormSince = stormy ? (p.StormSince == Never ? p.Bucket : p.StormSince) : Never;
                p.Bucket = now;
                p.InBucket = 0;
            }
            p.InBucket++;
            p.LastSignal = now;
            // The current second floods too and the storm has lasted StormMs: off for a while.
            if (p.StormSince != Never && p.InBucket > StormRate && now - p.StormSince >= StormMs)
            {
                p.Hooked = false;
                p.PausedUntil = now + PauseMs;
                p.StormSince = Never;
                return WatchVerdict.Unhook;
            }
            return WatchVerdict.None;
        }
    }

    /// <summary>Housekeeping (1 Hz on the events thread): processes to unhook (unused for IdleMs) and to hook again (pause over, still in use).</summary>
    public (List<int> Unhook, List<int> Hook) Tick()
    {
        var unhook = new List<int>();
        var hook = new List<int>();
        lock (_lock)
        {
            long now = _clock();
            foreach (var (pid, p) in _procs.ToList())
            {
                if (now - p.Used >= IdleMs)
                {
                    if (p.Hooked) unhook.Add(pid);
                    _procs.Remove(pid);
                }
                else if (!p.Hooked && now >= p.PausedUntil)
                {
                    p.Hooked = true;
                    p.Bucket = now;
                    p.InBucket = 0;
                    hook.Add(pid);
                }
            }
        }
        return (unhook, hook);
    }

    /// <summary>When an element of this process last changed (by its events); long.MinValue/2 when never or not watched.</summary>
    public long LastSignal(int pid)
    {
        lock (_lock) return _procs.TryGetValue(pid, out var p) ? p.LastSignal : Never;
    }

    /// <summary>Its element events are on now: effects may settle on them.</summary>
    public bool Hooked(int pid)
    {
        lock (_lock) return _procs.TryGetValue(pid, out var p) && p.Hooked;
    }
}

/// <summary>
/// How long the effects of an action wait for the UI to react (P1.T7). With element events (a hooked Chromium/Firefox
/// process): until the first signal within <see cref="FirstSignalMs"/> is followed by <see cref="QuietMs"/> of quiet,
/// at most <see cref="CapMs"/>; without a signal by then, nothing is coming. Others (Qt, XAML, Win32): the fixed
/// <see cref="PlainMs"/> as before.
/// </summary>
public static class SettleClock
{
    public const int PlainMs = 150, FirstSignalMs = 150, QuietMs = 100, CapMs = 600;

    /// <summary>Milliseconds still to wait (0: settled).</summary>
    /// <param name="lastSignal">The process's last element event (ElementWatch.LastSignal).</param>
    public static int Remaining(bool signals, long actedAt, long now, long lastSignal)
    {
        long elapsed = now - actedAt;
        if (!signals) return (int)Math.Max(0, PlainMs - elapsed);
        if (elapsed >= CapMs) return 0;
        if (lastSignal < actedAt) return (int)Math.Max(0, FirstSignalMs - elapsed); // no reaction yet
        long quiet = now - lastSignal;
        return quiet >= QuietMs ? 0 : (int)Math.Min(QuietMs - quiet, CapMs - elapsed);
    }
}
