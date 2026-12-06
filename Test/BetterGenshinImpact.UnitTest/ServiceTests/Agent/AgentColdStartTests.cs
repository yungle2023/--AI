using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public sealed class AgentColdStartTests
{
    private const string InstallRoot = @"C:\Program Files\BetterGI.Modular";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task AuthorizedColdStartLaunchesOnceAndWaitsUntilReady()
    {
        var statuses = new Queue<AgentInstanceStatusReport>(
        [
            new() { State = AgentConnectionStates.InstalledNotRunning },
            Running(ready: false),
            Running()
        ]);
        var launches = 0;
        var result = await AgentColdStart.EnsureReadyAsync(InstallRoot,
            _ => Task.FromResult(statuses.Dequeue()),
            _ => Task.FromResult(++launches == 1),
            Timeout, TimeSpan.Zero, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(statuses);
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task ClosedInstallationWithoutAuthorizationIsNotStarted()
    {
        var result = await AgentColdStart.EnsureReadyAsync(InstallRoot,
            _ => Task.FromResult(new AgentInstanceStatusReport { State = AgentConnectionStates.InstalledNotRunning }),
            _ => Task.FromResult(false),
            Timeout, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal("startup_not_authorized", result?.ErrorCode);
    }

    [Theory]
    [InlineData(InstallRoot, true, true, null)]
    [InlineData(InstallRoot, false, true, "agent_disabled_by_user")]
    [InlineData(InstallRoot, true, false, "agent_execute_denied")]
    [InlineData(@"C:\AnotherInstall", true, true, "install_root_mismatch")]
    public async Task RunningInstanceMustMatchInstallRootAndAllowExecution(
        string root, bool agentEnabled, bool allowExecute, string? expectedCode)
    {
        var result = await AgentColdStart.EnsureReadyAsync(InstallRoot,
            _ => Task.FromResult(Running(root: root, agentEnabled: agentEnabled, allowExecute: allowExecute)),
            _ => throw new InvalidOperationException("A running instance must not be launched again."),
            Timeout, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(expectedCode, result?.ErrorCode);
    }

    private static AgentInstanceStatusReport Running(bool ready = true, string root = InstallRoot,
        bool agentEnabled = true, bool allowExecute = true) => new()
    {
        State = AgentConnectionStates.Running,
        Instance = new AgentHelloResponse
        {
            InstallRoot = root,
            Ready = ready,
            AgentEnabled = agentEnabled,
            AllowExecute = allowExecute
        }
    };
}
