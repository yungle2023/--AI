using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class AgentRunServiceTests
{
    [Theory]
    [InlineData(188806053, AgentRunStates.Succeeded)]
    [InlineData(206677049, AgentRunStates.Failed)]
    public async Task SwitchAndScanUsesOneRunAndOnlyScansTheVerifiedTarget(int observed, string expectedState)
    {
        const string uid = "188806053";
        var root = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1);
        var order = new List<string>();
        var runs = new AgentRunService(() => root, semaphore, executor: (_, _) => Task.CompletedTask,
            accountExecutor: (_, target, _) =>
            {
                Assert.Equal(uid, target?.Uid);
                order.Add("verify");
                return Task.FromResult(observed);
            },
            inventoryScanExecutor: (targetUid, _, _) =>
            {
                Assert.Equal(uid, targetUid);
                order.Add("scan");
                return Task.CompletedTask;
            });
        try
        {
            var result = runs.SubmitSwitchAndInventoryScan(uid, 1, new AllConfig(), () =>
                new SavedAccountTarget(uid, new HashSet<string>(), new HashSet<string>(), new HashSet<string> { uid }));
            Assert.True(result.Success);
            var finished = await WaitForTerminalAsync(runs, result.Snapshot!.RunId);
            Assert.Equal(expectedState, finished.State);
            Assert.True(finished.SwitchAccount);
            Assert.Single(runs.ListKnownRuns());
            if (expectedState == AgentRunStates.Succeeded)
            {
                Assert.Equal(uid, finished.ObservedUid);
                Assert.Equal(["verify", "scan"], order);
            }
            else
            {
                Assert.Equal("uid_mismatch", finished.ErrorCode);
                Assert.Equal(["verify"], order);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ScriptRepositoryDataSeparatesInstallationsAndKeepsExistingCaches()
    {
        var root = CreateTempInstallRoot();
        try
        {
            var local = Path.Combine(root, "LocalAppData");
            var first = Path.Combine(root, "First");
            var second = Path.Combine(root, "Second");
            Assert.NotEqual(ScriptRepositoryData.CacheRoot(first, local), ScriptRepositoryData.CacheRoot(second, local));
            Assert.Equal(ScriptRepositoryData.ProfileRoot(first, local),
                ScriptRepositoryData.ProfileRoot(first + Path.DirectorySeparatorChar, local));
            Assert.StartsWith(local, ScriptRepositoryData.CacheRoot(first, local));
            var legacy = Directory.CreateDirectory(Path.Combine(first, "Repos")).FullName;
            Assert.Equal(legacy, ScriptRepositoryData.CacheRoot(first, local));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StartGameToolSubmitsCaptureStartupThroughRunningInstance()
    {
        var tempRoot = CreateTempInstallRoot();
        var publishedBridge = AgentIpcAndBridgeTests.RequirePublishedBridge();
        var pipeName = $"BetterGI.Modular.v2.start-game-{Guid.NewGuid():N}.root";
        var sessionId = Process.GetCurrentProcess().SessionId;
        using var semaphore = new SemaphoreSlim(1);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = new AgentRunService(getInstallRoot: () => tempRoot, taskSemaphore: semaphore,
            executor: (execution, _) =>
            {
                seen.TrySetResult(execution.TaskId);
                return Task.CompletedTask;
            });
        var handler = CreateHandler(tempRoot, sessionId, () => 1, () => runs.HasActiveRun, runs);
        var server = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipeName, handler, sessionId, lifetime.Token);
        try
        {
            using var bridge = StartBridgeProcess(publishedBridge, tempRoot, pipeName);
            await InitializeMcpAsync(bridge, lifetime.Token);
            var submitted = await CallRunToolAsync(bridge, 2, "start_game", new { clientRequestId = "startup" }, lifetime.Token);
            Assert.True(submitted.Success, submitted.ErrorMessage);
            Assert.Equal(AgentTaskIds.StartGame, await seen.Task.WaitAsync(lifetime.Token));
            var result = await WaitForTerminalAsync(runs, submitted.Run!.RunId);
            Assert.Equal(AgentRunStates.Succeeded, result.State);

            var appResp = await CallMcpToolAsync(bridge, 3, "start_app", new { }, lifetime.Token);
            Assert.True((bool)appResp["success"]!);
            Assert.Equal(AgentConnectionStates.Running, (string?)appResp["state"]);

            bridge.StandardInput.Close();
            await bridge.WaitForExitAsync(lifetime.Token);
        }
        finally
        {
            lifetime.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnsureMainUiCoreAsync_WaitsUntilPlayableUiEvenWhenCaptureAlreadyRunning()
    {
        var checks = 0;
        await AgentRunService.EnsureMainUiCoreAsync(
            waitForMainUi: true,
            isCaptureReady: () => true,
            isAtPlayableUi: () => ++checks >= 3,
            tryRecoverFocusAndDoor: null,
            timeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(5),
            cancellationToken: CancellationToken.None);
        Assert.Equal(3, checks);

        var captureStopped = await Assert.ThrowsAsync<AgentTaskFailureException>(() =>
            AgentRunService.EnsureMainUiCoreAsync(
                waitForMainUi: true,
                isCaptureReady: () => false,
                isAtPlayableUi: () => false,
                tryRecoverFocusAndDoor: null,
                timeout: TimeSpan.FromSeconds(2),
                pollInterval: TimeSpan.FromMilliseconds(5),
                cancellationToken: CancellationToken.None));
        Assert.Equal("capture_stopped", captureStopped.ErrorCode);

        var timedOut = await Assert.ThrowsAsync<AgentTaskFailureException>(() =>
            AgentRunService.EnsureMainUiCoreAsync(
                waitForMainUi: true,
                isCaptureReady: () => true,
                isAtPlayableUi: () => false,
                tryRecoverFocusAndDoor: null,
                timeout: TimeSpan.Zero,
                pollInterval: TimeSpan.FromMilliseconds(5),
                cancellationToken: CancellationToken.None));
        Assert.Equal("main_ui_timeout", timedOut.ErrorCode);
    }

    [Fact]
    public async Task AccountMainUiWaitsThroughLoadingAndClosesOnlyConfirmedMenus()
    {
        var sample = 0;
        var closeSamples = new List<int>();
        await AccountMainUi.WaitAsync(
            () => sample switch
            {
                < 82 => AccountMainUi.Screen.Waiting,
                < 86 => AccountMainUi.Screen.ClosableMenu,
                86 => AccountMainUi.Screen.Waiting,
                _ => AccountMainUi.Screen.MainUi
            },
            () => closeSamples.Add(sample),
            (pause, _) =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(500), pause);
                sample++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(87, sample);
        Assert.Equal([82, 84], closeSamples);
    }

    [Fact]
    public async Task AccountMainUiTimesOutWithoutInputAndHonorsCancellation()
    {
        var failure = await Assert.ThrowsAsync<AgentTaskFailureException>(() =>
            AccountMainUi.WaitAsync(() => AccountMainUi.Screen.Waiting,
                () => throw new InvalidOperationException("未知画面不得发送输入"),
                (_, _) => Task.CompletedTask, CancellationToken.None, maxSamples: 3));
        Assert.Equal("main_ui_timeout", failure.ErrorCode);

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AccountMainUi.WaitAsync(() => { cts.Cancel(); return AccountMainUi.Screen.ClosableMenu; },
                () => throw new InvalidOperationException("取消后不得发送输入"),
                (_, _) => Task.CompletedTask, cts.Token));
    }

    [Fact]
    public async Task SubmitGetAndCompleteRun_ShouldReflectBusyAndPersistSucceededSnapshot()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        var enteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: async (_, ct) =>
                {
                    enteredTcs.TrySetResult();
                    await releaseTcs.Task.WaitAsync(ct);
                });

            var sessionId = Process.GetCurrentProcess().SessionId;
            var handler = CreateHandler(tempRoot, sessionId, () => 15, () => semaphore.CurrentCount == 0 || runService.HasActiveRun, runService);

            var submitResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_cook",
                    expectedRevision = 15L,
                    installRoot = tempRoot
                }));
            Assert.Equal(true, submitResp.Success);
            var submitted = submitResp.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
            Assert.StartsWith("run_", submitted.RunId);
            Assert.Equal("auto_cook", submitted.TaskId);
            Assert.Equal("自动烹饪", submitted.TaskName);
            Assert.Equal(AgentRunStates.Running, submitted.State);
            Assert.Equal(15L, submitted.ConfigRevision);

            await enteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var helloWhileBusy = await handler.HandleAsync(sessionId, InstanceIpcEnvelope.Request(AgentOperations.Hello));
            var helloData = helloWhileBusy.Data!.ToObject<AgentHelloResponse>(InstanceIpcProtocol.Serializer)!;
            Assert.True(helloData.Busy);
            Assert.Contains(AgentOperations.SubmitRun, helloData.SupportedOperations);
            Assert.Contains(AgentOperations.GetRun, helloData.SupportedOperations);
            Assert.Contains(AgentOperations.StopRun, helloData.SupportedOperations);

            var getRunning = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.GetRun, new { runId = submitted.RunId, installRoot = tempRoot }));
            Assert.Equal(true, getRunning.Success);
            var runningSnapshot = getRunning.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
            Assert.Equal(AgentRunStates.Running, runningSnapshot.State);

            releaseTcs.TrySetResult();
            var terminal = await WaitForTerminalAsync(runService, submitted.RunId);
            Assert.Equal(AgentRunStates.Succeeded, terminal.State);
            Assert.NotNull(terminal.EndedAt);

            var helloAfterFinish = await handler.HandleAsync(sessionId, InstanceIpcEnvelope.Request(AgentOperations.Hello));
            Assert.False(helloAfterFinish.Data!.ToObject<AgentHelloResponse>(InstanceIpcProtocol.Serializer)!.Busy);

            var persistedFile = Path.Combine(tempRoot, "User", "AgentRuns", $"{submitted.RunId}.json");
            Assert.True(File.Exists(persistedFile));
            var diskSnapshot = JsonConvert.DeserializeObject<AgentRunSnapshot>(await File.ReadAllTextAsync(persistedFile))!;
            Assert.Equal(AgentRunStates.Succeeded, diskSnapshot.State);
            Assert.Equal(15L, diskSnapshot.ConfigRevision);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task SessionDisconnectAndHostRestart_ShouldKeepTaskRunningAndRecoverPersistedRunOverStdioBridge()
    {
        var publishedBridge = AgentIpcAndBridgeTests.RequirePublishedBridge();
        var tempRoot = CreateTempInstallRoot();
        await File.WriteAllBytesAsync(Path.Combine(tempRoot, "BetterGI.exe"), [0x4D, 0x5A]);

        using var semaphore = new SemaphoreSlim(1, 1);
        var enteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wasCancelledOnBridgeExit = false;

        var pipeName = $"BetterGI.Modular.v2.run-e2e-{Guid.NewGuid():N}.root";
        var sessionId = Process.GetCurrentProcess().SessionId;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        try
        {
            var runService1 = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: async (_, ct) =>
                {
                    enteredTcs.TrySetResult();
                    try
                    {
                        await releaseTcs.Task.WaitAsync(ct);
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelledOnBridgeExit = true;
                        throw;
                    }
                });
            var handler1 = CreateHandler(tempRoot, sessionId, () => 18, () => semaphore.CurrentCount == 0 || runService1.HasActiveRun, runService1);

            string runId;
            using (var server1Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                var server1Task = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipeName, handler1, sessionId, server1Cts.Token);

                // 第一轮桥接会话：提交任务拿到 runId 后立即断开桥接进程（模拟关闭 AI 聊天窗口）
                using (var bridge1 = StartBridgeProcess(publishedBridge, tempRoot, pipeName))
                {
                    await InitializeMcpAsync(bridge1, cts.Token);
                    var submitReport = await CallRunToolAsync(
                        bridge1,
                        id: 2,
                        toolName: "submit_run",
                        arguments: new
                        {
                            taskId = "auto_cook",
                            expectedRevision = 18L,
                            clientRequestId = "req-e2e-disconnect-1"
                        },
                        cts.Token);

                    Assert.True(submitReport.Success);
                    Assert.NotNull(submitReport.Run);
                    Assert.Equal(AgentRunStates.Running, submitReport.Run!.State);
                    Assert.Equal(18L, submitReport.Run.ConfigRevision);
                    runId = submitReport.Run.RunId;

                    await enteredTcs.Task.WaitAsync(cts.Token);

                    // 关闭第一个 MCP 桥接子进程
                    bridge1.StandardInput.Close();
                    await bridge1.WaitForExitAsync(cts.Token);
                }

                // 桥接进程已退出，本地任务必须仍在继续运行且未被取消
                Assert.False(wasCancelledOnBridgeExit);
                Assert.Equal(AgentRunStates.Running, runService1.GetRun(runId)?.State);

                // 放行本地任务完成并等待落盘
                releaseTcs.TrySetResult();
                var finishedInHost1 = await WaitForTerminalAsync(runService1, runId);
                Assert.Equal(AgentRunStates.Succeeded, finishedInHost1.State);

                server1Cts.Cancel();
                await IgnorePipeShutdownAsync(server1Task);
            }

            // 模拟 BetterGI.exe 重启：创建全新的 AgentRunService 实例从磁盘 User\AgentRuns 恢复
            var executionCountInHost2 = 0;
            var runService2 = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: (_, _) =>
                {
                    Interlocked.Increment(ref executionCountInHost2);
                    return Task.CompletedTask;
                });
            var handler2 = CreateHandler(tempRoot, sessionId, () => 19, () => semaphore.CurrentCount == 0 || runService2.HasActiveRun, runService2);

            using var server2Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var server2Task = AgentIpcAndBridgeTests.RunModularPipeLoopAsync(pipeName, handler2, sessionId, server2Cts.Token);
            try
            {
                // 第二轮全新桥接进程：查询重启前完成的 runId，并验证 clientRequestId 跨重启防重发
                using var bridge2 = StartBridgeProcess(publishedBridge, tempRoot, pipeName);
                await InitializeMcpAsync(bridge2, cts.Token);

                var getReport = await CallRunToolAsync(
                    bridge2,
                    id: 3,
                    toolName: "get_run",
                    arguments: new { runId },
                    cts.Token);
                Assert.True(getReport.Success);
                Assert.NotNull(getReport.Run);
                Assert.Equal(runId, getReport.Run!.RunId);
                Assert.Equal(AgentRunStates.Succeeded, getReport.Run.State);
                Assert.Equal(18L, getReport.Run.ConfigRevision);

                var retryReport = await CallRunToolAsync(
                    bridge2,
                    id: 4,
                    toolName: "submit_run",
                    arguments: new
                    {
                        taskId = "auto_cook",
                        expectedRevision = 18L,
                        clientRequestId = "req-e2e-disconnect-1"
                    },
                    cts.Token);
                Assert.True(retryReport.Success);
                Assert.Equal(runId, retryReport.Run?.RunId);
                Assert.Equal(true, retryReport.Run?.Deduplicated);
                Assert.Equal(0, executionCountInHost2);

                bridge2.StandardInput.Close();
                await bridge2.WaitForExitAsync(cts.Token);
            }
            finally
            {
                server2Cts.Cancel();
                await IgnorePipeShutdownAsync(server2Task);
            }
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task StopRun_ShouldCancelActiveRunEvenWhenTaskSwallowsOperationCanceledAndKeepSucceededRunsIntact()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        var enteredRun1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredRun2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runMode = 0;

        try
        {
            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: async (_, ct) =>
                {
                    var currentMode = Interlocked.Increment(ref runMode);
                    if (currentMode == 1)
                    {
                        return;
                    }

                    enteredRun2.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        // 模拟 AutoLeyLineOutcropTask / AutoCookTask 等内部捕获取消异常后正常返回的写法
                    }
                });

            var sessionId = Process.GetCurrentProcess().SessionId;
            var handler = CreateHandler(tempRoot, sessionId, () => 10, () => semaphore.CurrentCount == 0 || runService.HasActiveRun, runService);

            // Run 1 快速成功结束
            var run1Outcome = runService.SubmitRun("auto_cook", currentConfigRevision: 10, expectedRevision: 10, clientRequestId: null);
            Assert.True(run1Outcome.Success);
            var run1Done = await WaitForTerminalAsync(runService, run1Outcome.Snapshot!.RunId);
            Assert.Equal(AgentRunStates.Succeeded, run1Done.State);

            // Run 2 进入长耗时运行
            var run2Outcome = runService.SubmitRun("auto_wood", currentConfigRevision: 10, expectedRevision: 10, clientRequestId: null);
            Assert.True(run2Outcome.Success);
            var run2Id = run2Outcome.Snapshot!.RunId;
            await enteredRun2.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // 对已完成的 Run 1 调用 stop_run：幂等返回 Run 1 的 succeeded，绝不能误取消正在运行的 Run 2
            var stopRun1Resp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.StopRun, new { runId = run1Outcome.Snapshot.RunId, installRoot = tempRoot }));
            Assert.Equal(true, stopRun1Resp.Success);
            Assert.Equal(AgentRunStates.Succeeded, stopRun1Resp.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!.State);
            Assert.Equal(AgentRunStates.Running, runService.GetRun(run2Id)?.State);

            // 对不存在的 runId 调用 stop_run：返回 run_not_found，仍不影响 Run 2
            var stopMissingResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.StopRun, new { runId = "run_missing_999", installRoot = tempRoot }));
            Assert.Equal(false, stopMissingResp.Success);
            Assert.Equal("run_not_found", stopMissingResp.ErrorCode);
            Assert.Equal(AgentRunStates.Running, runService.GetRun(run2Id)?.State);

            // 精确停止 Run 2：即便内部吞掉了 OperationCanceledException，终态也必须是 cancelled（绝不能是 succeeded）
            var stopRun2Resp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.StopRun, new { runId = run2Id, installRoot = tempRoot }));
            Assert.Equal(true, stopRun2Resp.Success);

            var run2Terminal = await WaitForTerminalAsync(runService, run2Id);
            Assert.Equal(AgentRunStates.Cancelled, run2Terminal.State);
            Assert.Equal("cancelled", run2Terminal.ErrorCode);

            // 再次对已取消的 Run 2 调用 stop_run：幂等返回 cancelled
            var stopRun2Again = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.StopRun, new { runId = run2Id, installRoot = tempRoot }));
            Assert.Equal(true, stopRun2Again.Success);
            Assert.Equal(AgentRunStates.Cancelled, stopRun2Again.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!.State);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task TaskExceptionsAndNormalEndExceptions_ShouldRecordAccurateTerminalStates()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        Exception? nextException = null;

        try
        {
            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: (_, _) => nextException is not null
                    ? Task.FromException(nextException)
                    : Task.CompletedTask);

            nextException = new InvalidOperationException("模拟图像识别崩溃");
            var crashRun = runService.SubmitRun("auto_cook", 5, 5, null);
            var crashTerminal = await WaitForTerminalAsync(runService, crashRun.Snapshot!.RunId);
            Assert.Equal(AgentRunStates.Failed, crashTerminal.State);
            Assert.Equal("task_exception", crashTerminal.ErrorCode);
            Assert.Contains("模拟图像识别崩溃", crashTerminal.Message);

            nextException = new NormalEndException("请先装备小道具「王树瑞佑」！");
            var abortRun = runService.SubmitRun("auto_wood", 5, 5, null);
            var abortTerminal = await WaitForTerminalAsync(runService, abortRun.Snapshot!.RunId);
            Assert.Equal(AgentRunStates.Failed, abortTerminal.State);
            Assert.Equal("task_aborted", abortTerminal.ErrorCode);

            nextException = new NormalEndException("战斗结束");
            var finishRun = runService.SubmitRun("auto_fight", 5, 5, null);
            var finishTerminal = await WaitForTerminalAsync(runService, finishRun.Snapshot!.RunId);
            Assert.Equal(AgentRunStates.Succeeded, finishTerminal.State);
            Assert.Null(finishTerminal.ErrorCode);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task IdempotencyBusyAndGuards_ShouldEnforceAllSafetyBoundaries()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        var enteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentEnabled = true;
        var currentRevision = 20L;
        var launchCount = 0;

        try
        {
            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: async (_, ct) =>
                {
                    Interlocked.Increment(ref launchCount);
                    enteredTcs.TrySetResult();
                    await releaseTcs.Task.WaitAsync(ct);
                });

            var sessionId = Process.GetCurrentProcess().SessionId;
            var handler = new AgentRequestHandler(
                new InstanceContext(BetterGiInstanceType.Primary, "BetterGI.Modular.Test.Guards", sessionId),
                isApplicationReady: () => true,
                getConfigRevision: () => Interlocked.Read(ref currentRevision),
                isTaskBusy: () => semaphore.CurrentCount == 0 || runService.HasActiveRun,
                isAgentEnabled: () => agentEnabled,
                getInstallRoot: () => tempRoot,
                getVersion: () => "0.67.0",
                runService: runService);

            // 1. installRoot 不匹配 -> install_root_mismatch
            var wrongRootResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_cook",
                    installRoot = Path.Combine(tempRoot, "other")
                }));
            Assert.Equal("install_root_mismatch", wrongRootResp.ErrorCode);

            // 2. 非白名单任务（如 shell）-> unknown_task
            var shellResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "shell",
                    installRoot = tempRoot
                }));
            Assert.Equal("unknown_task", shellResp.ErrorCode);

            // 3. expectedRevision 过期 -> revision_conflict 且带回权威 currentRevision
            var staleRevResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_cook",
                    expectedRevision = 19L,
                    installRoot = tempRoot
                }));
            Assert.Equal("revision_conflict", staleRevResp.ErrorCode);
            Assert.Equal(20L, staleRevResp.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!.ConfigRevision);

            // 4. 正常启动（带 clientRequestId）
            var okResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_cook",
                    expectedRevision = 20L,
                    clientRequestId = "req-idem-100",
                    installRoot = tempRoot
                }));
            Assert.Equal(true, okResp.Success);
            var activeRun = okResp.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
            await enteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // 5. 运行期间即使修订号推进，同一 clientRequestId 重试也应返回同一 runId（deduplicated=true），且不会二次启动
            Interlocked.Exchange(ref currentRevision, 21L);
            var retryWhileRunning = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_cook",
                    expectedRevision = 20L,
                    clientRequestId = "req-idem-100",
                    installRoot = tempRoot
                }));
            Assert.Equal(true, retryWhileRunning.Success);
            var deduped = retryWhileRunning.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!;
            Assert.Equal(activeRun.RunId, deduped.RunId);
            Assert.Equal(true, deduped.Deduplicated);
            Assert.Equal(1, launchCount);

            // 6. 同一 clientRequestId 复用于不同 taskId -> client_request_id_conflict
            var conflictIdResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_wood",
                    clientRequestId = "req-idem-100",
                    installRoot = tempRoot
                }));
            Assert.Equal("client_request_id_conflict", conflictIdResp.ErrorCode);

            // 7. 并发新请求 -> task_busy（并携带当前正在运行的 run 快照）
            var busyResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.SubmitRun, new
                {
                    taskId = "auto_wood",
                    expectedRevision = 21L,
                    clientRequestId = "req-new-200",
                    installRoot = tempRoot
                }));
            Assert.Equal("task_busy", busyResp.ErrorCode);
            Assert.Equal(activeRun.RunId, busyResp.Data!.ToObject<AgentRunSnapshot>(InstanceIpcProtocol.Serializer)!.RunId);

            // 8. 非法路径穿越 runId -> invalid_run_id
            var traversalResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.GetRun, new
                {
                    runId = @"..\config",
                    installRoot = tempRoot
                }));
            Assert.Equal("invalid_run_id", traversalResp.ErrorCode);

            // 9. 玩家关闭接入总开关 -> agent_disabled_by_user
            agentEnabled = false;
            var disabledResp = await handler.HandleAsync(
                sessionId,
                InstanceIpcEnvelope.Request(AgentOperations.GetRun, new
                {
                    runId = activeRun.RunId,
                    installRoot = tempRoot
                }));
            Assert.Equal("agent_disabled_by_user", disabledResp.ErrorCode);

            releaseTcs.TrySetResult();
            await WaitForTerminalAsync(runService, activeRun.RunId);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task OrphanedNonTerminalRunOnDisk_ShouldReconcileToFailedHostRestartedOnStartup()
    {
        var tempRoot = CreateTempInstallRoot();
        var runsDir = Path.Combine(tempRoot, "User", "AgentRuns");
        Directory.CreateDirectory(runsDir);

        try
        {
            var crashedRun = new AgentRunSnapshot
            {
                RunId = "run_20261204120000000_deadbeef",
                ClientRequestId = "req-crashed-1",
                TaskId = "auto_ley_line_outcrop",
                TaskName = "自动地脉花",
                State = AgentRunStates.Running,
                ConfigRevision = 9,
                HostProcessId = 99999,
                CreatedAt = DateTimeOffset.Now.AddMinutes(-5),
                StartedAt = DateTimeOffset.Now.AddMinutes(-5)
            };
            await File.WriteAllTextAsync(
                Path.Combine(runsDir, $"{crashedRun.RunId}.json"),
                JsonConvert.SerializeObject(crashedRun));

            using var semaphore = new SemaphoreSlim(1, 1);
            var recoveredService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: (_, _) => Task.CompletedTask);

            var reconciled = recoveredService.GetRun(crashedRun.RunId);
            Assert.NotNull(reconciled);
            Assert.Equal(AgentRunStates.Failed, reconciled!.State);
            Assert.Equal("host_restarted", reconciled.ErrorCode);
            Assert.NotNull(reconciled.EndedAt);

            var diskAfterReconcile = JsonConvert.DeserializeObject<AgentRunSnapshot>(
                await File.ReadAllTextAsync(Path.Combine(runsDir, $"{crashedRun.RunId}.json")))!;
            Assert.Equal(AgentRunStates.Failed, diskAfterReconcile.State);
            Assert.Equal("host_restarted", diskAfterReconcile.ErrorCode);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task SubmitRun_ShouldExecuteWithFrozenConfigEvenWhenLiveConfigChangesBeforeTaskStart()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        var observedTcs = new TaskCompletionSource<(AllConfig? Config, long Revision)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            // 模拟 ConfigService.CaptureFrozenConfig 给出的一份"提交时"副本
            var liveConfig = new AllConfig();
            liveConfig.AutoArtifactSalvageConfig.MaxArtifactStar = "4";
            var frozenConfig = System.Text.Json.JsonSerializer.Deserialize<AllConfig>(
                System.Text.Json.JsonSerializer.Serialize(liveConfig, ConfigService.JsonOptions),
                ConfigService.JsonOptions)!;
            frozenConfig.ConfigRevision = 7;

            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                executor: (ctx, _) =>
                {
                    observedTcs.TrySetResult((ctx.FrozenConfig, ctx.ConfigRevision));
                    return Task.CompletedTask;
                });

            var outcome = runService.SubmitRun(
                "auto_artifact_salvage",
                currentConfigRevision: 7,
                expectedRevision: 7,
                clientRequestId: null,
                frozenConfig: frozenConfig);
            Assert.True(outcome.Success);
            Assert.Equal(7L, outcome.Snapshot!.ConfigRevision);

            // 提交之后、任务真正开始之前玩家改了设置
            liveConfig.AutoArtifactSalvageConfig.MaxArtifactStar = "1";

            var observed = await observedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(frozenConfig, observed.Config);
            Assert.Equal("4", observed.Config!.AutoArtifactSalvageConfig.MaxArtifactStar);
            Assert.Equal(observed.Config.ConfigRevision, observed.Revision);
            Assert.Equal(outcome.Snapshot.ConfigRevision, observed.Revision);

            var terminal = await WaitForTerminalAsync(runService, outcome.Snapshot.RunId);
            Assert.Equal(AgentRunStates.Succeeded, terminal.State);
        }
        finally
        {
            CleanupDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LateStopSignalForFinishedRun_ShouldNotCancelTheSuccessorRun()
    {
        var tempRoot = CreateTempInstallRoot();
        using var semaphore = new SemaphoreSlim(1, 1);
        using var stopCallbackGate = new ManualResetEventSlim(false);
        var enteredRun1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopThreadBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRun1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredRun2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRun2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCount = 0;

        try
        {
            var runService = new AgentRunService(
                getInstallRoot: () => tempRoot,
                taskSemaphore: semaphore,
                useGlobalCancellationContext: true,
                executor: async (_, ct) =>
                {
                    if (Interlocked.Increment(ref launchCount) == 1)
                    {
                        // 旧运行故意不响应 ct，只由测试放行结束；但在运行自己的取消源上注册一个阻塞回调，
                        // 把停止线程卡在 SignalCancellation 的 handle.SafeCancel() 内部，
                        // 从而确定性地制造"旧运行已收尾、新运行已接管全局取消上下文"的窗口。
                        ct.Register(() =>
                        {
                            stopThreadBlocked.TrySetResult();
                            stopCallbackGate.Wait(TimeSpan.FromSeconds(5));
                        });

                        enteredRun1.TrySetResult();
                        await releaseRun1.Task;
                        return;
                    }

                    enteredRun2.TrySetResult();
                    await releaseRun2.Task.WaitAsync(ct);
                });

            var run1 = runService.SubmitRun("auto_cook", 10, 10, null);
            Assert.True(run1.Success);
            var run1Id = run1.Snapshot!.RunId;

            // 必须先确认运行已真正开始（阻塞回调已注册），否则停止请求可能在启动阶段就完成，
            // 根本走不到 SignalCancellation。
            await enteredRun1.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var stopTask = Task.Run(() => runService.StopRunAsync(run1Id));
            await stopThreadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 旧运行收尾：终态必须是 cancelled，并释放任务信号量
            releaseRun1.TrySetResult();
            var run1Terminal = await WaitForTerminalAsync(runService, run1Id);
            Assert.Equal(AgentRunStates.Cancelled, run1Terminal.State);

            // 新运行接手全局取消上下文之后，旧运行的停止请求才继续执行
            var run2 = runService.SubmitRun("auto_wood", 11, null, null);
            Assert.True(run2.Success);
            var run2Id = run2.Snapshot!.RunId;
            await enteredRun2.Task.WaitAsync(TimeSpan.FromSeconds(5));

            stopCallbackGate.Set();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

            // 给取消传播留出时间：旧运行的延迟停止绝不能命中新运行
            await Task.Delay(300);
            Assert.Equal(AgentRunStates.Running, runService.GetRun(run2Id)?.State);

            releaseRun2.TrySetResult();
            var run2Terminal = await WaitForTerminalAsync(runService, run2Id);
            Assert.Equal(AgentRunStates.Succeeded, run2Terminal.State);
        }
        finally
        {
            stopCallbackGate.Set();
            CleanupDirectory(tempRoot);
        }
    }

    private static AgentRequestHandler CreateHandler(
        string installRoot,
        int sessionId,
        Func<long> getRevision,
        Func<bool> isBusy,
        AgentRunService runService)
    {
        var context = new InstanceContext(BetterGiInstanceType.Primary, "BetterGI.Modular.Test.Run", sessionId);
        return new AgentRequestHandler(
            context,
            isApplicationReady: () => true,
            getConfigRevision: getRevision,
            isTaskBusy: isBusy,
            isAgentEnabled: () => true,
            getInstallRoot: () => installRoot,
            getVersion: () => "0.67.0",
            runService: runService);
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

    internal static Process StartBridgeProcess(string bridgeExe, string installRoot, string pipeName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = bridgeExe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        psi.Environment[AgentPipeClient.InstallRootEnvVar] = installRoot;
        psi.Environment[AgentPipeClient.PipeNameEnvVar] = pipeName;
        return Process.Start(psi)!;
    }

    internal static async Task InitializeMcpAsync(Process bridge, CancellationToken ct)
    {
        await bridge.StandardInput.WriteLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"xunit-run-e2e\",\"version\":\"1.0.0\"}}}");
        await bridge.StandardInput.FlushAsync();
        var initResp = await bridge.StandardOutput.ReadLineAsync(ct);
        Assert.NotNull(initResp);
        Assert.Contains("bettergi_modular", initResp);
        await bridge.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        await bridge.StandardInput.FlushAsync();
    }

    private static async Task<AgentRunOperationReport> CallRunToolAsync(
        Process bridge,
        int id,
        string toolName,
        object arguments,
        CancellationToken ct)
    {
        var result = await CallMcpToolAsync(bridge, id, toolName, arguments, ct);
        return result.ToObject<AgentRunOperationReport>(InstanceIpcProtocol.Serializer)!;
    }

    internal static async Task<JObject> CallMcpToolAsync(Process bridge, int id, string toolName, object arguments,
        CancellationToken ct)
    {
        var reqJson = JsonConvert.SerializeObject(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name = toolName,
                arguments
            }
        });
        await bridge.StandardInput.WriteLineAsync(reqJson);
        await bridge.StandardInput.FlushAsync();

        var respLine = await bridge.StandardOutput.ReadLineAsync(ct);
        Assert.False(string.IsNullOrWhiteSpace(respLine));
        var contentText = JObject.Parse(respLine!)["result"]?["content"]?[0]?["text"]?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(contentText));
        return JObject.Parse(contentText!);
    }

    private static string CreateTempInstallRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bgi-agent-run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static async Task IgnorePipeShutdownAsync(Task serverTask)
    {
        try
        {
            await serverTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}
