using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class TrayWindowTests
{
    static WindowInfo Win(string id = "w5", long handle = 0x1234, string title = "Telegram", WindowFlags flags = WindowFlags.None,
        string cls = "Qt673QWindowIcon", string app = "telegram") =>
        new(id, handle, 42, app, title, cls, "app", new Rect(10, 20, 800, 600), null, flags);

    static Dictionary<long, WindowInfo> Map(params WindowInfo[] ws) => ws.ToDictionary(w => w.Handle);

    static List<string> Diff(WindowInfo[] before, WindowInfo[] after) => WindowDelta.Parts(Map(before), after, 0, null);

    // ---- which hidden windows are tracked ----

    [Fact]
    public void KnownAppWindowHiddenToTrayIsTracked() =>
        Assert.True(TrayWindows.Tracked(known: true, all: false, owned: false, titled: true, toolWindow: false, appStyle: false, "Qt673QWindowIcon"));

    [Theory]
    [InlineData(true, true, false, "Chrome_WidgetWin_1")]   // owned popup
    [InlineData(false, false, false, "Chrome_WidgetWin_1")] // untitled helper
    [InlineData(false, true, true, "tooltips_class32")]     // tool window
    [InlineData(false, true, false, "#32768")]              // a menu the app hides instead of destroying
    public void HiddenMenusPopupsAndHelpersStayGone(bool owned, bool titled, bool tool, string cls) =>
        Assert.False(TrayWindows.Tracked(known: true, all: true, owned, titled, tool, appStyle: true, cls));

    [Fact]
    public void UnknownHiddenWindowsOnlyWithAllAndAMainWindowStyle()
    {
        Assert.False(TrayWindows.Tracked(known: false, all: false, false, true, false, appStyle: true, "Qt673QWindowIcon"));
        Assert.False(TrayWindows.Tracked(known: false, all: true, false, true, false, appStyle: false, "GDI+ Hook Window Class"));
        Assert.True(TrayWindows.Tracked(known: false, all: true, false, true, false, appStyle: true, "Qt673QWindowIcon"));
    }

    // ---- ref identity: handle + PID + process start time ----

    [Fact]
    public void SameHandleAndPidAfterAnAppRestartIsANewWindow()
    {
        Assert.True(TrayWindows.SameWindow(42, 1000, 42, 1000));
        Assert.False(TrayWindows.SameWindow(42, 1000, 42, 2000)); // the app restarted: a new wN, not the old stale one
        Assert.False(TrayWindows.SameWindow(42, 1000, 43, 1000)); // the handle went to another process
    }

    [Fact]
    public void UnreadableStartTimeIsNotCompared()
    {
        Assert.True(TrayWindows.SameWindow(42, 0, 42, 2000));
        Assert.True(TrayWindows.SameWindow(42, 1000, 42, 0));
        Assert.False(TrayWindows.SameWindow(42, 0, 43, 0));
    }

    [Fact]
    public void SavedIdRowsOfEveryLayoutLoad()
    {
        Assert.True(TrayWindows.Restorable([0x1234, 42, 5], 42, 1000, out bool seen)); // before start times
        Assert.True(seen);
        Assert.True(TrayWindows.Restorable([0x1234, 42, 5, 1000], 42, 1000, out seen)); // before the seen field
        Assert.True(seen);
        Assert.False(TrayWindows.Restorable([0x1234, 42, 5, 1000], 42, 2000, out _));
        Assert.True(TrayWindows.Restorable([0x1234, 42, 5, 1000, 0], 42, 1000, out seen)); // listed by all:true only
        Assert.False(seen);
        Assert.True(TrayWindows.Restorable([0x1234, 42, 5, 1000, 1], 42, 1000, out seen));
        Assert.True(seen);
        Assert.False(TrayWindows.Restorable([0x1234, 42, 5], 43, 1000, out _));
        Assert.False(TrayWindows.Restorable([0x1234, 42], 42, 1000, out _));
    }

    // ---- Δ with synthetic visibility transitions ----

    [Fact]
    public void HidingToTrayIsReportedAsHiddenNotGone()
    {
        var parts = Diff([Win()], [Win(flags: WindowFlags.Hidden)]);
        Assert.Equal(["w5 hidden"], parts);
    }

    [Fact]
    public void ReopeningFromTrayIsReportedAsShown() =>
        Assert.Equal(["w5 shown"], Diff([Win(flags: WindowFlags.Hidden)], [Win()]));

    [Fact]
    public void StayingHiddenIsNoNews() =>
        Assert.Empty(Diff([Win(flags: WindowFlags.Hidden)], [Win(flags: WindowFlags.Hidden)]));

    [Fact]
    public void ClosedForGoodIsStillGone()
    {
        Assert.Equal(["-w5"], Diff([Win(flags: WindowFlags.Hidden)], []));
        Assert.Equal(["-w5"], Diff([Win()], []));
    }

    [Fact]
    public void TitleChangeWhileHiddenAndNewHiddenWindowsAreLabelled()
    {
        Assert.Equal(["w5 hidden", "~w5 \"Telegram (3)\""], Diff([Win()], [Win(title: "Telegram (3)", flags: WindowFlags.Hidden)]));
        Assert.Equal(["+w7 app \"Slack\" slack hidden"],
            Diff([], [Win("w7", 0x77, "Slack", WindowFlags.Hidden, "Chrome_WidgetWin_1", "slack")]));
    }

    [Fact]
    public void VisibleWindowsReadAsBefore()
    {
        var a = Win("w1", 1, "A", cls: "Notepad", app: "notepad");
        var b = Win("w2", 2, "B", WindowFlags.Foreground | WindowFlags.Hung, "Notepad", "notepad");
        Assert.Equal(["+w2 app \"B\" notepad", "!w2 HUNG", "-w1", "fg=w2"], WindowDelta.Parts(Map(a), [b], 1, b));
    }

    [Fact]
    public void AHungWindowAnsweringAgainIsNews()
    {
        var hung = Win(flags: WindowFlags.Hung);
        Assert.Equal(["w5 responding"], Diff([hung], [Win()]));
        Assert.Empty(Diff([hung], [hung])); // still hung: said once already
    }

    [Fact]
    public void HiddenForegroundWindowIsNoNews()
    {
        var hiding = Win(flags: WindowFlags.Hidden | WindowFlags.Foreground);
        Assert.Equal(["w5 hidden"], WindowDelta.Parts(Map(Win()), [hiding], 1, hiding));
    }

    // ---- selectors, listing, reading, acting ----

    static WindowSelector Sel(string json) => WindowSelector.FromJson(JsonDocument.Parse(json).RootElement)!;

    [Fact]
    public void SelectorsMatchHiddenWindowsOnlyWhenAsked()
    {
        var hidden = Win(flags: WindowFlags.Hidden);
        Assert.False(Sel("""{"process":"telegram"}""").Matches(hidden));
        Assert.True(Sel("""{"process":"telegram"}""").Matches(Win()));
        var asked = Sel("""{"process":"telegram","hidden":true}""");
        Assert.True(asked.Matches(hidden));
        Assert.True(asked.Matches(Win()));
        Assert.Equal("{process:telegram,hidden:true}", asked.ToString());
        Assert.Equal("{process:telegram}", Sel("""{"process":"telegram","hidden":false}""").ToString());
    }

    [Fact]
    public void WindowLineSaysHiddenInsteadOfARect()
    {
        Assert.Equal("w5 app \"Telegram\" telegram hidden", Format.Window(Win(flags: WindowFlags.Hidden)));
        Assert.Equal("w5 app \"Telegram\" telegram " + Win().Bounds, Format.Window(Win()));
    }

    [Fact]
    public void HiddenQtWindowIsNotReadAndSaysHowToKeepItReadable()
    {
        var (read, note) = TrayWindows.ReadPlan("Qt673QWindowIcon", "telegram");
        Assert.False(read);
        Assert.Contains("close to taskbar", note);
        Assert.DoesNotContain("Telegram", TrayWindows.ReadPlan("Qt5QWindowIcon", "otherqtapp").Note);
        Assert.False(TrayWindows.ReadPlan("Chrome_WidgetWin_1", "discord").Read); // Electron: only after spike S16
        Assert.True(TrayWindows.ReadPlan("WindowsForms10.Window.8.app.0.1", "someapp").Read);
    }

    [Fact]
    public void ActingOnAHiddenWindowIsRefused()
    {
        var ex = Assert.Throws<UcaException>(() => TrayWindows.RefuseAct(Win(flags: WindowFlags.Hidden)));
        Assert.Equal(ErrorCodes.WindowHidden, ex.Code);
        Assert.Contains("never shows it", ex.Message);
        TrayWindows.RefuseAct(Win());
        TrayWindows.RefuseAct(null);
    }

    [Fact]
    public void ReadsOutsideObserveFollowTheReadPlan()
    {
        var electron = Win(flags: WindowFlags.Hidden, cls: "Chrome_WidgetWin_1", app: "discord");
        Assert.Equal(ErrorCodes.WindowHidden, Assert.Throws<UcaException>(() => TrayWindows.RefuseRead(electron)).Code);
        Assert.Throws<UcaException>(() => TrayWindows.RefuseRead(Win(flags: WindowFlags.Hidden)));
        TrayWindows.RefuseRead(Win(flags: WindowFlags.Hidden, cls: "WindowsForms10.Window.8.app.0.1", app: "someapp"));
        TrayWindows.RefuseRead(Win(cls: "Chrome_WidgetWin_1", app: "discord"));
        TrayWindows.RefuseRead(null);
    }
}
