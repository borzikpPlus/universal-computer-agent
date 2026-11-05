using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P1.T1b: observe reads covered and minimized windows where they are and says honestly what that gives.</summary>
public class QuietReadTests
{
    static Fixture Get(string name) => Corpus.All().Single(f => f.Name == name);

    static (QuietReadResult Read, FixtureReader Reader) Read(Fixture f)
    {
        var r = new FixtureReader(f);
        return (QuietRead.Read(f.Window, r), r);
    }

    [Fact]
    public void FirefoxCoveredRendersTheHonestNoteAndNoBackgroundTab()
    {
        var f = Get("firefox-covered");
        var text = f.Render();
        Assert.Contains("(Firefox hides content while covered; not seen uncovered in this session)", text);
        Assert.DoesNotContain("Background", text);
        // Nothing of the offscreen trees at all: no element lines below the window line.
        Assert.DoesNotMatch(new Regex(@"^\s*e\d+ ", RegexOptions.Multiline), text.Split('\n', 2)[1]);
    }

    [Fact]
    public void FirefoxCoveredAnswersWithTheLinesLastSeen()
    {
        var f = Get("firefox-covered");
        var (read, _) = Read(f);
        var body = QuietRead.Render(f.Window, read, new TreeOptions(), bridge: false, lastSeen: (42_500, "e5 link \"Example link 1\"\n"));
        Assert.True(body.Hidden);
        Assert.Equal("", body.Tree); // a hidden read never replaces what was last seen
        Assert.StartsWith("(Firefox hides content while covered; last seen 42s ago, refs may be stale)\n⟦untrusted:ui⟧\ne5 link", body.Text);
        Assert.DoesNotContain("Background", body.Text);
    }

    [Fact]
    public void FirefoxCoveredWithTheExtensionPointsAtTabs()
    {
        var f = Get("firefox-covered");
        var body = QuietRead.Render(f.Window, Read(f).Read, new TreeOptions(), bridge: true, lastSeen: (1000, "e5 link \"x\"\n"));
        Assert.Equal("(Firefox hides content while covered; pages via tab refs: observe {tabs:true})\n", body.Text);
    }

    [Fact]
    public void FirefoxInFrontIsNotTreatedAsCovered()
    {
        var f = Get("firefox-covered");
        var front = f.Window with { Flags = WindowFlags.Foreground };
        Assert.False(QuietRead.HidesWhileCovered(front, f.Root, 0));
        // Large trees that show content are not hidden ones, covered or not.
        foreach (var other in Corpus.All().Where(x => x.Name is "qt-chat" or "ide-3k" or "electron-partial"))
            Assert.False(QuietRead.Render(other.Window, Read(other).Read, new TreeOptions(), false, null).Hidden, other.Name);
    }

    [Fact]
    public void MinimizedQtUsesTheRestoredRect()
    {
        var f = Get("minimized-qt");
        var (read, r) = Read(f);
        Assert.Equal(new Rect(100, 100, 1500, 1125), read.Viewport);
        Assert.Equal(read.Viewport, r.Viewport); // the walk itself was bounded by it, not by the iconic stub
        Assert.Equal(QuietRead.ApproxNote, read.Note);
        var text = f.Render();
        Assert.Contains("(minimized: positions approximate)", text);
        Assert.Contains("\"Send\"", text);
        Assert.Contains("\"Write a message…\"", text);
    }

    [Fact]
    public void MinimizedFromMaximizedUsesTheWorkArea()
    {
        // WPF_RESTORETOMAXIMIZED: the window restores, and its content stays laid out, at the work area.
        Assert.Equal(new Rect(0, 0, 1920, 1040), QuietRead.Restored(Corpus.MaximizedNormal, toMaximized: true, Corpus.OneMonitor));
        Assert.Equal(Corpus.MaximizedNormal, QuietRead.Restored(Corpus.MaximizedNormal, toMaximized: false, Corpus.OneMonitor));
        var f = Get("minimized-qt-maximized");
        Assert.Equal(new Rect(0, 0, 1920, 1040), Read(f).Read.Viewport);
        var text = f.Render();
        Assert.Contains("\"Send\"", text);
        Assert.Contains("\"Write a message…\"", text);
        // The normal rect alone would win the intersection count and cut the input and Send off.
        var cut = (f with { Restored = Corpus.MaximizedNormal }).Render();
        Assert.DoesNotContain("\"Send\"", cut);
        // The -32000 candidate gets the maximized size too.
        Assert.Equal(new Rect(-32000, -32000, 1920, 1040),
            QuietRead.MinimizedViewport([new(-32000, -32000, 1920, 1040)], QuietRead.Restored(Corpus.MaximizedNormal, true, Corpus.OneMonitor)));
    }

    [Fact]
    public void MinimizedFirefoxGetsOneNote()
    {
        var f = Get("firefox-covered");
        var min = f with { Window = f.Window with { Flags = WindowFlags.Minimized }, Restored = f.Root.Bounds };
        var text = min.Render();
        Assert.Contains("hides content while minimized", text);
        Assert.DoesNotContain(QuietRead.ApproxNote, text);
    }

    [Fact]
    public void MinimizedWin32UsesTheOffsetRect()
    {
        var f = Get("minimized-win32");
        var (read, _) = Read(f);
        Assert.Equal(new Rect(-32000, -32000, 960, 640), read.Viewport);
        var text = f.Render();
        Assert.Contains("(minimized: positions approximate)", text);
        Assert.Contains("menuitem \"File\"", text);
        Assert.Contains("\"Text editor\"", text);
    }

