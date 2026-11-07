using Uca.Core;

namespace Uca.Core.Tests;

public class SignalCoverageTests
{
    /// <summary>Polls every 300 ms (read 50 ms); changed: which polls saw a change.</summary>
    static List<SignalPoll> Polls(int n, SignalState state, params int[] changed) =>
        [.. Enumerable.Range(0, n).Select(i => new SignalPoll(i * 300, i * 300 + 50, changed.Contains(i), state))];

    [Fact]
    public void AChangeCountsAsSignalledOnlyWithASignalInItsInterval()
    {
        var polls = Polls(20, SignalState.Covered, 2, 5, 8, 11, 14);
        // Signals before each change except the last one; one inside a poll (the read's echo) does not count.
        var win = new List<long> { 500, 1400, 2300, 3200, 4210 /* inside poll 14: [4200, 4250] */ };
        var r = SignalCoverage.Report(polls, new Dictionary<string, IReadOnlyList<long>> { ["winevent"] = win, ["uia"] = [] });
        Assert.Contains("covered            5  4 (80%)", r);
        Assert.Contains("trust: low (keep polling)", r);
        Assert.Contains("1 during a poll (ignored)", r);
    }

    [Fact]
    public void EverySignalledChangeInAStateTrustsIt()
    {
        var polls = Polls(20, SignalState.Front, 2, 5, 8, 11, 14);
        var uia = new List<long> { 500, 1400, 2300, 3200, 4100, 5000 /* no change after it: noise */ };
        var r = SignalCoverage.Report(polls, new Dictionary<string, IReadOnlyList<long>> { ["winevent"] = [], ["uia"] = uia });
        Assert.Contains("front              5  0 (0%)        5 (100%)      5 (100%)      trust: high", r);
        Assert.Contains("intervals without a change: 14, with a signal anyway: 1", r);
        Assert.Contains("every 300 ms", r);
    }

    [Fact]
    public void FewChangesGetNoVerdict()
    {
        var r = SignalCoverage.Report(Polls(10, SignalState.Minimized, 3), new Dictionary<string, IReadOnlyList<long>> { ["uia"] = [800] });
        Assert.Contains("too few changes", r);
    }

    [Fact]
    public void TheFingerprintSeesTextNotPlace()
    {
        static ElementNode Tree(string name, int x) =>
            new() { Role = "window", Name = "w", Children = [new() { Role = "text", Name = name, Bounds = new Rect(x, 0, 10, 10) }] };
        Assert.Equal(SignalCoverage.Fingerprint(Tree("a", 0)), SignalCoverage.Fingerprint(Tree("a", 50)));
        Assert.NotEqual(SignalCoverage.Fingerprint(Tree("a", 0)), SignalCoverage.Fingerprint(Tree("b", 0)));
    }
}
