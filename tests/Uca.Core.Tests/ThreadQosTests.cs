using Uca.Core;

namespace Uca.Core.Tests;

public class ThreadQosTests
{
    [Fact]
    public void HookOwnerGetsHighQosAndHighestPriority() =>
        Assert.Equal(new ThreadQosPlan(QosLevel.High, true), ThreadQos.For(ThreadRole.InputHooks, isPoolThread: false));

    [Fact]
    public void DedicatedBackgroundThreadGetsEcoQos() =>
        Assert.Equal(new ThreadQosPlan(QosLevel.Eco, false), ThreadQos.For(ThreadRole.Background, isPoolThread: false));

    [Theory]
    [InlineData(ThreadRole.InputHooks)]
    [InlineData(ThreadRole.Background)]
    public void PoolThreadsAreNeverTuned(ThreadRole role) => Assert.Equal(ThreadQosPlan.None, ThreadQos.For(role, isPoolThread: true));

    [Theory]
    [InlineData(QosLevel.High, 1u, 0u)]
    [InlineData(QosLevel.Eco, 1u, 1u)]
    [InlineData(QosLevel.Default, 0u, 0u)]
    public void ThrottlingMasksRoundTrip(QosLevel q, uint control, uint state)
    {
        Assert.Equal((control, state), ThreadQos.Throttling(q));
        Assert.Equal(q, ThreadQos.FromThrottling(control, state));
    }

    [Fact]
    public void StateWithoutControlBitIsSystemManaged() => Assert.Equal(QosLevel.Default, ThreadQos.FromThrottling(0, 1));

    [Fact]
    public void SelfCheckReportsAppliedState() =>
        Assert.Equal("qos uca-ui: want High/Highest, got High/Highest",
            ThreadQos.Describe("uca-ui", new(QosLevel.High, true), QosLevel.High, ThreadQos.PriorityHighest));

    [Fact]
    public void SelfCheckFlagsMismatch() =>
        Assert.Equal("qos uca-ui: want High/Highest, got Default/Normal MISMATCH",
            ThreadQos.Describe("uca-ui", new(QosLevel.High, true), QosLevel.Default, 0));

    [Fact]
    public void SelfCheckNeverClaimsWhatItCouldNotRead()
    {
        var line = ThreadQos.Describe("uca-ui", new(QosLevel.High, true), null, null, setError: 87);
        Assert.Equal("qos uca-ui: want High/Highest, got unknown/unknown unverified, set error 87", line);
    }

    [Fact]
    public void PriorityIsIgnoredWhenNotRequested() =>
        Assert.Equal("qos uca-journal: want Eco/any, got Eco/Normal",
            ThreadQos.Describe("uca-journal", new(QosLevel.Eco, false), QosLevel.Eco, 0));
}
