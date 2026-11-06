using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Core.Tests;

public class BridgeDoctorTests
{
    const string Ext = @"C:\Users\u\AppData\Local\UCA\bin\extension";

    static BridgeDoctor.Facts F(BridgeDoctor.Conn[]? conns = null, BridgeDoctor.Profile[]? profiles = null, string? host = null, bool daemon = true) =>
        new(host, daemon, conns ?? [], profiles ?? [], Ext);

    static BridgeDoctor.Conn Chrome(int bridge = BridgeDoctor.Protocol) => new("chrome", bridge);

    [Fact]
    public void Connected()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome()], [new("chrome", "Default", Ext, false)]));
        Assert.Equal(BridgeDoctor.State.Connected, state);
        Assert.Equal("bridge: connected", lines[0]);
        Assert.Contains("chrome: connected", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("chrome (Default)", StringComparison.Ordinal)); // connected: nothing to say
    }

    [Fact]
    public void AnOlderExtensionIsStaleAndToldHowToReload()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome(0)]));
        Assert.Equal(BridgeDoctor.State.Stale, state);
        Assert.Contains(lines, l => l.Contains("out of date") && l.Contains("chrome://extensions"));
        var edge = BridgeDoctor.Diagnose(F([new("msedge", 0)])).Lines;
        Assert.Contains(edge, l => l.Contains("edge://extensions"));
    }

    [Fact]
    public void ANewerExtensionWantsAReinstall()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome(BridgeDoctor.Protocol + 1)]));
        Assert.Equal(BridgeDoctor.State.Stale, state);
        Assert.Contains(lines, l => l.Contains("newer than this UCA"));
    }

    [Fact]
    public void LoadedFromAnotherFolderIsStale()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F(profiles: [new("chrome", "Profile 1", @"C:\UCA\extension", false)]));
        Assert.Equal(BridgeDoctor.State.Stale, state);
        Assert.Contains(lines, l => l.StartsWith("chrome (Profile 1): loaded from another folder", StringComparison.Ordinal) && l.Contains(Ext));
    }

    [Fact]
    public void SameFolderMatchesWhateverTheCaseOrTrailingSlash()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F(profiles: [new("chrome", "Default", Ext.ToUpperInvariant() + "\\", false)]));
        Assert.Equal(BridgeDoctor.State.Missing, state); // installed right, just not attached now
        Assert.Contains(lines, l => l.Contains("installed; not connected now"));
    }

    [Fact]
    public void MissingWhenNothingIsInstalled()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F());
        Assert.Equal(BridgeDoctor.State.Missing, state);
        Assert.StartsWith("bridge: missing (browsers still work through UI Automation", lines[0]);
        Assert.Contains(lines, l => l.StartsWith("extension: not installed", StringComparison.Ordinal) && l.Contains("Load unpacked " + Ext));
    }

    [Fact]
    public void ADisabledExtensionIsMissing()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F(profiles: [new("brave", "Default", Ext, true)]));
        Assert.Equal(BridgeDoctor.State.Missing, state);
        Assert.Contains(lines, l => l.Contains("disabled") && l.Contains("brave://extensions"));
    }

    [Fact]
    public void ABrokenNativeHostIsMissingWhateverElse()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome()], host: "not registered for Chrome"));
        Assert.Equal(BridgeDoctor.State.Missing, state);
        Assert.Contains("native host: not registered for Chrome → run `uca install`", lines);
    }

    [Fact]
    public void WithoutTheDaemonItsConnectionsDoNotCount()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome()], daemon: false));
        Assert.Equal(BridgeDoctor.State.Missing, state);
        Assert.Contains(lines, l => l.StartsWith("daemon: not running", StringComparison.Ordinal));
        Assert.DoesNotContain("chrome: connected", lines);
    }

    [Fact]
    public void OneGoodBrowserIsEnoughButTheStaleOneIsStillNamed()
    {
        var (state, lines) = BridgeDoctor.Diagnose(F([Chrome(), new("msedge", 0)]));
        Assert.Equal(BridgeDoctor.State.Connected, state);
        Assert.Contains(lines, l => l.StartsWith("msedge: connected, but the extension is out of date", StringComparison.Ordinal));
    }

    [Fact]
    public void FirefoxIsNamedAsTemporaryUnlessAttached()
    {
        Assert.Contains(BridgeDoctor.Diagnose(F()).Lines, l => l.StartsWith("firefox: only as a temporary add-on", StringComparison.Ordinal));
        Assert.DoesNotContain(BridgeDoctor.Diagnose(F([new("firefox", BridgeDoctor.Protocol)])).Lines,
            l => l.StartsWith("firefox: only", StringComparison.Ordinal));
    }

    [Fact]
    public void AsksAnOlderExtensionToReloadAFewTimesPerTenMinutes()
    {
        Assert.True(BridgeDoctor.ShouldAskReload(0, [], now: 5));
        // Each profile of the brand gets its ask (nothing tells them apart), but a folder of old files cannot loop.
        long[] three = [1000, 2000, 3000], four = [1000, 2000, 3000, 4000];
        Assert.True(BridgeDoctor.ShouldAskReload(0, three, now: 5000));
        Assert.False(BridgeDoctor.ShouldAskReload(0, four, now: 5000));
        Assert.False(BridgeDoctor.ShouldAskReload(0, four, now: 1000 + BridgeDoctor.ReloadEveryMs - 1));
        Assert.True(BridgeDoctor.ShouldAskReload(0, four, now: 1000 + BridgeDoctor.ReloadEveryMs)); // the first one expired
        Assert.False(BridgeDoctor.ShouldAskReload(BridgeDoctor.Protocol, [], 5));
        Assert.False(BridgeDoctor.ShouldAskReload(BridgeDoctor.Protocol + 1, [], 5)); // newer: a reload would not help
    }

    /// <summary>The extension and UCA must speak the same protocol number, or every hello asks for a reload.</summary>
    [Fact]
    public void ProtocolMatchesTheExtension()
    {
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "extension", "background.js"));
        var m = Regex.Match(js, @"const BRIDGE = (\d+);");
        Assert.True(m.Success, "background.js declares const BRIDGE");
        Assert.Equal(BridgeDoctor.Protocol, int.Parse(m.Groups[1].Value));
        Assert.Contains("bridge: BRIDGE", js);
        Assert.Contains("msg.type === \"reload\"", js);
    }

    static string RepoRoot([CallerFilePath] string self = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", ".."));
}
