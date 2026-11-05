using Uca.Core;

namespace Uca.Windows;

/// <summary>
/// UI Automation reads run on a few dedicated MTA threads instead of the thread pool: a hung provider then holds one
/// known thread with a deadline, not an ever-growing number of pool threads, and its process is quarantined (APP_HUNG
/// fast) until the stuck call returns. Calls queue per window, or per process for Qt (one UI thread answers all its
/// windows), so one slow app never delays reads of another.
/// </summary>
public sealed class UiaExecutor
{
    /// <summary>
    /// Generous on purpose: each UIA round trip already times out after 3 s (process-wide TransactionTimeout), and
    /// passing this deadline quarantines the app, so only a read that is truly stuck should reach it.
    /// </summary>
    public static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(10);

    readonly KeyedExecutor _exec = new(workers: 3, maxAbandoned: 4, name: "uca-uia",
        configure: t => t.SetApartmentState(ApartmentState.MTA));

    public static ExecKey KeyOf(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return ExecKey.ForWindow(hwnd, pid, Native.ClassName(hwnd));
    }

    public T Run<T>(nint hwnd, string what, Func<T> work) => _exec.Run(KeyOf(hwnd), what, ReadDeadline, work);

    public ExecutorStats Stats => _exec.Stats;
}