    [Fact]
    public void MinimizedChromiumIsReadWholeAndLabelledStale()
    {
        var f = Get("minimized-chromium");
        var (read, r) = Read(f);
        Assert.Null(read.Viewport);
        Assert.Null(r.Viewport);
        Assert.Equal(QuietRead.StaleNote, read.Note);
        var text = f.Render();
        Assert.Contains("(minimized: may be stale or incomplete)", text);
        Assert.Contains("\"Widget 0\"", text);
        Assert.Contains("\"Refresh\"", text);
    }

    [Fact]
    public void SuspendedUwpMakesNoUiaCall()
    {
        var f = Get("uwp-minimized");
        var (read, r) = Read(f);
        Assert.Equal(0, r.UiaCalls);
        Assert.Null(read.Root);
        Assert.Equal(QuietRead.SuspendedNote, read.Note);
        var body = QuietRead.Render(f.Window, read, new TreeOptions(), false, null);
        Assert.Equal(QuietRead.SuspendedNote, body.Text);
        // A minimized UWP frame that still hosts its CoreWindow is read like any other window.
        var hosted = f with { Suspended = false };
        Assert.True(Read(hosted).Reader.UiaCalls > 0);
    }

    [Fact]
    public void WindowsNotMinimizedReadAsBefore()
    {
        foreach (var f in Corpus.All().Where(x => !x.Window.Has(WindowFlags.Minimized)))
        {
            var (read, r) = Read(f);
            Assert.Equal(f.Window.Bounds, read.Viewport);
            Assert.Null(read.Note);
            Assert.Equal(1, r.UiaCalls); // the snapshot only: no extra round trip
        }
    }

    [Fact]
    public void ViewportFallsBackToWhatTheRootReports()
    {
        // No placement: the rects' own extent.
        Assert.Equal(new Rect(-32000, -32000, 960, 640),
            QuietRead.MinimizedViewport([new(-32000, -32000, 960, 640), new(-31992, -31969, 944, 20)], null));
        // Nothing reported: the restored rect, else no filter.
        Assert.Equal(new Rect(5, 5, 10, 10), QuietRead.MinimizedViewport([], new Rect(5, 5, 10, 10)));
        Assert.Null(QuietRead.MinimizedViewport([], null));
        // The root's rects match neither place: they win over a placement that does not fit them.
        Assert.Equal(new Rect(5000, 0, 100, 100), QuietRead.MinimizedViewport([new(5000, 0, 100, 100)], new Rect(0, 0, 800, 600)));
    }

    [Fact]
    public void WorkspaceCoordinatesShiftByTheTaskbar()
    {
        MonitorInfo[] monitors =
        [
            new(1, new(0, 0, 1920, 1080), new(0, 40, 1920, 1040), 96, true),       // taskbar at the top
            new(2, new(1920, 0, 1920, 1080), new(1980, 0, 1860, 1080), 96, false),  // taskbar on the left
        ];
        Assert.Equal(new Rect(100, 140, 800, 600), QuietRead.FromWorkspace(new(100, 100, 800, 600), monitors));
        Assert.Equal(new Rect(2060, 100, 800, 600), QuietRead.FromWorkspace(new(2000, 100, 800, 600), monitors));
        Assert.Equal(new Rect(1, 2, 3, 4), QuietRead.FromWorkspace(new(1, 2, 3, 4), []));
    }

    [Fact]
    public void AgeIsShortAndRounded()
    {
        var w = Get("firefox-covered").Window;
        Assert.Contains("last seen 0s ago", QuietRead.CoveredNote(w, 400));
        Assert.Contains("last seen 3m ago", QuietRead.CoveredNote(w, 200_000));
        Assert.Contains("last seen 2h ago", QuietRead.CoveredNote(w, 7_300_000));
        Assert.Contains("hides content while minimized", QuietRead.CoveredNote(w with { Flags = WindowFlags.Minimized }, null));
    }

    // ---- grep gate: nothing that shows or activates a window is reachable from observe, capture or wait ---------

    static string Src(string rel, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", rel)));

    static readonly Regex Peek = new(@"\b(Activate|ShowWindow|Raise|PinOnTop|SetForegroundWindow|BringWindowToTop|InFront|ForegroundAsync|BringBrowserWindow)\s*\(|\bForeground\s*(<[^>]*>)?\s*\(\s*\(");

    [Fact]
    public void ObserveCaptureAndWaitNeverActivate()
    {
        // Agent.cs holds observe and capture (and their helpers); the wait section lives in Agent.Act.cs.
        var agent = Src(Path.Combine("Uca.Host", "Agent.cs"));
        Assert.Contains("public string Observe(", agent);
        Assert.Contains("CaptureTool(", agent);
        Assert.DoesNotMatch(Peek, agent);
        var act = Src(Path.Combine("Uca.Host", "Agent.Act.cs"));
        int start = act.IndexOf("// ---- wait / conditions", StringComparison.Ordinal);
        Assert.True(start >= 0, "wait section marker moved");
        int end = act.IndexOf("// ----", start + 10, StringComparison.Ordinal);
        var wait = end < 0 ? act[start..] : act[start..end];
        Assert.Contains("Task<string> Wait(", wait);
        Assert.DoesNotMatch(Peek, wait);
        Assert.DoesNotContain("InFront", Src(Path.Combine("Uca.Host", "Agent.Foreground.cs")));
        // The observe entry point and its tab path (the act section that follows may bring a browser in front).
        var browser = Src(Path.Combine("Uca.Host", "Agent.Browser.cs"));
        int obs = browser.IndexOf("// ---- observe", StringComparison.Ordinal), actAt = browser.IndexOf("// ---- act", StringComparison.Ordinal);
        Assert.True(obs >= 0 && actAt > obs, "observe section markers moved");
        Assert.Contains("ObserveAsync(", browser[obs..actAt]);
        Assert.DoesNotMatch(Peek, browser[obs..actAt]);
    }
}
