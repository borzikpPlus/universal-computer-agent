using Uca.Core;

namespace Uca.Core.Tests;

public class ActivationPlanTests
{
    [Theory]
    [InlineData(true, false, true, true)]   // UCA's input last: plain first, Alt if it is refused anyway
    [InlineData(false, false, false, true)] // the user's input last: plain would only flash the taskbar
    [InlineData(true, true, true, false)]   // a held Shift: never inject Alt (layout switch)
    [InlineData(false, true, false, false)] // neither: AttachThreadInput only
    public void PathsFollowWhoseInputIsLastAndTheModifiers(bool owns, bool modifier, bool plain, bool alt) =>
        Assert.Equal((plain, alt), ActivationPlan.Choose(owns, modifier));
}
