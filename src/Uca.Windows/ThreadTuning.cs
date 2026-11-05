using System.Runtime.InteropServices;
using Uca.Core;

namespace Uca.Windows;

/// <summary>Applies a <see cref="ThreadQos"/> plan to the calling thread and reads back what Windows actually set.</summary>
public static class ThreadTuning
{
    [StructLayout(LayoutKind.Sequential)]
    struct THREAD_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

    const int ThreadPowerThrottling = 3; // THREAD_INFORMATION_CLASS
    const uint ThrottlingVersion = 1; // THREAD_POWER_THROTTLING_CURRENT_VERSION
    const int PriorityErrorReturn = 0x7FFFFFFF;
    static readonly uint StateSize = (uint)Marshal.SizeOf<THREAD_POWER_THROTTLING_STATE>();

    [DllImport("kernel32.dll")] static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetThreadInformation(nint thread, int cls, ref THREAD_POWER_THROTTLING_STATE info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetThreadInformation(nint thread, int cls, ref THREAD_POWER_THROTTLING_STATE info, uint size);
    [DllImport("kernel32.dll")] static extern int GetThreadPriority(nint thread);

    /// <summary>
    /// Tunes the calling thread for <paramref name="role"/> (QoS can only be set reliably from the thread itself, via its
    /// pseudo-handle) and returns the self-check line for the log. A pool thread is left untouched.
    /// </summary>
    public static string ApplyToCurrent(ThreadRole role)
    {
        var t = Thread.CurrentThread;
        var plan = ThreadQos.For(role, t.IsThreadPoolThread);
        var h = GetCurrentThread();
        int setError = 0;
        if (plan.Qos != QosLevel.Default)
        {
            var (control, state) = ThreadQos.Throttling(plan.Qos);
            var s = new THREAD_POWER_THROTTLING_STATE { Version = ThrottlingVersion, ControlMask = control, StateMask = state };
            if (!SetThreadInformation(h, ThreadPowerThrottling, ref s, StateSize)) setError = Marshal.GetLastPInvokeError();
        }
        if (plan.Highest) t.Priority = ThreadPriority.Highest;

        var read = new THREAD_POWER_THROTTLING_STATE { Version = ThrottlingVersion }; // the call checks the version on input
        QosLevel? qos = GetThreadInformation(h, ThreadPowerThrottling, ref read, StateSize)
            ? ThreadQos.FromThrottling(read.ControlMask, read.StateMask) : null;
        int p = GetThreadPriority(h);
        return ThreadQos.Describe(t.Name ?? $"thread {Environment.CurrentManagedThreadId}", plan, qos, p == PriorityErrorReturn ? null : p, setError);
    }
}
