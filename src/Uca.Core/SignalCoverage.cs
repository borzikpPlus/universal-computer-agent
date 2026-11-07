using System.Globalization;
using System.Text;

namespace Uca.Core;

/// <summary>Where the window was when a poll saw it (S5 judges each state on its own).</summary>
public enum SignalState : byte { Front, Visible, Covered, Minimized, Hidden, OtherDesktop }

/// <summary>One poll of the window, [Start, End] on the TickCount64 timeline. Changed: its content differs from the previous poll's.</summary>
public readonly record struct SignalPoll(long Start, long End, bool Changed, SignalState State);

/// <summary>
/// S5, signal coverage: of the changes the polls saw, how many came with a signal from each source in their interval:
/// after the previous poll ended, before this one started. A signal during a poll may be the read's own echo (Chromium
/// builds its tree when asked), so it counts for nothing. The interval is the poll period, the latency bound reported.
/// </summary>
public static class SignalCoverage
{
    /// <summary>A state is trusted for event-driven reads at this share of signalled changes (S5's acceptance).</summary>
    public const int TrustPercent = 95;
    /// <summary>Fewer changes in a state than this: no verdict.</summary>
    public const int MinChanges = 5;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Report(IReadOnlyList<SignalPoll> polls, IReadOnlyDictionary<string, IReadOnlyList<long>> signals)
    {
        var sources = signals.Keys.ToList();
        var sorted = signals.ToDictionary(kv => kv.Key, kv => kv.Value.Order().ToArray());
        var sb = new StringBuilder();
        if (polls.Count < 2) return "not enough polls\n";
        var periods = polls.Skip(1).Select((p, i) => p.Start - polls[i].Start).Order().ToList();
        var reads = polls.Select(p => p.End - p.Start).Order().ToList();
        sb.Append(Inv, $"{polls.Count} polls, every {periods[periods.Count / 2]} ms (p50; read p50 {reads[reads.Count / 2]} ms), " +
                       $"{polls.Count(p => p.Changed)} changes\n");
        long span = Math.Max(1, polls[^1].End - polls[0].Start);
        foreach (var s in sources)
        {
            int during = sorted[s].Count(t => polls.Any(p => t >= p.Start && t <= p.End));
            sb.Append(Inv, $"  {s}: {sorted[s].Length} signals ({sorted[s].Length * 1000.0 / span:0.#}/s), {during} during a poll (ignored)\n");
        }
        sb.Append("state        changes  ").Append(string.Join("  ", sources.Select(s => s.PadRight(12)))).Append("  any           verdict\n");
        foreach (var state in Enum.GetValues<SignalState>())
        {
            var changes = Enumerable.Range(1, polls.Count - 1).Where(i => polls[i].Changed && polls[i].State == state).ToList();
            if (changes.Count == 0) continue;
            var per = sources.ToDictionary(s => s, s => changes.Count(i => Any(sorted[s], polls[i - 1].End, polls[i].Start)));
            int any = changes.Count(i => sources.Any(s => Any(sorted[s], polls[i - 1].End, polls[i].Start)));
            sb.Append(Name(state).PadRight(13)).Append(changes.Count.ToString(Inv).PadLeft(7)).Append("  ");
            foreach (var s in sources) sb.Append(Share(per[s], changes.Count).PadRight(12)).Append("  ");
            sb.Append(Share(any, changes.Count).PadRight(12)).Append("  ").Append(Verdict(any, changes.Count)).Append('\n');
        }
        // Signals in intervals where nothing changed: the noise a waiter would wake on for nothing.
        int quiet = Enumerable.Range(1, polls.Count - 1).Count(i => !polls[i].Changed);
        int noisy = Enumerable.Range(1, polls.Count - 1).Count(i => !polls[i].Changed && sources.Any(s => Any(sorted[s], polls[i - 1].End, polls[i].Start)));
        sb.Append(Inv, $"intervals without a change: {quiet}, with a signal anyway: {noisy}\n");
        return sb.ToString();
    }

    /// <summary>Whether a signal lies in (from, to).</summary>
    static bool Any(long[] ticks, long from, long to)
    {
        int i = Array.BinarySearch(ticks, from + 1);
        if (i < 0) i = ~i;
        return i < ticks.Length && ticks[i] < to;
    }

    static string Share(int n, int of) => $"{n} ({100 * n / of}%)";

    static string Verdict(int signalled, int changes) =>
        changes < MinChanges ? "too few changes"
        : 100 * signalled >= TrustPercent * changes ? "trust: high" : "trust: low (keep polling)";

    public static string Name(SignalState s) => s switch
    {
        SignalState.Front => "front", SignalState.Visible => "visible", SignalState.Covered => "covered",
        SignalState.Minimized => "minimized", SignalState.Hidden => "hidden", _ => "other desktop",
    };

    /// <summary>A content hash of a tree: roles, names and values, not positions (a window that only moved has not changed).</summary>
    public static long Fingerprint(ElementNode root)
    {
        var h = new HashCode();
        void Walk(ElementNode n)
        {
            h.Add(n.Role);
            h.Add(n.Name);
            h.Add(n.Value);
            h.Add(n.Children.Count);
            foreach (var c in n.Children) Walk(c);
        }
        Walk(root);
        return h.ToHashCode();
    }
}
