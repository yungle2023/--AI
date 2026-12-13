using System.Runtime.InteropServices;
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

    [Fact]
    public async Task StartAppModeAllowsWhenExecuteDisabledButBlocksWhenAgentDisabled()
    {
        var allowed = await AgentColdStart.EnsureReadyAsync(InstallRoot,
            _ => Task.FromResult(Running(allowExecute: false)),
            _ => Task.FromResult(false),
            Timeout, TimeSpan.Zero, CancellationToken.None,
            requireAllowExecute: false);
        Assert.Null(allowed);

        var blocked = await AgentColdStart.EnsureReadyAsync(InstallRoot,
            _ => Task.FromResult(Running(agentEnabled: false, allowExecute: false)),
            _ => Task.FromResult(false),
            Timeout, TimeSpan.Zero, CancellationToken.None,
            requireAllowExecute: false);
        Assert.Equal("agent_disabled_by_user", blocked?.ErrorCode);
    }

    [Fact]
    public void CandidateValidationRejectsTempAndSourceTreesButAcceptsCleanInstallLayout()
    {
        var tempInstall = Path.Combine(Path.GetTempPath(), $"bgi-auth-test-{Guid.NewGuid():N}", "BetterGI.Modular");
        Directory.CreateDirectory(Path.Combine(tempInstall, "Automation"));
        File.WriteAllBytes(Path.Combine(tempInstall, "BetterGI.exe"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(tempInstall, "Automation", "BetterGI.McpBridge.exe"), [0x4D, 0x5A]);

        try
        {
            Assert.False(AgentStartupAuthorization.ValidateCandidateInstallDirectory(tempInstall, null, true, out var tempReason));
            Assert.NotNull(tempReason);

            Assert.True(AgentStartupAuthorization.ValidateCandidateInstallDirectory(
                tempInstall, [@"C:\__BlockedPrefixOnly__"], true, out var cleanReason), cleanReason);

            var binSubdir = Path.Combine(tempInstall, "bin", "Release");
            Directory.CreateDirectory(Path.Combine(binSubdir, "Automation"));
            File.WriteAllBytes(Path.Combine(binSubdir, "BetterGI.exe"), [0x4D, 0x5A]);
            File.WriteAllBytes(Path.Combine(binSubdir, "Automation", "BetterGI.McpBridge.exe"), [0x4D, 0x5A]);
            Assert.False(AgentStartupAuthorization.ValidateCandidateInstallDirectory(
                binSubdir, [@"C:\__BlockedPrefixOnly__"], true, out _));

            File.WriteAllText(Path.Combine(tempInstall, "BetterGenshinImpact.csproj"), "<Project />");
            Assert.False(AgentStartupAuthorization.ValidateCandidateInstallDirectory(
                tempInstall, [@"C:\__BlockedPrefixOnly__"], true, out _));
        }
        finally
        {
            var root = Path.GetDirectoryName(tempInstall)!;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ForegroundWaitRequiresFourConsecutiveSamplesAndRetriesEveryEightSamples()
    {
        var readyTimeline = new Queue<bool>(
        [
            false, true, true, false, // 闪现 2 次后掉焦，计数归零
            false, false, false, false,
            false, true, true, true, true // 第 8 轮重试拉起后连续 4 次稳定
        ]);
        var currentReady = false;
        var sampleIndex = 0;
        var requests = new List<int>();

        var result = await AgentStartupForeground.WaitAsync(
            isReady: () => currentReady,
            requestForeground: () =>
            {
                requests.Add(sampleIndex);
                return Task.CompletedTask;
            },
            delay: (_, _) =>
            {
                sampleIndex++;
                if (readyTimeline.Count > 0)
                {
                    currentReady = readyTimeline.Dequeue();
                }

                return Task.CompletedTask;
            },
            token: CancellationToken.None,
            maxSamples: 30);

        Assert.True(result);
        Assert.Equal([0, 8], requests);
    }

    [Theory]
    [InlineData("ChatGPT", true)]
    [InlineData("Codex", true)]
    [InlineData("dsh", true)]
    [InlineData("Antigravity", true)]
    [InlineData("Claude", true)]
    [InlineData("Cursor", true)]
    [InlineData("DeepSeekDesktop", true)]
    [InlineData("Doubao", true)]
    [InlineData("doubao", true)]
    [InlineData("DoubaoHelper", false)]
    [InlineData("WindowsTerminal", true)]
    [InlineData("YuanShen", false)]
    [InlineData("GenshinImpact", false)]
    [InlineData("BetterGI", false)]
    [InlineData("explorer", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void YieldableClientProcessMatchesAiHostsAndRejectsGameOrShell(string? processName, bool expected)
    {
        Assert.Equal(expected, AgentStartupForeground.IsYieldableClientProcess(processName));
    }

    [Fact]
    public void ForegroundRetryRequiresTheOriginalExplorerWindow()
    {
        Assert.True(AgentStartupForeground.IsOriginalExplorerForeground(5, "explorer", 5, "Explorer"));
        Assert.False(AgentStartupForeground.IsOriginalExplorerForeground(5, "explorer", 6, "explorer"));
        Assert.False(AgentStartupForeground.IsOriginalExplorerForeground(5, "explorer", 5, "Code"));
        Assert.False(AgentStartupForeground.IsOriginalExplorerForeground(5, "Code", 5, "explorer"));
        Assert.False(AgentStartupForeground.IsOriginalExplorerForeground(0, "explorer", 0, "explorer"));
    }

    [Fact]
    public void TaskNotFoundClassifierRecognizesClrMappedFileNotFoundAndComHResults()
    {
        Assert.True(AgentStartupAuthorization.IsTaskNotFoundException(new FileNotFoundException()));
        Assert.True(AgentStartupAuthorization.IsTaskNotFoundException(new DirectoryNotFoundException()));
        Assert.True(AgentStartupAuthorization.IsTaskNotFoundException(
            new COMException("not found", unchecked((int)0x80070002))));
        Assert.True(AgentStartupAuthorization.IsTaskNotFoundException(
            new COMException("path not found", unchecked((int)0x80070003))));
        Assert.False(AgentStartupAuthorization.IsTaskNotFoundException(new UnauthorizedAccessException()));
    }

    [Fact]
    public void InspectQueriesRealTaskSchedulerWithoutThrowingFileNotFound()
    {
        var tempInstall = Path.Combine(Path.GetTempPath(), $"bgi-inspect-test-{Guid.NewGuid():N}", "BetterGI.Modular");
        Directory.CreateDirectory(Path.Combine(tempInstall, "Automation"));
        File.WriteAllBytes(Path.Combine(tempInstall, "BetterGI.exe"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(tempInstall, "Automation", "BetterGI.McpBridge.exe"), [0x4D, 0x5A]);

        try
        {
            var inspection = AgentStartupAuthorization.Inspect(tempInstall);
            Assert.True(inspection.State is StartupAuthorizationState.UnsupportedLocation
                or StartupAuthorizationState.MismatchedTask);
        }
        finally
        {
            var root = Path.GetDirectoryName(tempInstall)!;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CreateDirectoryPreservingProtectedOwnershipCreatesNestedSubdirectories()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-dir-test-{Guid.NewGuid():N}");
        var nested = Path.Combine(tempRoot, "User", "Plans", "123456789");
        try
        {
            var created = AgentStartupAuthorization.CreateDirectoryPreservingProtectedOwnership(nested);
            Assert.True(created.Exists);
            Assert.True(Directory.Exists(Path.Combine(tempRoot, "User", "Plans")));
            Assert.Equal(created.FullName, AgentStartupAuthorization.CreateDirectoryPreservingProtectedOwnership(nested).FullName);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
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
