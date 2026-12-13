using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class PathingRecoveryTests
{
    [Theory]
    [InlineData("walk", "3", "12", 13, true)]
    [InlineData("walk", "3", "12", 12, false)]
    [InlineData("walk", "", "12", 30, false)]
    [InlineData("walk", "5", "12", 30, false)]
    [InlineData("walk", "1", "NaN", 30, false)]
    [InlineData("walk", "1", "0", 30, false)]
    [InlineData("fly", "1", "1", 30, false)]
    [InlineData("swim", "1", "1", 30, false)]
    [InlineData("climb", "1", "1", 30, false)]
    public void RecoveryRequiresOptInAndReadyWalkingSlot(string mode, string slot, string interval, int elapsed, bool expected)
    {
        var config = new PathingPartyConfig { GuardianAvatarIndex = slot, GuardianElementalSkillSecondInterval = interval };
        bool Eligible() => PathExecutor.CanGuardBeforeRecovery(config, mode, TimeSpan.FromSeconds(elapsed));
        Assert.False(Eligible());
        config.GuardianOnStuck = true;
        Assert.Equal(expected, Eligible());
        config.Enabled = false;
        Assert.False(Eligible());
    }

    [Fact]
    public void OnlyExplicitEndConditionIsSuccessful()
    {
        Assert.False(PathExecutor.ReachedEnd(new HandledException("当前点位无法被识别"), 0, 0));
        Assert.False(PathExecutor.ReachedEnd(new HandledException("达成结束条件，结束地图追踪"), 0, 0));
        Assert.True(PathExecutor.ReachedEnd(new PathExecutor.RouteGoalReached(), 0, 0));
        Assert.False(PathExecutor.ReachedEnd(new PathExecutor.RouteGoalReached(), 0, 1));
    }
}
