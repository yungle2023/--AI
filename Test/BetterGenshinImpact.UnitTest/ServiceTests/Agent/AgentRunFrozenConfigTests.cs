using System.Diagnostics;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    public async Task PlanBridgeUsesSameStoreAndRespectsIndependentPermissions()
    {
        var old = JsonConvert.DeserializeObject<AgentAccessConfig>("{}")!;
        Assert.True(old.AllowWrite);
        Assert.True(old.AllowExecute);
        var explicitFalse = JsonConvert.DeserializeObject<AgentAccessConfig>("""{"allowWrite":false,"allowExecute":false}""")!;
        Assert.False(explicitFalse.AllowWrite);
        Assert.False(explicitFalse.AllowExecute);

        const string uid = "123456789";
        const string day = "2026-12-05";
        var plans = new PlanService(new ServerTimeProvider(TimeProvider.System), Path.Combine(_tempRoot, "User"));
        using var semaphore = new SemaphoreSlim(1);
        var runs = new AgentRunService(getInstallRoot: () => _tempRoot, taskSemaphore: semaphore,
            executor: (_, _) => Task.CompletedTask, uidVerifier: new AcceptUid(),
            planStepExecutor: (_, ct) => Task.Delay(Timeout.Infinite, ct));

        var pipe = $"BetterGI.Modular.v2.plan-{Guid.NewGuid():N}.root";
        var session = Process.GetCurrentProcess().SessionId;
        var handler = new AgentRequestHandler(new InstanceContext(BetterGiInstanceType.Primary, pipe, session),
            () => true, _configService.ReadCurrentRevision,
            isTaskBusy: () => semaphore.CurrentCount == 0 || runs.HasActiveRun,
            isAgentEnabled: () => _config.AgentAccessConfig.Enabled,
            getInstallRoot: () => _tempRoot, configService: _configService, runService: runs, plans: plans);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipe, handler, session, cts.Token);
        using var bridge = AgentRunServiceTests.StartBridgeProcess(AgentIpcAndBridgeTests.RequirePublishedBridge(), _tempRoot, pipe);
        var rpcId = 1;
        Task<JObject> Call(string name, object args) => AgentRunServiceTests.CallMcpToolAsync(bridge, ++rpcId, name, args, cts.Token);

        try
        {
            await AgentRunServiceTests.InitializeMcpAsync(bridge, cts.Token);
            var entries = await Call("list_plan_templates", new { });
            Assert.Contains(entries["entries"]!, x => (string?)x["entryRef"] == "claim_mail");
            var rejected = await Call("save_plan", new { uid, day, expectedPlanRevision = 0, steps = new[]
                { new { driverType = "one_dragon_builtin", entryRef = "claim_mail", displayName = "邮箱", enabled = true, parameters = (object?)null } } });
            Assert.Equal("parameters_not_supported", (string?)rejected["errorCode"]);

            var saved = await Call("save_plan", new { uid, day, expectedPlanRevision = 0, steps = new[]
                { new { driverType = "one_dragon_builtin", entryRef = "claim_mail", displayName = "邮箱", enabled = true } } });
            Assert.True((bool)saved["success"]!);
            var current = plans.Get(uid, day)!;
            Assert.Equal(1, current.PlanRevision);
            Assert.Equal("邮箱", current.Steps[0].DisplayName);

            _config.AgentAccessConfig.AllowWrite = false;
            Assert.Equal("agent_write_denied", (string?)(await Call("save_plan", new { uid, registerAccount = true }))["errorCode"]);
            Assert.Equal("agent_write_denied", (string?)(await Call("import_plan", new { uid, templateName = "x", expectedPlanRevision = 1 }))["errorCode"]);
            Assert.Equal("agent_write_denied", (string?)(await Call("set_setting",
                new { key = "autoPickConfig.enabled", value = true, expectedRevision = 1 }))["errorCode"]);

            var preflight = await Call("preflight_plan", new { uid, day });
            Assert.False((bool)preflight["allowWrite"]!);
            Assert.True((bool)preflight["allowExecute"]!);
            var submitted = await Call("submit_plan", new { uid, day, expectedPlanRevision = 1 });
            Assert.True((bool)submitted["success"]!);
            var runId = (string)submitted["run"]!["runId"]!;
            _config.AgentAccessConfig.AllowExecute = false;
            var startApp = await Call("start_app", new { });
            Assert.True((bool)startApp["success"]!);
            Assert.Equal(AgentConnectionStates.Running, (string?)startApp["state"]);
            Assert.Equal("agent_execute_denied", (string?)(await Call("submit_run", new { taskId = "auto_cook" }))["errorCode"]);
            Assert.Equal("agent_execute_denied", (string?)(await Call("submit_plan", new { uid, day, expectedPlanRevision = 1 }))["errorCode"]);
            var recent = await Call("list_runs", new { planId = $"{uid}/{day}", limit = 1 });
            Assert.Equal(runId, (string?)recent["runs"]![0]!["runId"]);
            Assert.Equal("cancelled", (string?)(await Call("stop_run", new { runId }))["run"]!["state"]);

            var local = plans.Submit(runs, uid, day, 1, null, new AllConfig(), 1);
            Assert.True(local.Success);
            runId = local.Snapshot!.RunId;
            _config.AgentAccessConfig.Enabled = false;
            Assert.Equal("agent_disabled_by_user", (string?)(await Call("stop_run", new { runId }))["errorCode"]);
            Assert.Equal("agent_disabled_by_user", (string?)(await Call("list_runs", new { planId = $"{uid}/{day}" }))["errorCode"]);
            Assert.Equal("running", runs.GetRun(runId)!.State);
            Assert.Equal("cancelled", (await runs.StopRunAsync(runId))!.State);
        }
        finally
        {
            await runs.OnHostStoppingAsync();
            if (!bridge.HasExited) bridge.Kill();
            cts.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class AcceptUid : IGameUidVerifier
    {
        public Task VerifyAsync(string uid, CancellationToken ct) => Task.CompletedTask;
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
