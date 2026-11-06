using Uca.Core;

namespace Uca.Core.Tests;

public class ScreenReaderModeTests
{
    static ElementNode Tree(params string[] names)
    {
        var root = new ElementNode { Id = 1, Role = "window", Name = "VS Code" };
        int id = 1;
        foreach (var n in names) root.Children.Add(new ElementNode { Id = ++id, Role = "button", Name = n, Parent = root });
        return root;
    }

    [Fact]
    public void VsCodesStatusItemGivesOneNote()
    {
        var note = ScreenReaderMode.Note("code", Tree("Ln 5, Col 2", "Screen Reader Optimized"));
        Assert.NotNull(note);
        Assert.Contains("editor.accessibilitySupport", note);
        Assert.NotNull(ScreenReaderMode.Note("code", Tree("Оптимизировано для средства чтения с экрана")));
    }

    [Fact]
    public void NothingWithoutTheSignOrForOtherApps()
    {
        Assert.Null(ScreenReaderMode.Note("code", Tree("Ln 5, Col 2", "UTF-8")));
        Assert.Null(ScreenReaderMode.Note("notepad", Tree("Screen Reader Optimized")));
        Assert.True(ScreenReaderMode.Watched("code"));
        Assert.False(ScreenReaderMode.Watched("telegram"));
    }
}
