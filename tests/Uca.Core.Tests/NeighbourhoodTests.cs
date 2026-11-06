using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>P1.T7: an action on a window without a baseline shows the acted element's surroundings.</summary>
public class NeighbourhoodTests
{
    int _id;

    ElementNode Add(ElementNode parent, string role, string name = "")
    {
        var n = new ElementNode { Id = ++_id, Role = role, Name = name, Parent = parent, Bounds = new Rect(0, _id * 10, 100, 10) };
        parent.Children.Add(n);
        return n;
    }

    [Fact]
    public void TheContainerThatHoldsAFewControls()
    {
        // window > pane(sidebar: 6 buttons) + pane(editor > group > edit "Сообщение", button "Отправить")
        var root = new ElementNode { Id = ++_id, Role = "window", Name = "Чат" };
        var side = Add(root, "pane", "Боковая панель");
        for (int i = 0; i < 6; i++) Add(side, "button", $"Чат {i}");
        var editor = Add(root, "pane", "Редактор");
        var group = Add(editor, "group");
        var field = Add(group, "edit", "Сообщение");
        Add(group, "button", "Отправить");

        // The field's group has 2 controls, the editor pane too: climbing on to the window (8 controls).
        Assert.Same(root, Format.Around(root, field.Id));
        // In the sidebar, its own pane already holds 6.
        Assert.Same(side, Format.Around(root, side.Children[0].Id));
    }

    [Fact]
    public void AnUnknownElementGivesTheWholeTree()
    {
        var root = new ElementNode { Id = ++_id, Role = "window" };
        Add(root, "button", "OK");
        Assert.Same(root, Format.Around(root, 0));
        Assert.Same(root, Format.Around(root, 999));
    }

    [Fact]
    public void ClimbsAtMostFourLevels()
    {
        var root = new ElementNode { Id = ++_id, Role = "window" };
        var deep = root;
        for (int i = 0; i < 7; i++) deep = Add(deep, "group");
        var button = Add(deep, "button", "Глубоко");
        var scope = Format.Around(root, button.Id);
        int depth = 0;
        for (var n = scope; n.Parent is { } p; n = p) depth++;
        Assert.Equal(4, depth); // 8 levels deep, 4 up: not the whole window
    }
}
