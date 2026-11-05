namespace Uca.Core;

/// <summary>What a thread does, which decides how Windows should schedule it.</summary>
public enum ThreadRole
{
    /// <summary>Owns the low-level input hooks: a late callback lags the user's own mouse and keyboard.</summary>
    InputHooks,
    /// <summary>A dedicated thread nobody waits on (journal, timers, keep-alive): cheap on battery matters more than speed.</summary>
    Background,
}

/// <summary>Execution-speed QoS as Windows power throttling expresses it.</summary>
public enum QosLevel
{
    /// <summary>The system decides (the thread inherits whatever the process gets).</summary>
    Default,
    /// <summary>Explicitly not throttled: stays on fast cores and full clocks even when the process is in the background.</summary>
    High,
    /// <summary>EcoQoS: efficient cores and lower clocks.</summary>
    Eco,
}

/// <summary>QoS and priority wanted for a thread. <see cref="Highest"/> = THREAD_PRIORITY_HIGHEST.</summary>
public readonly record struct ThreadQosPlan(QosLevel Qos, bool Highest)
{
    public static readonly ThreadQosPlan None = new(QosLevel.Default, false);
}

/// <summary>
/// The scheduling policy for UCA's own threads. Pool threads are never tuned: they run anyone's work next (an MCP
/// handler, a UIA call the user waits on), so a QoS or priority left on one would leak into unrelated work.
/// </summary>
public static class ThreadQos
{
    /// <summary>PROCESS/THREAD_POWER_THROTTLING_EXECUTION_SPEED.</summary>
    public const uint ExecutionSpeed = 0x1;
    /// <summary>THREAD_PRIORITY_HIGHEST.</summary>
    public const int PriorityHighest = 2;

    public static ThreadQosPlan For(ThreadRole role, bool isPoolThread) => isPoolThread ? ThreadQosPlan.None : role switch
    {
        ThreadRole.InputHooks => new(QosLevel.High, Highest: true),
        ThreadRole.Background => new(QosLevel.Eco, Highest: false),
        _ => ThreadQosPlan.None,
    };

    /// <summary>The THREAD_POWER_THROTTLING_STATE masks that request <paramref name="q"/>; (0, 0) hands control back to the system.</summary>
    public static (uint Control, uint State) Throttling(QosLevel q) => q switch
    {
        QosLevel.High => (ExecutionSpeed, 0),
        QosLevel.Eco => (ExecutionSpeed, ExecutionSpeed),
        _ => (0, 0),
    };

    /// <summary>Reads a THREAD_POWER_THROTTLING_STATE back into a level.</summary>
    public static QosLevel FromThrottling(uint control, uint state) =>
        (control & ExecutionSpeed) == 0 ? QosLevel.Default : (state & ExecutionSpeed) != 0 ? QosLevel.Eco : QosLevel.High;

    /// <summary>
    /// The startup self-check line: what was wanted, what the thread reports now. <paramref name="qos"/> or
    /// <paramref name="priority"/> is null when the system would not say (older Windows, failed call): that is reported
    /// as unverified rather than assumed applied. <paramref name="setError"/> is the Win32 error of a failed set call.
    /// </summary>
    public static string Describe(string thread, ThreadQosPlan want, QosLevel? qos, int? priority, int setError = 0)
    {
        var flags = new List<string>();
        if (qos is { } q0 && q0 != want.Qos || want.Highest && priority is { } p0 && p0 != PriorityHighest) flags.Add("MISMATCH");
        if (qos is null || want.Highest && priority is null) flags.Add("unverified");
        if (setError != 0) flags.Add($"set error {setError}");
        var got = $"{(qos is { } q ? q.ToString() : "unknown")}/{(priority is { } p ? PriorityName(p) : "unknown")}";
        return $"qos {thread}: want {want.Qos}/{(want.Highest ? "Highest" : "any")}, got {got}" + (flags.Count > 0 ? " " + string.Join(", ", flags) : "");
    }

    static string PriorityName(int p) => p switch
    {
        -15 => "Idle", -2 => "Lowest", -1 => "BelowNormal", 0 => "Normal", 1 => "AboveNormal", 2 => "Highest", 15 => "TimeCritical",
        _ => p.ToString(),
    };
}
