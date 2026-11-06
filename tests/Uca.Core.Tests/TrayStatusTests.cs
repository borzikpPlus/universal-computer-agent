using Uca.Core;

namespace Uca.Core.Tests;

public class TrayStatusTests
{
    static RecentActions.Entry E(string action = "click", string? app = "notepad", string? title = "Безымянный – Блокнот",
        bool ok = true, string? code = null, int sec = 5) =>
        new(new DateTime(2026, 11, 6, 12, 31, sec), action, app, title, ok, code);

    [Fact]
    public void TooltipStates()
    {
        Assert.Equal("UCA: управление отключено", TrayText.Tooltip(disabled: true, busy: true, "click · notepad"));
        Assert.Equal("UCA: готов", TrayText.Tooltip(false, busy: false, "click · notepad"));
        Assert.Equal("UCA: агент работает", TrayText.Tooltip(false, busy: true, null));
        Assert.Equal("UCA: click · notepad", TrayText.Tooltip(false, true, TrayText.Current("click", "notepad")));
        Assert.Equal("UCA: key", TrayText.Tooltip(false, true, TrayText.Current("key", null)));
    }

    [Fact]
    public void TooltipFitsTheNotifyIconLimit()
    {
        var t = TrayText.Tooltip(false, true, TrayText.Current("double_click", new string('x', 200)));
        Assert.True(t.Length <= TrayText.TooltipMax, t);
        Assert.EndsWith("…", t);
    }

    [Fact]
    public void MenuLineHasTimeActionAppAndTitle() =>
        Assert.Equal("12:31:05  click  notepad  — Безымянный – Блокнот", TrayText.MenuLine(E()));

    [Fact]
    public void MenuLineMarksAFailureWithItsCode()
    {
        Assert.EndsWith("  ✗ STALE_REF", TrayText.MenuLine(E(ok: false, code: "STALE_REF")));
        Assert.EndsWith("  ✗ ошибка", TrayText.MenuLine(E(ok: false)));
    }

    [Fact]
    public void MenuLineDoublesAmpersandsAndFlattensTitles()
    {
        var line = TrayText.MenuLine(E(app: "chrome:a&b.com", title: "Tom & Jerry\r\nline two"));
        Assert.Contains("a&&b.com", line);
        Assert.Contains("Tom && Jerry line two", line);
        Assert.DoesNotContain("\n", line);
    }

    [Fact]
    public void MenuLineWithoutAppOrTitle() =>
        Assert.Equal("12:31:05  navigate", TrayText.MenuLine(E("navigate", app: null, title: null)));

    [Fact]
    public void LongTitlesAreClipped()
    {
        var line = TrayText.MenuLine(E(title: new string('t', 500)));
        Assert.True(line.Length < 140, line);
    }

    [Fact]
    public void KeepsTheLastFiftyNewestFirst()
    {
        var r = new RecentActions(50);
        for (int i = 0; i < 60; i++) r.Add(E(action: "a" + i));
        var snap = r.Snapshot();
        Assert.Equal(50, snap.Length);
        Assert.Equal("a59", snap[0].Action);
        Assert.Equal("a10", snap[^1].Action);
    }

    /// <summary>The acceptance's "no text fields": an entry cannot carry typed text, only what the menu shows.</summary>
    [Fact]
    public void EntryHasNoTextField()
    {
        var props = typeof(RecentActions.Entry).GetProperties().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["Action", "App", "At", "Code", "Ok", "Title"], props);
    }
}
