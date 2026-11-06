using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class TokenMeterTests
{
    [Theory]
    [InlineData("ok click w9.e3 via=invoke 12ms")]
    [InlineData("Привет, мир ⟦untrusted:ui⟧")]
    [InlineData("")]
    public void TextTokensUseThePerScriptRatios(string s) => Assert.Equal(Tokens.Estimate(s), TokenMeter.Out(s));

    [Theory]
    [InlineData(1280, 720, 1229)] // 921600 / 750 = 1228.8
    [InlineData(750, 1, 1)]
    [InlineData(751, 1, 2)]
    [InlineData(0, 500, 0)]
    [InlineData(-5, 500, 0)]
    [InlineData(2576, 2576, 8848)] // the capture tool's largest side, squared: no int overflow
    public void ImageTokensArePixelsOver750(int w, int h, int expected) => Assert.Equal(expected, TokenMeter.Image(w, h));

    static byte[] Png(int w, int h)
    {
        var b = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(16), w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(20), h);
        return b;
    }

    /// <summary>SOI, an APP0 segment, a DQT segment, then SOF0 (or SOF2 when progressive) with height before width.</summary>
    static byte[] Jpeg(int w, int h, bool progressive = false)
    {
        var b = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        b.AddRange(new byte[14]); // JFIF payload (length 16 includes the two length bytes)
        b.AddRange([0xFF, 0xDB, 0x00, 0x04, 0x00, 0x00]);
        b.AddRange([0xFF, progressive ? (byte)0xC2 : (byte)0xC0, 0x00, 0x11, 0x08, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 0x03]);
        b.AddRange(new byte[9]);
        return [.. b];
    }

    [Fact]
    public void PngSizeComesFromIhdr()
    {
        Assert.Equal((1280, 720), TokenMeter.ImageSize(Png(1280, 720)));
        Assert.Equal(1229, TokenMeter.Image(Png(1280, 720)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JpegSizeComesFromTheFrameHeader(bool progressive)
    {
        Assert.Equal((1024, 600), TokenMeter.ImageSize(Jpeg(1024, 600, progressive)));
        Assert.Equal(820, TokenMeter.Image(Jpeg(1024, 600, progressive))); // 614400 / 750 = 819.2
    }

    [Fact]
    public void UnreadableImagesCostZeroInsteadOfThrowing()
    {
        Assert.Null(TokenMeter.ImageSize([]));
        Assert.Null(TokenMeter.ImageSize(Png(1280, 720)[..20])); // truncated IHDR
        Assert.Null(TokenMeter.ImageSize(Jpeg(1024, 600)[..30])); // cut before the frame header
        Assert.Null(TokenMeter.ImageSize(Png(0, 720)));
        Assert.Null(TokenMeter.ImageSize("GIF89a\x01\x00\x01\x00"u8));
        var noFrame = new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22 }; // scan data before any SOF
        Assert.Null(TokenMeter.ImageSize(noFrame));
        Assert.Equal(0, TokenMeter.Image(noFrame));
    }

    [Fact]
    public void JpegDhtMarkerIsNotTakenForAFrame()
    {
        var b = Jpeg(640, 480).ToList();
        // A DHT segment (C4, a SOFn look-alike) right after SOI: its bytes must not be read as a size.
        b.InsertRange(2, [0xFF, 0xC4, 0x00, 0x07, 0x00, 0x7F, 0x7F, 0x7F, 0x7F]);
        Assert.Equal((640, 480), TokenMeter.ImageSize(b.ToArray()));
    }
}

public class GapMeterTests
{
    [Fact]
    public void FirstCallHasNoGapThenThinkTimeIsMeasured()
    {
        var g = new GapMeter();
        Assert.Null(g.Begin(1000));
        g.End(1300);
        Assert.Equal(2700, g.Begin(4000)); // the model thought 2.7 s after the previous result
        g.End(4100);
    }

    [Fact]
    public void ParallelCallsHaveNoGap()
    {
        var g = new GapMeter();
        Assert.Null(g.Begin(0));
        Assert.Equal(0, g.Begin(50)); // a second read-only call while the first still runs
        g.End(400);
        g.End(300); // ends out of order: the latest end counts
        Assert.Equal(600, g.Begin(1000));
    }
}

public class DisturbanceRecordTests
{
    static RawInput Key(uint vk, bool up) => new(true, up ? 0x101u : 0x100u, vk, 0, 0, 0, 0, 0);
    static RawInput Button(bool up) => new(false, up ? 0x202u : 0x201u, 0, 0, 0, 10, 10, 0);

    static Dictionary<string, object?> Written(DisturbanceRecord d)
    {
        var e = new Dictionary<string, object?>();
        d.WriteTo(e);
        return e;
    }

    [Fact]
    public void KeysAreStable()
    {
        // The report and day-over-day comparisons read these names: renaming one is a schema change, not a refactor.
        Assert.Equal(
            ["tier", "bursts", "idle_wait_ms", "hold_ms", "shield", "held", "replayed", "dropped_keys", "dropped_mouse", "overflow",
             "act_path", "activations", "flash_seen", "flash_ours", "giveback_ms", "giveback_ok", "peek", "cursor_restored", "clipboard_swap"],
            DisturbanceRecord.Keys);
        Assert.Equal(DisturbanceRecord.Keys, Written(new DisturbanceRecord()).Keys);
        Assert.Equal(["checks", "check_ms", "wakes_event", "wakes_poll", "wakes_dom", "wake"], WaitStats.Keys);
        var w = new Dictionary<string, object?>();
        new WaitStats().WriteTo(w);
        Assert.Equal(WaitStats.Keys, w.Keys);
    }

    [Fact]
    public void FlashesOfActivatedWindowsAndWorkedOnAppsAreOurs()
    {
        // 1: the user's window UCA gave the focus back to; 2: a target app's window (pid 20); 3: another app's (pid 30);
        // 4: UCA's own confirmation dialog, activated or not; 0: no window.
        var pid = new Dictionary<long, int> { [1] = 10, [2] = 20, [3] = 30, [4] = 99 };
        int Ours(params long[] flashed) =>
            DisturbanceRecord.Ours(flashed, new HashSet<long> { 1, 4 }, new HashSet<int> { 20, 99 }, h => pid.GetValueOrDefault(h), h => h == 4);
        Assert.Equal(1, Ours(1));
        Assert.Equal(1, Ours(2));
        Assert.Equal(0, Ours(3));
        Assert.Equal(0, Ours(4));
        Assert.Equal(0, Ours(0));
        Assert.Equal(3, Ours(1, 2, 3, 4, 2)); // each flash counts, also a second one of the same window
    }

    static readonly HashSet<string> Enums =
        ["none", "quiet", "keys", "peek", "front", "all", "plain", "alt", "attach", "fail", "first", "event", "poll", "stable", "timeout"];

    /// <summary>Numbers, booleans, nulls and the enum names above: nothing a user typed or a window showed can get in.</summary>
    static void AssertNoText(IDictionary<string, object?> e)
    {
        foreach (var (k, v) in e)
            Assert.True(v is null or int or long or bool || v is string s && Enums.Contains(s), $"{k} = {v} is not a number or enum");
    }

    [Fact]
    public void NoTextFieldsInAnyState()
    {
        var d = new DisturbanceRecord();
        AssertNoText(Written(d));
        d.BeginBurst(BurstTier.Keys);
        d.IdleWaitMs = 1200;
        d.NoteShield(ShieldMode.Full, 391, new ShieldResult([Key(0x41, false), Key(0x41, true)], 0, false, 0), [Key(0x41, true)]);
        d.NoteActivation(ActivationPath.Alt);
        d.NoteGiveBack(360, true);
        d.NoteCursor(true);
        d.ClipboardSwap = true;
        d.FlashSeen = 1;
        d.FlashOurs = 1;
        AssertNoText(Written(d));
        var w = new WaitStats();
        w.NoteCheck(300);
        w.NoteWake(byEvent: true);
        var we = new Dictionary<string, object?>();
        w.WriteTo(we);
        AssertNoText(we);
        // And through the journal's own serializer: the line is plain JSON numbers/bools/enums.
        var json = JsonSerializer.Serialize(Written(d));
        Assert.DoesNotContain("0x41", json);
        Assert.Contains("\"tier\":\"keys\"", json);
    }

    [Fact]
    public void ReplayedIntoTheUserWindowLosesNothing()
    {
        var d = new DisturbanceRecord();
        var held = new List<RawInput> { Key(0x41, false), Key(0x41, true), Button(false), Button(true) };
        var r = new ShieldResult(held, 0, false, 0);
        d.NoteShield(ShieldMode.Full, 200, r, ShieldState.ForReplay(held, intoUserWindow: true));
        Assert.Equal((4, 4, 0, 0), (d.Held, d.Replayed, d.DroppedKeys, d.DroppedMouse));
    }

    [Fact]
    public void PressesFilteredOutOfTheReplayAreCountedAsLostByDevice()
    {
        var d = new DisturbanceRecord();
        var held = new List<RawInput> { Key(0x41, false), Key(0x41, true), Key(0x0D, false), Key(0x0D, true), Button(false), Button(true) };
        d.NoteShield(ShieldMode.Full, 200, new ShieldResult(held, 0, false, 3), ShieldState.ForReplay(held, intoUserWindow: false));
        Assert.Equal(6, d.Held);
        Assert.Equal(3, d.Replayed); // the releases only
        Assert.Equal(2, d.DroppedKeys);
        Assert.Equal(1, d.DroppedMouse);
        Assert.Equal(3, d.Overflow);
    }

    [Fact]
    public void StepAggregatesItsBursts()
    {
        var d = new DisturbanceRecord();
        d.BeginBurst(BurstTier.Quiet);
        d.NoteShield(ShieldMode.Keys, 80, new ShieldResult([], 0, false, 0), []);
        Assert.Equal("keys", Written(d)["shield"]);
        d.BeginBurst(BurstTier.Keys);
        d.Raise(BurstTier.Front); // the keyboard burst needed the real mouse
        d.NoteShield(ShieldMode.Full, 300, new ShieldResult([], 0, false, 0), []);
        d.BeginBurst(BurstTier.Quiet);
        var e = Written(d);
        Assert.Equal("front", e["tier"]); // the most visible one stands
        Assert.Equal(3, e["bursts"]);
        Assert.Equal(380L, e["hold_ms"]);
        Assert.Equal("all", e["shield"]);
        Assert.Equal(0, e["peek"]);
    }

    [Fact]
    public void PeeksAreCounted()
    {
        var d = new DisturbanceRecord();
        d.BeginBurst(BurstTier.Peek);
        var e = Written(d);
        Assert.Equal("peek", e["tier"]);
        Assert.Equal(1, e["peek"]);
    }

    [Fact]
    public void CostliestActivationPathStands()
    {
        var d = new DisturbanceRecord();
        Assert.Null(Written(d)["act_path"]);
        d.NoteActivation(ActivationPath.Attach);
        d.NoteActivation(ActivationPath.Plain);
        d.NoteActivation(ActivationPath.None);
        var e = Written(d);
        Assert.Equal("attach", e["act_path"]);
        Assert.Equal(3, e["activations"]);
        d.NoteActivation(ActivationPath.Fail);
        Assert.Equal("fail", Written(d)["act_path"]);
    }

    [Fact]
    public void OneFailedGiveBackOrCursorRestoreMarksTheStep()
    {
        var d = new DisturbanceRecord();
        var e = Written(d);
        Assert.Null(e["giveback_ms"]); // no give-back needed: not a zero-ms success
        Assert.Null(e["giveback_ok"]);
        Assert.Null(e["cursor_restored"]);
        d.NoteGiveBack(350, true);
        d.NoteGiveBack(1500, false);
        d.NoteGiveBack(400, true);
        d.NoteCursor(true);
        d.NoteCursor(false);
        e = Written(d);
        Assert.Equal(2250L, e["giveback_ms"]);
        Assert.Equal(false, e["giveback_ok"]);
        Assert.Equal(false, e["cursor_restored"]);
    }

    [Fact]
    public void WaitStatsAddUpAcrossWaits()
    {
        var a = new WaitStats();
        Assert.Equal("first", a.Wake); // met on the first check
        a.NoteCheck(300);
        a.NoteWake(byEvent: false);
        a.NoteCheck(250);
        var b = new WaitStats();
        b.NoteCheck(40);
        b.NoteWake(byEvent: true);
        b.NoteCheck(-5); // a clock step back is not negative work
        b.End("timeout");
        a.Add(b);
        Assert.Equal((4, 590L, 1, 1, "timeout"), (a.Checks, a.CheckMs, a.WakesEvent, a.WakesPoll, a.Wake));
    }
}
