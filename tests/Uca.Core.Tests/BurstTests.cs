using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>A fresh directory per test, removed afterwards.</summary>
public abstract class TempDirTest : IDisposable
{
    protected readonly string Dir = Path.Combine(Path.GetTempPath(), "uca-tests-" + Guid.NewGuid().ToString("N"));
    protected TempDirTest() => Directory.CreateDirectory(Dir);
    public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } }

    protected static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Relative path → content of every file under dir.</summary>
    protected static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllText, StringComparer.OrdinalIgnoreCase);
}

public class BurstRecordTests : TempDirTest
{
    string FilePath => Path.Combine(Dir, "burst.txt");

    [Fact]
    public void EveryChangeIsOnDiskAndAnEmptyRecordLeavesNoFile()
    {
        var r = new BurstRecord(FilePath);
        r.Pin(0x1234, 77);
        r.KeyDown(0x12);
        r.KeyDown(0x01);
        r.ClipboardSwapped(true);
        var s = BurstRecord.Load(FilePath); // what a restarted daemon would read after a crash right here
        Assert.Equal(0x1234, s.Pinned);
        Assert.Equal(77, s.PinnedPid);
        Assert.Equal(new ushort[] { 0x12, 0x01 }, s.Keys);
        Assert.True(s.Clipboard);

        r.KeyUp(0x12);
        Assert.Equal(new ushort[] { 0x01 }, BurstRecord.Load(FilePath).Keys);
        r.Unpin(0x1234);
        r.KeyUp(0x01);
        r.ClipboardSwapped(false);
        Assert.False(File.Exists(FilePath));
        Assert.True(BurstRecord.Load(FilePath).IsEmpty);
    }

    [Fact]
    public void UnpinOfAnotherWindowKeepsThePin()
    {
        var r = new BurstRecord(FilePath);
        r.Pin(5, 1);
        r.Unpin(6);
        Assert.Equal(5, BurstRecord.Load(FilePath).Pinned);
    }

    [Fact]
    public void RepeatedKeyDownIsRecordedOnce()
    {
        var r = new BurstRecord(null);
        r.KeyDown(0x12);
        r.KeyDown(0x12);
        Assert.Equal(new ushort[] { 0x12 }, r.State.Keys);
    }

    [Fact]
    public void SetClearsALeftoverFile()
    {
        Put(FilePath, "clipboard\n");
        new BurstRecord(FilePath).Set(BurstState.None); // in-memory state is already empty: still written
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage\n\0\0")]
    [InlineData("pinned x y\nkeys a b\n")]
    public void TornOrForeignRecordIsEmpty(string text)
    {
        Put(FilePath, text);
        Assert.True(BurstRecord.Load(FilePath).IsEmpty);
    }

    [Fact]
    public void ParsesWhatItWrites()
    {
        var s = new BurstState(42, 9, [0x10, 0x5B], true);
        var back = BurstState.Parse(s.Serialize());
        Assert.Equal((42L, 9, true), (back.Pinned, back.PinnedPid, back.Clipboard));
        Assert.Equal(s.Keys, back.Keys);
    }

    [Fact]
    public void LeftoverKeepsOnlyTheClipboard()
    {
        Assert.True(new BurstState(1, 2, [3], false).Leftover.IsEmpty);
        var left = new BurstState(1, 2, [3], true).Leftover;
        Assert.Equal((0L, 0, 0, true), (left.Pinned, left.PinnedPid, left.Keys.Count, left.Clipboard));
    }
}

public class BurstRecoveryTests
{
    static BurstRecovery Plan(BurstState s, int? pid = 7, bool topmost = true, params ushort[] down) =>
        BurstRecovery.Plan(s, _ => pid, _ => topmost, vk => down.Contains(vk));

    [Fact]
    public void UnpinsTheRecordedWindowAndReleasesHeldKeys()
    {
        var p = Plan(new BurstState(100, 7, [0x12, 0x01], false), down: [0x12, 0x01]);
        Assert.Equal(100, p.Unpin);
        Assert.Equal(new ushort[] { 0x12, 0x01 }, p.KeyUps);
        Assert.False(p.ClipboardNote);
    }

