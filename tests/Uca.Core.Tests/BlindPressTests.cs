using Uca.Core;

namespace Uca.Core.Tests;

public class BlindPressTests
{
    // 'click w9' used to press the window centre without the gate ever seeing what lies there.
    [Theory]
    [InlineData("click")]
    [InlineData("double_click")]
    [InlineData("right_click")]
    [InlineData("invoke")]
    [InlineData("toggle")]
    [InlineData("expand")]
    [InlineData("collapse")]
    [InlineData("select")]
    [InlineData("drag")]
    public void BareWindowPressIsRefused(string action) => Assert.True(RiskClassifier.BlindPress(action, hasElement: false, hasPoint: false));

    [Theory]
    [InlineData("click", true, false)]
    [InlineData("click", false, true)]
    [InlineData("invoke", true, false)]
    [InlineData("drag", false, true)]
    [InlineData("double_click", true, true)]
    public void NamedElementOrPointPasses(string action, bool element, bool point) =>
        Assert.False(RiskClassifier.BlindPress(action, element, point));

    // Window-level actions that press nothing keep working on a bare window ref.
    [Theory]
    [InlineData("hover")]
    [InlineData("scroll")]
    [InlineData("focus")]
    [InlineData("key")]
    [InlineData("type")]
    [InlineData("set_value")]
    [InlineData("window")]
    [InlineData("launch")]
    public void NonPressActionsPass(string action) => Assert.False(RiskClassifier.BlindPress(action, hasElement: false, hasPoint: false));
}
