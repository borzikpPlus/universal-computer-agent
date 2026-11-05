using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// Event-driven change signal fed by WinEvent hooks. Waiters await <see cref="NextChange"/> instead of polling
/// for window-level conditions; the version lets callers detect "nothing happened" cheaply.
/// </summary>
public sealed class DesktopState
{
    long _version;
    long _lastEventTick = Environment.TickCount64;
    long _lastMenuTick;
    TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Version => Interlocked.Read(ref _version);
    public long LastEventTick => Interlocked.Read(ref _lastEventTick);
    public bool MenuOpenedSince(long tick) => Interlocked.Read(ref _lastMenuTick) > tick;
    public Task NextChange => Volatile.Read(ref _tcs).Task;

    public void OnWinEvent(uint ev, nint hwnd)
    {
        Interlocked.Increment(ref _version);
        Interlocked.Exchange(ref _lastEventTick, Environment.TickCount64);
        if (ev == EVENT_SYSTEM_MENUPOPUPSTART) Interlocked.Exchange(ref _lastMenuTick, Environment.TickCount64);
        Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>Non-window change (browser tabs…): same signal, no menu bookkeeping.</summary>
    public void Bump() => OnWinEvent(0, 0);

    /// <summary>Waits until no window-level event arrived for <paramref name="quietMs"/>.</summary>
    public async Task WaitQuietAsync(int quietMs, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            long quietFor = Environment.TickCount64 - LastEventTick;
            if (quietFor >= quietMs) return;
            await Task.Delay((int)Math.Max(10, quietMs - quietFor), ct);
        }
    }
}