    [Fact]
    public void HandleNowOwnedByAnotherProcessIsLeftAlone() => Assert.Equal(0, Plan(new BurstState(100, 7, [], false), pid: 8).Unpin);

    [Fact]
    public void ClosedWindowIsLeftAlone() => Assert.Equal(0, Plan(new BurstState(100, 7, [], false), pid: null).Unpin);

    [Fact]
    public void WindowNoLongerTopmostIsLeftAlone() => Assert.Equal(0, Plan(new BurstState(100, 7, [], false), topmost: false).Unpin);

    [Fact]
    public void KeyUpsOnlyForRecordedKeysStillDown()
    {
        // Shift is down too, but UCA never pressed it (the user holds it): no key-up for it.
        var p = Plan(new BurstState(0, 0, [0x12, 0x11], false), down: [0x12, 0x10]);
        Assert.Equal(new ushort[] { 0x12 }, p.KeyUps);
    }

    [Fact]
    public void SwappedClipboardAsksForANote() => Assert.True(Plan(new BurstState(0, 0, [], true)).ClipboardNote);

    [Fact]
    public void EmptyRecordDoesNothing()
    {
        var p = Plan(BurstState.None, down: [0x12]);
        Assert.Equal((0L, 0, false), (p.Unpin, p.KeyUps.Count, p.ClipboardNote));
    }
}

public class EvidenceTests
{
    static Func<Task<string>> Throws(Exception ex) => () => throw ex;

    [Fact]
    public async Task ThrowingEffectsKeepTheActionDone()
    {
        var logged = new List<Exception>();
        var text = await Evidence.Safe(Throws(new InvalidOperationException("tree walk failed")), logged.Add);
        Assert.Equal(Evidence.Unavailable, text);
        Assert.Single(logged);
    }

    [Fact]
    public async Task ThrowingAfterAnAwaitToo()
    {
        var text = await Evidence.Safe(async () => { await Task.Yield(); throw new NullReferenceException(); });
        Assert.Equal(Evidence.Unavailable, text);
    }

    [Fact]
    public async Task ExpectedFailuresAreNotLoggedAsBugs()
    {
        var logged = new List<Exception>();
        Assert.Equal(Evidence.Unavailable, await Evidence.Safe(Throws(new UcaException(ErrorCodes.StaleRef, "window closed")), logged.Add));
        Assert.Equal(Evidence.Unavailable, await Evidence.Safe(() => Task.FromCanceled<string>(new CancellationToken(true)), logged.Add));
        Assert.Empty(logged);
    }

    [Fact]
    public void SyncDeltaThatThrows() => Assert.Equal(Evidence.Unavailable, Evidence.Safe(new Func<string>(() => throw new IOException())));

    [Fact]
    public async Task WorkingEffectsPassThrough()
    {
        Assert.Equal("w5 changed:\n", await Evidence.Safe(() => Task.FromResult("w5 changed:\n")));
        Assert.Equal("", Evidence.Safe(() => ""));
    }
}

public class BinStoreTests : TempDirTest
{
    string Bin => Path.Combine(Dir, "bin");
    string Build => Path.Combine(Dir, "build");

    void Version(string dir, string v, params string[] extra)
    {
        Put(Path.Combine(dir, BinStore.Exe), "exe " + v);
        Put(Path.Combine(dir, "extension", "manifest.json"), "manifest " + v);
        foreach (var e in extra) Put(Path.Combine(dir, e), e + " " + v);
    }

