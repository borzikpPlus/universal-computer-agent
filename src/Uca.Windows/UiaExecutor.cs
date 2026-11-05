using Uca.Core;

namespace Uca.Windows;

/// <summary>
/// UI Automation reads run on a few dedicated MTA threads instead of the thread pool: a hung provider then holds one
/// known thread with a deadline, not an ever-growing number of pool threads, and its process is quarantined (APP_HUNG
/// fast) until the stuck call returns. There is no ping-based early lift: a provider can stay stuck while the UI
/// thread still answers WM_NULL, and each lift would then abandon one more worker. Calls queue per window, or per
/// process for Qt (one UI thread answers all its windows), so one slow app never delays reads of another. Before a
/// read is queued, the window is probed on the caller's thread (P2.T2b): hung fails fast, busy backs off there
/// without holding a worker.
/// </summary>
public sealed class UiaExecutor
{
    /// <summary>
    /// Generous on purpose: each UIA round trip already times out after 3 s (process-wide TransactionTimeout), and
    /// passing this deadline quarantines the app, so only a read that is truly stuck should reach it.
    /// </summary>
    public static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a busy app is waited for before APP_BUSY; it comes off <see cref="ReadDeadline"/>. As long as the 3 s
    /// TransactionTimeout that bounded a busy app before, so a short stall delays a read instead of failing it.
    /// </summary>
    public static readonly TimeSpan BusyBudget = TimeSpan.FromSeconds(3);

    readonly KeyedExecutor _exec = new(workers: 3, maxAbandoned: 4, name: "uca-uia",
        configure: t => t.SetApartmentState(ApartmentState.MTA));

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
        if (!_exec.Load(key.Process).Quarantined) // a quarantined app fails fast in the executor
        {
            spent = Responsiveness.Admit(what, () => Probe(hwnd, _exec.Load(key.Process).Running > 0), BusyBudget,
                Thread.Sleep, () => Environment.TickCount64);
        }
        // The read runs on a worker thread: carry the caller's poll flag there, or a wait's checks are charged as urgent.
        bool polling = UiaService.Polling;
        return _exec.Run(key, what, ReadDeadline - TimeSpan.FromMilliseconds(spent), () =>
        {
            bool prev = UiaService.Polling;
            UiaService.Polling = polling;
            try { return work(); }
            finally { UiaService.Polling = prev; }
        });
    }

    public ExecutorStats Stats => _exec.Stats;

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
