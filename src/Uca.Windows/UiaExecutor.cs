using System.Collections.Concurrent;
using Uca.Core;

namespace Uca.Windows;

/// <summary>
/// UI Automation reads run on a few dedicated MTA threads instead of the thread pool: a hung provider then holds one
/// known thread with a deadline, not an ever-growing number of pool threads, and its process is quarantined (APP_HUNG
/// fast) until the stuck call returns or the app answers a ping again. Calls queue per window, or per process for Qt
/// (one UI thread answers all its windows), so one slow app never delays reads of another. Before a read is queued,
/// the window is probed on the caller's thread (P2.T2b): hung fails fast, busy backs off there without holding a worker.
/// </summary>
public sealed class UiaExecutor
{
    /// <summary>
    /// Generous on purpose: each UIA round trip already times out after 3 s (process-wide TransactionTimeout), and
    /// passing this deadline quarantines the app, so only a read that is truly stuck should reach it.
    /// </summary>
    public static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(10);

    /// <summary>How long a busy app is waited for before APP_BUSY; it comes off <see cref="ReadDeadline"/>.</summary>
    public static readonly TimeSpan BusyBudget = TimeSpan.FromSeconds(2);

    readonly KeyedExecutor _exec;
    // Last admitted window per process: the health probe pings it to lift that process's quarantine early.
    readonly ConcurrentDictionary<long, nint> _probeWindow = new();

    public UiaExecutor() => _exec = new(workers: 3, maxAbandoned: 4, name: "uca-uia",
        configure: t => t.SetApartmentState(ApartmentState.MTA), healthy: Answers);

    public static ExecKey KeyOf(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return ExecKey.ForWindow(hwnd, pid, Native.ClassName(hwnd));
    }

    public T Run<T>(nint hwnd, string what, Func<T> work)
    {
        if (_exec.OnWorker) return work(); // nested: the outer call was admitted and owns the deadline
        var key = KeyOf(hwnd);
        long spent = 0;
        if (!_exec.Load(key.Process).Quarantined) // a quarantined app fails fast (or is lifted by Answers) in the executor
        {
            _probeWindow[key.Process] = hwnd;
            spent = Responsiveness.Admit(what, () => Probe(hwnd, _exec.Load(key.Process).Running > 0), BusyBudget,
                Thread.Sleep, () => Environment.TickCount64);
        }
        return _exec.Run(key, what, ReadDeadline - TimeSpan.FromMilliseconds(spent), work);
    }

    public ExecutorStats Stats => _exec.Stats;

    bool Answers(long process)
    {
        nint hwnd = process < 0 ? (nint)(-process) : _probeWindow.GetValueOrDefault(process);
        return hwnd != 0 && Probe(hwnd, ourCallInFlight: false) == AppState.Healthy;
    }

    static AppState Probe(nint hwnd, bool ourCallInFlight)
    {
        bool hung = Native.IsHungAppWindow(hwnd);
        return Responsiveness.Classify(hung, hung ? Ping.TimedOut : SendPing(hwnd), ourCallInFlight);
    }

    static Ping SendPing(nint hwnd) =>
        Native.SendMessageTimeoutW(hwnd, Native.WM_NULL, 0, 0, Native.SMTO_ABORTIFHUNG,
            (uint)Responsiveness.PingTimeout.TotalMilliseconds, out _) != 0 ? Ping.Answered
        : Native.IsWindow(hwnd) ? Ping.TimedOut : Ping.Gone;
}