    [Fact]
    public void PrevSitsBesideBin()
    {
        Assert.Equal(Path.Combine(Dir, "bin.prev"), BinStore.Prev(Bin));
        Assert.Equal(Path.Combine(Dir, "bin.prev"), BinStore.Prev(Bin + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void InstallKeepsThePreviousVersionAndRollbackRestoresItExactly()
    {
        Version(Bin, "1", "old.dll");
        var v1 = Snapshot(Bin);
        Version(Build, "2", "new.dll");

        Assert.True(BinStore.ShouldKeepPrevious(Build, Bin));
        BinStore.KeepPrevious(Bin);
        BinStore.Mirror(Build, Bin, prune: false);
        Assert.Equal("exe 2", File.ReadAllText(Path.Combine(Bin, BinStore.Exe)));
        Assert.Equal(v1, Snapshot(BinStore.Prev(Bin)));

        Assert.True(BinStore.Rollback(Bin));
        Assert.Equal(v1, Snapshot(Bin)); // new.dll from version 2 is gone too
    }

    [Fact]
    public void KeptPreviousIsAnExactCopyNotAnOverlay()
    {
        Version(BinStore.Prev(Bin), "0", "stale.dll");
        Version(Bin, "1");
        BinStore.KeepPrevious(Bin);
        Assert.Equal(Snapshot(Bin), Snapshot(BinStore.Prev(Bin)));
    }

    [Fact]
    public void RollbackWithoutPreviousTouchesNothing()
    {
        Version(Bin, "1");
        var before = Snapshot(Bin);
        Assert.False(BinStore.Rollback(Bin));
        Put(Path.Combine(BinStore.Prev(Bin), "half.dll"), "no exe here"); // an interrupted snapshot is no version either
        Assert.False(BinStore.Rollback(Bin));
        Version(BinStore.Prev(Bin), "0"); // nor one cut off after the exe was copied: no completion mark
        Assert.False(BinStore.Rollback(Bin));
        Assert.Equal(before, Snapshot(Bin));
    }

    [Fact]
    public void ReinstallingTheSameBuildKeepsTheRealPreviousVersion()
    {
        Version(Bin, "1");
        var v1 = Snapshot(Bin);
        Version(Build, "2");
        foreach (var _ in new[] { 1, 2 }) // install v2, then install v2 again
        {
            if (BinStore.ShouldKeepPrevious(Build, Bin)) BinStore.KeepPrevious(Bin);
            BinStore.Mirror(Build, Bin, prune: false);
        }
        Assert.False(BinStore.ShouldKeepPrevious(Build, Bin));
        Assert.True(BinStore.Rollback(Bin));
        Assert.Equal(v1, Snapshot(Bin));
    }

    [Fact]
    public void ARebuildIsANewVersionEvenWithTheSameSizes()
    {
        Version(Bin, "1");
        Version(Build, "1");
        File.SetLastWriteTimeUtc(Path.Combine(Build, BinStore.Exe), DateTime.UtcNow.AddMinutes(1));
        Assert.True(BinStore.ShouldKeepPrevious(Build, Bin));
    }

    [Fact]
    public void NoSnapshotWhenInstallingOntoItselfFromPrevOrIntoEmptyBin()
    {
        Assert.False(BinStore.ShouldKeepPrevious(Build, Bin)); // first install: nothing to keep
        Version(Bin, "1");
        Assert.False(BinStore.ShouldKeepPrevious(Bin, Bin));
        Assert.False(BinStore.ShouldKeepPrevious(Bin + Path.DirectorySeparatorChar, Bin));
        Assert.False(BinStore.ShouldKeepPrevious(BinStore.Prev(Bin), Bin)); // would overwrite the files being installed
        Version(Build, "22"); // another length: file times written moments apart can be equal
        Assert.True(BinStore.ShouldKeepPrevious(Build, Bin));
    }

    [Fact]
    public void RenamedAsideLeftoversAreNeitherCopiedNorKept()
    {
        Version(Bin, "1");
        Put(Path.Combine(Bin, BinStore.Exe + ".old-123"), "locked once");
        BinStore.KeepPrevious(Bin);
        Assert.False(File.Exists(Path.Combine(BinStore.Prev(Bin), BinStore.Exe + ".old-123")));
        Version(Build, "2");
        BinStore.Mirror(Build, Bin, prune: false);
        Assert.False(File.Exists(Path.Combine(Bin, BinStore.Exe + ".old-123"))); // cleaned up at the next copy
    }

    [Fact]
    public void FileHeldOpenIsRenamedAsideAndReplaced()
    {
        Version(Bin, "1");
        Version(Build, "2");
        // FileShare.Delete is how a running exe is mapped: no overwrite, but rename works.
        using (new FileStream(Path.Combine(Bin, BinStore.Exe), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            BinStore.Mirror(Build, Bin, prune: true);
        Assert.Equal("exe 2", File.ReadAllText(Path.Combine(Bin, BinStore.Exe)));
        Assert.Single(Directory.EnumerateFiles(Bin, BinStore.Exe + ".old-*"));
    }
}
