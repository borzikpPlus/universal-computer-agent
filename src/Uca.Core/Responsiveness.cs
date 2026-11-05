namespace Uca.Core;

/// <summary>What a short WM_NULL SendMessageTimeout to the window said.</summary>
public enum Ping { Answered, TimedOut, Gone }

public enum AppState { Healthy, Busy, Hung, Gone }

/// <summary>
/// Hung versus busy (C12). UI Automation timeouts are process-wide (2000/3000 ms), so there is no separate fast
/// probe instance: before a read, the OS verdict (IsHungAppWindow: no message processing for ~5 s) fails fast with
/// APP_HUNG, and a 50 ms WM_NULL that times out only means busy, so the caller backs off and re-probes inside its own
/// deadline, then fails with APP_BUSY. A ping that times out while one of our own calls runs in that process is the
/// app answering us, not busy: the window's queue already orders that.
/// </summary>
public static class Responsiveness
{
    public static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(50);
    const int FirstBackoffMs = 50, MaxBackoffMs = 800;

    public static AppState Classify(bool osHung, Ping ping, bool ourCallInFlight) =>
        osHung ? AppState.Hung
        : ping switch
        {
            Ping.Answered => AppState.Healthy,
            Ping.Gone => AppState.Gone,
            _ => ourCallInFlight ? AppState.Healthy : AppState.Busy,
        };

    /// <summary>
    /// Admits a call into the app: Hung throws APP_HUNG at once; Busy sleeps 50, 100, 200 ... ms between probes until
    /// <paramref name="budget"/> is spent, then throws APP_BUSY; Healthy and Gone proceed (a gone window fails in the
    /// read itself). Returns the milliseconds spent, which the caller takes off the call's deadline.
    /// </summary>
    public static long Admit(string what, Func<AppState> probe, TimeSpan budget, Action<int> sleep, Func<long> nowMs)
    {
        long start = nowMs();
        int delay = FirstBackoffMs;
        while (true)
        {
            var state = probe();
            long spent = nowMs() - start;
            if (state == AppState.Hung)
                throw new UcaException(ErrorCodes.AppHung, $"{what}: Windows reports the app is not responding; retry after it recovers", retryable: true);
            if (state != AppState.Busy) return spent;
            long left = (long)budget.TotalMilliseconds - spent;
            if (left <= 0)
                throw new UcaException(ErrorCodes.AppBusy, $"{what}: the app is busy (its UI thread did not answer for {spent} ms); retry shortly", retryable: true);
            sleep((int)Math.Min(delay, left));
            delay = Math.Min(delay * 2, MaxBackoffMs);
        }
    }
}
