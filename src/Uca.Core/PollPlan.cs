using System.Text.Json;

namespace Uca.Core;

/// <summary>
/// Duty caps: the largest share of a target app's time UCA's UI Automation calls may take. Qt answers on its UI
/// thread (a Telegram search costs ~300 ms), so its cap is lower: the user chose 10% (2026-11-05). Overridable in
/// poll.json next to the policy: {"duty":{"default":0.2,"qt":0.1}}.
/// </summary>
public sealed record PollSettings
{
    public const double DefaultDuty = 0.20, QtDuty = 0.10, MinDuty = 0.01, MaxDuty = 0.5;

    public double Default { get; init; } = DefaultDuty;
    public IReadOnlyDictionary<AppClass, double> Duty { get; init; } = new Dictionary<AppClass, double> { [AppClass.Qt] = QtDuty };

    public static readonly PollSettings Defaults = new();

    public double DutyFor(AppClass c) => Duty.TryGetValue(c, out var d) ? d : Default;

    /// <summary>Unknown keys and out-of-range or non-numeric values are ignored: a typo never lifts a cap.</summary>
    public static PollSettings Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("duty", out var duty) || duty.ValueKind != JsonValueKind.Object) return Defaults;
        double def = DefaultDuty;
        var map = new Dictionary<AppClass, double>(Defaults.Duty);
        foreach (var p in duty.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetDouble(out var v) || v < MinDuty || v > MaxDuty) continue;
            if (p.Name.Equals("default", StringComparison.OrdinalIgnoreCase)) def = v;
            else if (Enum.TryParse<AppClass>(p.Name, ignoreCase: true, out var c) && Enum.IsDefined(c)) map[c] = v;
        }
        return new PollSettings { Default = def, Duty = map };
    }

    /// <summary>A missing or unreadable file means the defaults.</summary>
    public static PollSettings Load(string path)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllText(path)) : Defaults; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return Defaults; }
    }
}

/// <summary>
/// One UI Automation budget per target process, shared by every session, wait, watch, effect and read (critic gap 9:
/// budgets per wait call add up). A token bucket in milliseconds of UIA work: it refills at the app's duty cap and
/// holds a short burst, so the first checks of a wait are quick. Work is charged after it ran (its cost is only
/// known then), so the level can go negative; non-urgent reads wait until it is back at zero. Urgent work (acts,
/// observe) is never delayed, only charged: it spends the burst but never pushes the level below zero, so a wait right
/// after a heavy observe (a 2-4 s Telegram snapshot) checks at once and then at its usual pace, instead of waiting out
/// tens of seconds of debt. The cap therefore bounds poll work; urgent work comes on top of it.
/// </summary>
public sealed class UiaBudget(Func<long> clock)
{
    /// <summary>The burst a rested process allows: two Telegram searches, dozens of Chromium ones.</summary>
    public const double BurstMs = 600;

    sealed class Bucket { public double Level = BurstMs; public long At; public double Duty; public long Spent; }

    readonly Dictionary<long, Bucket> _buckets = [];
    readonly Lock _lock = new();

    public PollSettings Settings { get; set; } = PollSettings.Defaults;

    /// <summary>Battery saver is on (P2.T16): every duty cap is halved, so polling costs the apps and the battery half.</summary>
    public bool Saver { get; set; }

    double Duty(Bucket b) => Saver ? b.Duty / 2 : b.Duty;

    /// <summary>Records <paramref name="ms"/> of UIA work done on the process; urgent work spends at most what is left.</summary>
    public void Charge(long pid, AppClass cls, long ms, bool urgent = false)
    {
        if (pid == 0 || ms < 0) return;
        lock (_lock)
        {
            var b = Refill(pid, cls);
            b.Level = urgent ? Math.Min(b.Level, Math.Max(b.Level - ms, 0)) : b.Level - ms;
            b.Spent += ms;
        }
    }

    /// <summary>How long a non-urgent read of the process must wait for the bucket to be back at zero.</summary>
    public long DelayMs(long pid)
    {
        lock (_lock)
        {
            if (!_buckets.TryGetValue(pid, out var b)) return 0;
            Refill(pid, null);
            return b.Level >= 0 ? 0 : (long)Math.Ceiling(-b.Level / Duty(b));
        }
    }

    /// <summary>Total UIA work charged to the process (for tests and the ledger).</summary>
    public long SpentMs(long pid) { lock (_lock) return _buckets.TryGetValue(pid, out var b) ? b.Spent : 0; }

    Bucket Refill(long pid, AppClass? cls)
    {
        long now = clock();
        if (!_buckets.TryGetValue(pid, out var b))
        {
            if (_buckets.Count >= 128) // forget processes left alone long enough to be full again
                foreach (var k in _buckets.Where(kv => now - kv.Value.At > 600_000).Select(kv => kv.Key).ToList()) _buckets.Remove(k);
            _buckets[pid] = b = new Bucket { At = now };
        }
        if (cls is { } c) b.Duty = Settings.DutyFor(c);
        else if (b.Duty <= 0) b.Duty = Settings.Default;
        b.Level = Math.Min(BurstMs, b.Level + (now - b.At) * Duty(b));
        b.At = now;
        return b;
    }
}

/// <summary>When a poll-based wait checks next.</summary>
public static class PollPlan
{
    /// <summary>A wait is never blind for longer, whatever the budget or the user's typing.</summary>
    public const long FloorMs = 10_000;
    /// <summary>Non-urgent reads leave an app alone while the user types in it.</summary>
    public const long TypingQuietMs = 2_000;

    /// <summary>Spacing between checks: fast at first, when most UIs react, slower in long waits (a chat reply).</summary>
    public static int IntervalMs(long elapsedMs) => elapsedMs < 1000 ? 40 : elapsedMs < 15_000 ? 120 : 500;

    /// <summary>
    /// A wait that reads only browser tabs whose pages report their DOM changes (P3.T10b) polls this rarely: the page's
    /// signal wakes it within ~150 ms, and the poll only covers what the page cannot observe (shadow roots, frames).
    /// </summary>
    public const int WatchedTabMs = 1000;

    /// <param name="budgetDelayMs">The longest <see cref="UiaBudget.DelayMs"/> of the processes the check reads.</param>
    /// <param name="lastCheck">When this waiter last checked.</param>
    /// <param name="lastKeyInApp">The user's last keystroke while one of those processes was in front; null if none.</param>
    /// <returns>Milliseconds from <paramref name="now"/> until the next check may run.</returns>
    public static long DelayMs(long budgetDelayMs, long now, long lastCheck, long? lastKeyInApp)
    {
        long d = Math.Max(budgetDelayMs, lastKeyInApp is long k ? k + TypingQuietMs - now : 0);
        return Math.Clamp(d, 0, Math.Max(0, lastCheck + FloorMs - now));
    }
}
