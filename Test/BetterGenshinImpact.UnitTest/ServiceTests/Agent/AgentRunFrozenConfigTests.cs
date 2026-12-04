using System.Diagnostics;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

/// <summary>
/// 提交任务时"运行记录里的 configRevision"必须与"任务实际使用的参数"出自同一次捕获。
/// 与 <see cref="BetterGenshinImpact.UnitTest.ServiceTests.Config.ConfigServiceSaveTests"/> 串行执行：
/// 本组用例会改写进程级的 <see cref="Global.StartUpPath"/> 与 <c>ConfigService.Config</c>。
/// </summary>
[Collection("ConfigServiceSerial")]
public sealed class AgentRunFrozenConfigTests : IAsyncLifetime
{
    private readonly string _originalStartUpPath = Global.StartUpPath;
    private string _tempRoot = string.Empty;
    private ConfigService _configService = null!;
    private AllConfig _config = null!;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bgi-agent-freeze-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        Global.StartUpPath = _tempRoot;

        ConfigService.ResetStaticConfigForTesting();
        _configService = new ConfigService();
        _config = _configService.Get();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _configService.ShutdownForTestingAsync(resetStaticConfig: true);
        Global.StartUpPath = _originalStartUpPath;

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void CaptureFrozenConfig_ShouldReturnCopyMatchingTheSameRevision()
    {
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "4";

        var (frozen, revision) = _configService.CaptureFrozenConfig();
        Assert.Equal(revision, frozen.ConfigRevision);
        Assert.Equal(revision, _configService.ReadCurrentRevision());

        // 活动配置被继续修改时，已冻结的副本保持提交时的取值
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "1";
        Assert.Equal("4", frozen.AutoArtifactSalvageConfig.MaxArtifactStar);
        Assert.Equal(revision, frozen.ConfigRevision);
    }

    [Fact]
    public async Task SubmitThroughHandler_ShouldRecordAndUseParametersFromTheSameCapture()
    {
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "4";

        var sessionId = Process.GetCurrentProcess().SessionId;
        using var semaphore = new SemaphoreSlim(1, 1);
        var observedTcs = new TaskCompletionSource<(AllConfig? Config, long Revision)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var runService = new AgentRunService(
            getInstallRoot: () => _tempRoot,
            taskSemaphore: semaphore,
            executor: (ctx, _) =>
            {
                observedTcs.TrySetResult((ctx.FrozenConfig, ctx.ConfigRevision));
                return Task.CompletedTask;
            });

        var handler = new AgentRequestHandler(
            new InstanceContext(BetterGiInstanceType.Primary, "BetterGI.Modular.Test.Freeze", sessionId),
            isApplicationReady: () => true,
            getConfigRevision: () => _config.ConfigRevision,
            isTaskBusy: () => semaphore.CurrentCount == 0 || runService.HasActiveRun,
            isAgentEnabled: () => true,
            getInstallRoot: () => _tempRoot,
            getVersion: () => "0.67.0",
            configService: _configService,
            runService: runService);

        var expectedRevision = _configService.ReadCurrentRevision();
        var response = await handler.HandleAsync(
            sessionId,
            InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
            {
                taskId = "auto_artifact_salvage",
                expectedRevision,
                installRoot = _tempRoot
            }));
        Assert.True(response.Success);
        var submitted = response.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
        Assert.Equal(expectedRevision, submitted.ConfigRevision);

        // 提交之后、任务初始化之前改设置：任务采用的参数仍须与记录里的修订号一致
        _config.AutoArtifactSalvageConfig.MaxArtifactStar = "1";

        var observed = await observedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(observed.Config);
        Assert.Equal("4", observed.Config!.AutoArtifactSalvageConfig.MaxArtifactStar);
        Assert.Equal(expectedRevision, observed.Config.ConfigRevision);
        Assert.Equal(submitted.ConfigRevision, observed.Revision);

        var terminal = await WaitForTerminalAsync(runService, submitted.RunId);
        Assert.Equal(AgentRunStates.Succeeded, terminal.State);
    }

    private static async Task<AgentRunSnapshot> WaitForTerminalAsync(AgentRunService service, string runId)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var snapshot = service.GetRun(runId);
            if (snapshot is not null && AgentRunStates.IsTerminal(snapshot.State))
            {
                return snapshot;
            }

            await Task.Delay(15);
        }

        throw new TimeoutException($"等待运行 {runId} 进入终态超时，当前状态：{service.GetRun(runId)?.State}");
    }
}
