using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactSalvage;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoCook;
using BetterGenshinImpact.GameTask.AutoDomain;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Factory;
using BetterGenshinImpact.GameTask.AutoFishing;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.AutoMusicGame;
using BetterGenshinImpact.GameTask.AutoStygianOnslaught;
using BetterGenshinImpact.GameTask.AutoWood;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Instance;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

/// <summary>
/// 独立生命周期的 Agent 任务运行服务：
/// <list type="bullet">
/// <item>与 MCP 会话解耦：桥接进程断开或聊天关闭不会取消本地正在运行的任务；</item>
/// <item>与软件主信号量（<see cref="TaskControl.TaskSemaphore"/>）及取消上下文双向协同；</item>
/// <item>将每次状态跃迁原子持久化到 <c>&lt;InstallRoot&gt;\User\AgentRuns\&lt;runId&gt;.json</c>，支持重连与重启查询。</item>
/// </list>
/// </summary>
public sealed partial class AgentRunService
{
    private const int MaxRetainedRuns = 200;
    private const int MaxClientRequestIdLength = 128;
    private const int FileReplaceRetryCount = 5;
    private const int FileReplaceRetryDelayMs = 20;
    private static readonly TimeSpan StopWaitBudget = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan HostStopWaitBudget = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerSettings PersistedJsonSettings = new()
    {
        ContractResolver = InstanceIpcProtocol.SerializerSettings.ContractResolver,
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.Indented
    };

    private static readonly IReadOnlyDictionary<string, RunnableTaskDefinition> DefinitionsById =
        BuildDefinitions();

    public static string[] SupportedTaskIds { get; } =
        DefinitionsById.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();

    public static bool IsSupportedTask(string? taskId) =>
        !string.IsNullOrWhiteSpace(taskId) && DefinitionsById.ContainsKey(taskId);

    public static bool IsValidRunId(string? runId) =>
        !string.IsNullOrWhiteSpace(runId) && SafeRunIdRegex().IsMatch(runId);

    public static bool TryNormalizeClientRequestId(string? raw, out string? normalized)
    {
        if (raw is null)
        {
            normalized = null;
            return true;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            normalized = null;
            return true;
        }

        if (trimmed.Length > MaxClientRequestIdLength || trimmed.Any(char.IsControl))
        {
            normalized = null;
            return false;
        }

        normalized = trimmed;
        return true;
    }

    private readonly object _sync = new();
    private readonly Func<string> _getInstallRoot;
    private readonly SemaphoreSlim _taskSemaphore;
    private readonly Func<AgentRunExecutionContext, CancellationToken, Task> _executor;
    private readonly Func<string, SavedAccountTarget?, CancellationToken, Task<int>> _accountExecutor;
    private readonly Func<string, AllConfig, CancellationToken, Task> _inventoryScanExecutor;
    private readonly bool _prepareAccountRuntime;
    private readonly bool _useGlobalCancellationContext;
    private readonly int _hostProcessId;
    private readonly Dictionary<string, AgentRunSnapshot> _runsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _runIdByClientRequestId = new(StringComparer.Ordinal);

    private ActiveRunHandle? _activeRun;
    private string? _initializedRunsDir;

    public AgentRunService()
        : this(
            getInstallRoot: null,
            taskSemaphore: null,
            executor: null,
            useGlobalCancellationContext: true,
            hostProcessId: null)
    {
    }

    internal AgentRunService(
        Func<string>? getInstallRoot = null,
        SemaphoreSlim? taskSemaphore = null,
        Func<AgentRunExecutionContext, CancellationToken, Task>? executor = null,
        bool? useGlobalCancellationContext = null,
        int? hostProcessId = null,
        IGameUidVerifier? uidVerifier = null,
        Func<AgentPlanStep, CancellationToken, Task>? planStepExecutor = null,
        Func<Core.Script.Group.ScriptGroupProject, CancellationToken, Task>? planProjectExecutor = null,
        Func<string, SavedAccountTarget?, CancellationToken, Task<int>>? accountExecutor = null,
        Func<string, AllConfig, CancellationToken, Task>? inventoryScanExecutor = null)
    {
        _getInstallRoot = getInstallRoot ?? (() => Global.StartUpPath);
        _taskSemaphore = taskSemaphore ?? TaskControl.TaskSemaphore;
        _uidVerifier = uidVerifier ?? new MainUiGameUidVerifier();
        _planStepExecutor = planStepExecutor;
        _planProjectExecutor = planProjectExecutor;
        _executor = executor ?? ExecuteProductionTaskAsync;
        _inventoryScanExecutor = inventoryScanExecutor ?? ExecuteInventoryScanAsync;
        _prepareAccountRuntime = accountExecutor is null;
        _accountExecutor = accountExecutor ?? ((runId, target, ct) => target is null
            ? new MainUiGameUidVerifier().ReadAsync(ct)
            : new SavedAccountSwitchTask(runId, target.Uid).SwitchAsync(target, ct));
        _useGlobalCancellationContext = useGlobalCancellationContext ?? (executor is null);
        _hostProcessId = hostProcessId ?? Environment.ProcessId;
    }

    internal bool IsTaskBusy => HasActiveRun || _taskSemaphore.CurrentCount == 0;

    public bool HasActiveRun
    {
        get
        {
            lock (_sync)
            {
                return _activeRun is not null;
            }
        }
    }

    internal AgentSubmitRunOutcome SubmitRun(
        string taskId,
        long currentConfigRevision,
        long? expectedRevision,
        string? clientRequestId,
        AllConfig? frozenConfig = null)
    {
        if (!DefinitionsById.TryGetValue(taskId, out var definition))
        {
            return AgentSubmitRunOutcome.Fail("unknown_task", $"任务不在当前可投递白名单中：{taskId}");
        }

        return SubmitCore(definition, null, null, currentConfigRevision, expectedRevision, clientRequestId, frozenConfig);
    }

    internal AgentSubmitRunOutcome SubmitPlan(string planId, string? requestId, long revision, AllConfig config,
        bool switchAccount, Func<FrozenPlan> freeze) =>
        SubmitCore(null, planId, freeze, revision, null, requestId, config, switchAccount: switchAccount);

    internal AgentSubmitRunOutcome SubmitPlanBatch(AgentPlanBatchEntry[] entries, bool continueOnError, string? requestId,
        long revision, AllConfig config, Func<FrozenPlanBatch> freeze) =>
        SubmitCore(null, null, null, revision, null, requestId, config, batch: new(entries, continueOnError, freeze));

    internal AgentSubmitRunOutcome SubmitAccountIdentity(string? uid, string? requestId, long revision,
        AllConfig config, Func<SavedAccountTarget>? captureTarget = null) =>
        SubmitCore(null, null, null, revision, null, requestId, config, new AccountIdentityRequest(uid, captureTarget));

    internal AgentSubmitRunOutcome SubmitInventoryScan(string uid, long revision, AllConfig config, string? requestId = null) =>
        SubmitCore(null, null, null, revision, null, requestId, config,
            new AccountIdentityRequest(PlanService.Uid(uid), null, ScanInventory: true));

    internal AgentSubmitRunOutcome SubmitSwitchAndInventoryScan(string uid, long revision, AllConfig config,
        Func<SavedAccountTarget> captureTarget) =>
        SubmitCore(null, null, null, revision, null, null, config,
            new AccountIdentityRequest(PlanService.Uid(uid), captureTarget, ScanInventory: true));

    private AgentSubmitRunOutcome SubmitCore(RunnableTaskDefinition? definition, string? planId, Func<FrozenPlan>? freeze,
        long currentConfigRevision, long? expectedRevision, string? clientRequestId, AllConfig? frozenConfig,
        AccountIdentityRequest? identity = null, bool switchAccount = false, PlanBatchRequest? batch = null)
    {
        var taskId = definition?.Id ?? identity?.TaskId ?? (batch is null ? "account_plan" : "account_plan_batch");
        var taskName = definition?.Name ?? identity?.TaskName ??
            (batch is null ? $"账号计划 {planId}" : $"多账号计划批次（{batch.Entries.Length} 个账号）");
        var kind = batch is not null ? "account_plan_batch" : identity is { ScanInventory: true } ? "inventory_scan" :
            identity is not null ? "account_identity" :
            planId is null ? "solo_task" : "account_plan";
        ActiveRunHandle? handleToLaunch = null;
        AgentRunSnapshot? createdSnapshot = null;

        lock (_sync)
        {
            var runsDir = EnsureInitializedNoLock();

            // 1. 优先处理幂等重试：同一 clientRequestId 在超时重发时即使当前忙碌或后续配置已演进，也直接返回原运行记录。
            if (clientRequestId is not null
                && _runIdByClientRequestId.TryGetValue(clientRequestId, out var existingRunId)
                && _runsById.TryGetValue(existingRunId, out var existingSnapshot))
            {
                if (existingSnapshot.RunKind != kind || existingSnapshot.TaskId != taskId || existingSnapshot.PlanId != planId ||
                    (identity is not null && existingSnapshot.Uid != identity.Uid) ||
                    (planId is not null && existingSnapshot.SwitchAccount.GetValueOrDefault() != switchAccount) ||
                    (batch is not null && !batch.Matches(existingSnapshot)))
                {
                    return AgentSubmitRunOutcome.Fail(
                        "client_request_id_conflict",
                        $"clientRequestId「{clientRequestId}」已绑定到任务 {existingSnapshot.TaskId}，不能复用于 {taskName}。",
                        existingSnapshot);
                }

                return AgentSubmitRunOutcome.Ok(WithDeduplicated(existingSnapshot));
            }

            // 2. 校验快照修订号（若调用方传入了 expectedRevision）。
            if (expectedRevision.HasValue && currentConfigRevision != expectedRevision.Value)
            {
                var conflictSnapshot = new AgentRunSnapshot
                {
                    TaskId = taskId,
                    TaskName = taskName,
                    State = AgentRunStates.Failed,
                    ConfigRevision = currentConfigRevision,
                    HostProcessId = _hostProcessId,
                    CreatedAt = DateTimeOffset.Now,
                    ErrorCode = "revision_conflict",
                    Message = "配置已改变，请重新读取后再提交任务。"
                };
                return AgentSubmitRunOutcome.Fail(
                    "revision_conflict",
                    "配置已改变，请重新读取后再提交任务。",
                    conflictSnapshot);
            }

            // 3. 原子抢占任务信号量：若本地界面或前序运行正在占用，立即返回 task_busy，绝不重复并发启动。
            if (_activeRun is not null || !_taskSemaphore.Wait(0))
            {
                var activeSnapshot = _activeRun is not null && _runsById.TryGetValue(_activeRun.RunId, out var currentActive)
                    ? currentActive
                    : null;
                return AgentSubmitRunOutcome.Fail(
                    "task_busy",
                    "当前已有正在运行的任务，请等待其结束或先停止当前任务。",
                    activeSnapshot);
            }

            FrozenPlan? frozenPlan;
            FrozenPlanBatch? frozenBatch;
            SavedAccountTarget? savedAccount;
            try
            {
                frozenPlan = freeze?.Invoke();
                frozenBatch = batch?.Freeze();
                savedAccount = identity?.CaptureTarget?.Invoke();
            }
            catch
            {
                _taskSemaphore.Release();
                throw;
            }

            var now = DateTimeOffset.Now;
            var runId = $"run_{now.ToUniversalTime():yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..8]}";
            createdSnapshot = new AgentRunSnapshot
            {
                RunId = runId,
                RunKind = kind,
                Uid = frozenPlan?.Plan.Uid ?? identity?.Uid,
                Day = frozenPlan?.Plan.Day,
                PlanId = planId,
                PlanRevision = frozenPlan?.Plan.PlanRevision,
                TemplateName = frozenPlan?.Plan.TemplateName,
                Assets = frozenPlan?.Assets,
                Steps = frozenPlan is null ? null : CreatePlanSteps(frozenPlan),
                SwitchAccount = identity is { ScanInventory: true, CaptureTarget: not null } ? true :
                    planId is null ? null : switchAccount,
                ContinueOnError = frozenBatch?.ContinueOnError,
                Accounts = frozenBatch?.Plans.Select(item => new AgentAccountRunSnapshot(item.Plan.Uid, item.Plan.Day,
                    item.Plan.PlanRevision, item.Assets, CreatePlanSteps(item))).ToArray(),
                ClientRequestId = clientRequestId,
                TaskId = taskId,
                TaskName = taskName,
                State = AgentRunStates.Running,
                ConfigRevision = currentConfigRevision,
                HostProcessId = _hostProcessId,
                CreatedAt = now,
                StartedAt = now,
                Message = $"任务「{taskName}」已启动。"
            };

            try
            {
                WriteRunFileAtomically(runsDir, createdSnapshot);
            }
            catch (Exception ex)
            {
                _taskSemaphore.Release();
                return AgentSubmitRunOutcome.Fail(
                    "run_persist_failed",
                    $"无法写入任务运行记录：{ex.Message}");
            }

            _runsById[runId] = createdSnapshot;
            if (clientRequestId is not null)
            {
                _runIdByClientRequestId[clientRequestId] = runId;
            }

            handleToLaunch = new ActiveRunHandle(runId, definition, createdSnapshot, runsDir, frozenConfig,
                frozenPlan, frozenBatch, savedAccount);
            _activeRun = handleToLaunch;
            handleToLaunch.CompletionTask = Task.Run(() => ExecuteRunCoreAsync(handleToLaunch));
        }

        return AgentSubmitRunOutcome.Ok(createdSnapshot!);
    }

    internal AgentRunSnapshot? GetRun(string runId)
    {
        if (!IsValidRunId(runId))
        {
            return null;
        }

        lock (_sync)
        {
            var runsDir = EnsureInitializedNoLock();
            if (_runsById.TryGetValue(runId, out var cached))
            {
                return cached;
            }

            var filePath = Path.Combine(runsDir, $"{runId}.json");
            var loaded = TryReadRunFile(filePath);
            if (loaded is not null)
            {
                _runsById[runId] = loaded;
            }

            return loaded;
        }
    }


    /// <summary>返回当前安装根下已知的 Agent 运行快照（含磁盘加载缓存），供库存归属等只读校验。</summary>
    internal IReadOnlyList<AgentRunSnapshot> ListKnownRuns()
    {
        lock (_sync)
        {
            EnsureInitializedNoLock();
            return _runsById.Values.ToArray();
        }
    }
    internal async Task<AgentRunSnapshot?> StopRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (!IsValidRunId(runId))
        {
            return null;
        }

        ActiveRunHandle? activeToStop;
        AgentRunSnapshot? immediateSnapshot;

        lock (_sync)
        {
            EnsureInitializedNoLock();
            if (!_runsById.TryGetValue(runId, out var existing))
            {
                return null;
            }

            // 已处于终态，幂等返回其真实终态（不会误取消其它正在执行的 runId，也不会把 succeeded 篡改为 cancelled）。
            if (AgentRunStates.IsTerminal(existing.State))
            {
                return existing;
            }

            if (_activeRun is null || !string.Equals(_activeRun.RunId, runId, StringComparison.Ordinal))
            {
                return existing;
            }

            activeToStop = _activeRun;
            if (!activeToStop.StopRequested)
            {
                activeToStop.StopRequested = true;
                var stoppingSnapshot = existing with
                {
                    State = AgentRunStates.Stopping,
                    Message = $"正在停止任务「{existing.TaskName}」…"
                };
                _runsById[runId] = stoppingSnapshot;
                TryPersistRunBestEffort(activeToStop.RunsDirectory, stoppingSnapshot);
                immediateSnapshot = stoppingSnapshot;
            }
            else
            {
                immediateSnapshot = existing;
            }
        }

        SignalCancellation(activeToStop);

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(StopWaitBudget);
            await activeToStop.CompletionTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 超出短等待窗口时立即先返回 stopping，后台结束后会自动落盘为 cancelled。
        }

        return GetRun(runId) ?? immediateSnapshot;
    }

    internal async Task OnHostStoppingAsync()
    {
        ActiveRunHandle? active;
        lock (_sync)
        {
            active = _activeRun;
            if (active is not null)
            {
                active.StopRequested = true;
            }
        }

        if (active is null)
        {
            return;
        }

        SignalCancellation(active);
        try
        {
            await active.CompletionTask.WaitAsync(HostStopWaitBudget).ConfigureAwait(false);
        }
        catch
        {
            // 宿主退出阶段不抛异常；若未在预算内收尾，下次启动恢复时也会将未终态记录对账为 host_restarted。
        }
    }

    private async Task ExecuteRunCoreAsync(ActiveRunHandle handle)
    {
        string terminalState = AgentRunStates.Succeeded;
        string? errorCode = null;
        string? observedUid = null;
        string? message = $"任务「{handle.InitialSnapshot.TaskName}」执行完成。";
        CancellationTokenRegistration globalCancelReg = default;

        try
        {
            if (_useGlobalCancellationContext)
            {
                // 记下本次运行自己建立的取消源：后续停止请求只取消这个实例，
                // 不再读取“当前全局上下文”，避免旧运行的延迟停止命中后继运行。
                var ambientScope = CancellationContext.Instance.Reset();
                handle.AmbientScope = ambientScope;
                globalCancelReg = ambientScope.Token.Register(() =>
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_activeRun, handle))
                        {
                            handle.StopRequested = true;
                        }
                    }

                    handle.SafeCancel();
                });
            }

            if (handle.StopRequested || handle.Cts.IsCancellationRequested)
            {
                terminalState = AgentRunStates.Cancelled;
                errorCode = "cancelled";
                message = "任务在启动阶段已取消。";
            }
            else
            {
                if (handle.Plan is { } plan)
                {
                    await ExecutePlanAsync(handle, plan, handle.Cts.Token).ConfigureAwait(false);
                    if (GetRun(handle.RunId)?.Steps?.All(step => step.State.StartsWith("skipped", StringComparison.Ordinal)) == true)
                        message = "本次计划没有实际执行的步骤，请查看跳过原因。";
                }
                else if (handle.Batch is { } batch)
                {
                    await ExecuteBatchAsync(handle, batch, handle.Cts.Token).ConfigureAwait(false);
                }
                else if (handle.InitialSnapshot.RunKind == "account_identity")
                {
                    var setup = handle.FrozenConfig ?? throw new AgentTaskFailureException("config_snapshot_missing", "缺少运行配置快照。");
                    var uid = await ExecuteAccountIdentityAsync(handle, setup).ConfigureAwait(false);
                    observedUid = uid.ToString(CultureInfo.InvariantCulture);
                    if (handle.InitialSnapshot.Uid is { } expected && expected != observedUid)
                        throw new AgentTaskFailureException("uid_mismatch", $"当前游戏 UID {observedUid} 与目标 {expected} 不一致。");
                    message = $"已核验当前游戏 UID {observedUid}。";
                }
                else if (handle.InitialSnapshot.RunKind == "inventory_scan")
                {
                    var uid = handle.InitialSnapshot.Uid!;
                    var setup = handle.FrozenConfig ?? throw new AgentTaskFailureException("config_snapshot_missing", "缺少运行配置快照。");
                    if (handle.SavedAccount is not null)
                    {
                        StoreInventoryStage(handle, "正在切换并核验目标账号。");
                        var switched = await ExecuteAccountIdentityAsync(handle, setup).ConfigureAwait(false);
                        if (uid != switched.ToString(CultureInfo.InvariantCulture))
                            throw new AgentTaskFailureException("uid_mismatch", $"切换后 UID {switched} 与目标 {uid} 不一致。");
                        handle.Cts.Token.ThrowIfCancellationRequested();
                        StoreInventoryStage(handle, "账号已核验，正在扫描背包。");
                    }
                    await _inventoryScanExecutor(uid, setup, handle.Cts.Token).ConfigureAwait(false);
                    observedUid = uid;
                    message = "背包扫描完成，库存已更新。";
                }
                else
                {
                    var context = new AgentRunExecutionContext(handle.RunId, handle.Definition!.Id, handle.Definition.Name,
                        handle.InitialSnapshot.ConfigRevision, handle.FrozenConfig, handle.Definition);
                    await _executor(context, handle.Cts.Token).ConfigureAwait(false);
                }

                if (handle.StopRequested
                    || handle.Cts.IsCancellationRequested
                    || handle.AmbientScope is { IsCancellationRequested: true })
                {
                    terminalState = AgentRunStates.Cancelled;
                    errorCode = "cancelled";
                    message = "任务已取消。";
                }
            }
        }
        catch (Exception ex)
        {
            if (handle.StopRequested
                || handle.Cts.IsCancellationRequested
                || handle.AmbientScope is { IsCancellationRequested: true })
            {
                terminalState = AgentRunStates.Cancelled;
                errorCode = "cancelled";
                message = "任务已取消。";
            }
            else if (ex is OperationCanceledException && handle.Plan is null && handle.Batch is null)
            {
                // Solo tasks keep the historical cancelled mapping for ambient OCE.
                terminalState = AgentRunStates.Cancelled;
                errorCode = "cancelled";
                message = "任务已取消。";
            }
            else if (ex is OperationCanceledException)
            {
                // Plan runs: OCE that is not from this run's cancel sources is a step failure.
                terminalState = AgentRunStates.Failed;
                errorCode = "step_cancelled";
                message = ex.Message;
            }
            else if (ex is AgentTaskFailureException failure)
            {
                terminalState = AgentRunStates.Failed;
                errorCode = failure.ErrorCode;
                message = failure.Message;
            }
            else if (ex is NormalEndException normalEnd)
            {
                if (IsNormalCompletionMessage(normalEnd.Message))
                {
                    terminalState = AgentRunStates.Succeeded;
                    errorCode = null;
                    message = normalEnd.Message;
                }
                else if (string.Equals(normalEnd.Message, "取消自动任务", StringComparison.Ordinal))
                {
                    terminalState = AgentRunStates.Cancelled;
                    errorCode = "cancelled";
                    message = "任务已取消。";
                }
                else
                {
                    terminalState = AgentRunStates.Failed;
                    errorCode = "task_aborted";
                    message = normalEnd.Message;
                }
            }
            else
            {
                terminalState = AgentRunStates.Failed;
                errorCode = "task_exception";
                message = ex.Message;
            }
        }
        finally
        {
            await globalCancelReg.DisposeAsync().ConfigureAwait(false);
            if (handle.AmbientScope is { } ambientScope)
            {
                // 只在全局上下文仍属于本次运行时清理：若期间已有后继运行接管，
                // 旧运行绝不能把新运行刚建立的取消上下文清掉，只能释放自己的取消源。
                if (!CancellationContext.Instance.ClearIfCurrent(ambientScope))
                {
                    try
                    {
                        ambientScope.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                RunnerContext.Instance.Clear();
            }

            lock (_sync)
            {
                if (terminalState == AgentRunStates.Succeeded &&
                    (handle.Plan is not null || handle.Batch is not null || handle.InitialSnapshot.RunKind == "account_identity") &&
                    IsPlanRunCancelled(handle, handle.Cts.Token))
                {
                    terminalState = AgentRunStates.Cancelled;
                    errorCode = "cancelled";
                    message = "任务已取消。";
                }

                var previous = _runsById.GetValueOrDefault(handle.RunId, handle.InitialSnapshot);
                var interrupted = terminalState == AgentRunStates.Cancelled ? "cancelled" : "interrupted";
                var completed = previous with
                {
                    Steps = FinishSteps(previous.Steps, interrupted),
                    Accounts = FinishBatchAccounts(previous.Accounts, interrupted, errorCode, message),
                    State = terminalState,
                    EndedAt = DateTimeOffset.Now,
                    ErrorCode = errorCode,
                    ObservedUid = observedUid ?? previous.ObservedUid,
                    Message = message
                };

                // 先持久化并更新终态，再在同一把锁内释放信号量：
                // 保证观察到 busy=false 时记录必为终态，且观察到终态后立即提交下一任务不会误触 task_busy。
                TryPersistRunBestEffort(handle.RunsDirectory, completed);
                _runsById[handle.RunId] = completed;
                if (completed.State == AgentRunStates.Succeeded && handle.Plan is { } completedPlan)
                    ClearPlanStart(handle, completedPlan);

                if (ReferenceEquals(_activeRun, handle))
                {
                    _activeRun = null;
                }

                _taskSemaphore.Release();
            }

            handle.DisposeCts();
        }
    }

    private static async Task ExecuteProductionTaskAsync(
        AgentRunExecutionContext context,
        CancellationToken cancellationToken)
    {
        // 只使用提交时冻结的配置副本：提交与任务初始化之间玩家改设置时，任务不会再采用
        // 与运行记录（configRevision）不一致的实时参数。副本缺失时宁可失败也不静默漂移。
        var config = context.FrozenConfig
                     ?? throw new AgentTaskFailureException(
                         "config_snapshot_missing",
                         "任务提交时未能冻结配置快照，已拒绝执行以避免采用与运行记录不一致的参数。");
        context.Definition.ValidatePreconditions?.Invoke(config);

        await EnsureGameRuntimeReadyAsync(config, context.Definition.WaitForMainUi, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Definition.CreateTask is not { } createTask)
        {
            return;
        }

        // 在截图器就绪并绑定 TaskContext 后再实例化任务，避免任务构造函数读取未初始化的 GameHandle / SystemInfo。
        var soloTask = createTask(config);
        var runner = new TaskRunner();
        var runnerInitialized = false;
        try
        {
            RunnerContext.Instance.Clear();
            runner.Init();
            runnerInitialized = true;
            await soloTask.Start(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (runnerInitialized)
            {
                try
                {
                    runner.End();
                }
                catch (Exception ex)
                {
                    TaskControl.Logger.LogWarning(ex, "Agent 任务结束清理异常：{TaskId}", context.TaskId);
                }
            }
        }
    }

    private async Task<int> ExecuteAccountIdentityAsync(ActiveRunHandle handle, AllConfig setup)
    {
        var ct = handle.Cts.Token;
        TaskRunner? runner = null;
        try
        {
            if (_prepareAccountRuntime)
            {
                await EnsureGameRuntimeReadyAsync(setup, false, ct, existingWin32GameOnly: true).ConfigureAwait(false);
                // Keep the existing auto-enter trigger running while the game is still loading.
                await AccountMainUi.WaitAsync(ct).ConfigureAwait(false);
                if (handle.SavedAccount is not null)
                {
                    runner = new TaskRunner();
                    runner.Init();
                }
            }
            return await _accountExecutor(handle.RunId, handle.SavedAccount, ct).ConfigureAwait(false);
        }
        finally
        {
            try { runner?.End(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "账号切换结束时清理失败 {RunId}", handle.RunId); }
        }
    }

    private void StoreInventoryStage(ActiveRunHandle handle, string message)
    {
        lock (_sync)
        {
            var current = _runsById[handle.RunId];
            if (!handle.StopRequested)
                StorePlanProgress(handle, current with { Message = message });
        }
    }

    private static async Task EnsureGameRuntimeReadyAsync(
        AllConfig config,
        bool waitForMainUi,
        CancellationToken cancellationToken,
        bool existingWin32GameOnly = false,
        bool requireWin32Game = false,
        bool allowWelkinScreen = false)
    {
        var gameRuntimeService = App.GetService<GameRuntimeService>()
                                 ?? throw new AgentTaskFailureException("runtime_unavailable", "游戏运行环境服务尚未初始化。");

        var requiresWin32Foreground = gameRuntimeService.Kind == GameRuntimeKind.Win32Window;
        if ((existingWin32GameOnly || requireWin32Game) && !requiresWin32Foreground)
            throw new AgentTaskFailureException("account_game_unsupported", "账号操作仅支持官服原神 Windows 客户端。");
        var initialWindow = requiresWin32Foreground ? SystemControl.GetForegroundWindowHandle() : IntPtr.Zero;
        var foregroundAtStart = requiresWin32Foreground ? SystemControl.GetActiveByProcess() : null;

        if (!gameRuntimeService.IsRunning)
        {
            nint attachedWindow = IntPtr.Zero;
            // 先做无弹窗前置检查，避免 Win32RuntimeProvider 在无人值守/AI 调用时弹出模态 MessageBox 阻塞线程。
            if (gameRuntimeService.Kind == GameRuntimeKind.Win32Window)
            {
                var hWnd = SystemControl.FindGenshinImpactHandle();
                if (hWnd == IntPtr.Zero)
                {
                    if (existingWin32GameOnly)
                        throw new AgentTaskFailureException("account_game_not_running", "原神窗口已关闭。");
                    if (!config.GenshinStartConfig.LinkedStartEnabled)
                    {
                        throw new AgentTaskFailureException(
                            "game_not_running",
                            "未找到正在运行的原神窗口，且未开启联动启动原神。请先启动原神后再试。");
                    }

                    if (string.IsNullOrWhiteSpace(config.GenshinStartConfig.InstallPath)
                        || !File.Exists(config.GenshinStartConfig.InstallPath))
                    {
                        throw new AgentTaskFailureException(
                            "game_install_path_missing",
                            "已开启联动启动原神，但尚未配置有效的原神安装路径。");
                    }
                }
                if (existingWin32GameOnly) attachedWindow = hWnd;
            }

            var started = await gameRuntimeService.StartAsync(cancellationToken, attachedWindow).ConfigureAwait(false);
            if (!started || !gameRuntimeService.IsRunning || !TaskContext.Instance().IsInitialized)
            {
                throw new AgentTaskFailureException("capture_start_failed", "未能启动原神窗口截图器。");
            }
        }
        else if (!TaskContext.Instance().IsInitialized)
        {
            throw new AgentTaskFailureException("capture_not_initialized", "截图器尚未完成初始化。");
        }

        if (gameRuntimeService.Kind == GameRuntimeKind.Win32Window
            && TaskContext.Instance().Runtime?.Window.RequiresForeground != false)
        {
            await AgentStartupForeground.EnsureGameForegroundAsync(initialWindow, foregroundAtStart, cancellationToken)
                .ConfigureAwait(false);
        }

        if (waitForMainUi)
        {
            await WaitForGameMainUiAsync(gameRuntimeService, cancellationToken, allowWelkinScreen).ConfigureAwait(false);
        }

        var pendingUpdate = ScriptRepoUpdater.Instance.CommandLineAutoUpdateTask;
        if (pendingUpdate is not null)
        {
            await pendingUpdate.WaitAsync(cancellationToken).ConfigureAwait(false);
            ScriptRepoUpdater.Instance.CommandLineAutoUpdateTask = null;
        }
    }

    private static Task WaitForGameMainUiAsync(
        GameRuntimeService gameRuntimeService,
        CancellationToken cancellationToken,
        bool allowWelkinScreen)
    {
        var loseFocusCount = 0;
        return EnsureMainUiCoreAsync(
            waitForMainUi: true,
            isCaptureReady: () => gameRuntimeService.IsRunning && TaskContext.Instance().IsInitialized,
            isAtPlayableUi: () =>
            {
                using var content = TaskControl.CaptureToRectArea();
                return Bv.IsInMainUi(content) || Bv.IsInAnyClosableUi(content) || Bv.IsInDomain(content) ||
                       (allowWelkinScreen && Bv.IsInBlessingOfTheWelkinMoon(content));
            },
            tryRecoverFocusAndDoor: elapsed =>
            {
                if (gameRuntimeService.Kind != GameRuntimeKind.Win32Window || elapsed.TotalSeconds < 30)
                {
                    return;
                }

                if (!SystemControl.IsGenshinImpactActiveByProcess())
                {
                    loseFocusCount++;
                    if (loseFocusCount > 50 && loseFocusCount < 100)
                    {
                        SystemControl.MinimizeAndActivateWindow(TaskContext.Instance().GameHandle);
                    }

                    SystemControl.ActivateWindow();
                }

                if (elapsed.TotalSeconds < 200)
                {
                    GlobalMethod.MoveMouseTo(300, 300);
                }
            },
            timeout: TimeSpan.FromMinutes(4),
            pollInterval: TimeSpan.FromMilliseconds(500),
            cancellationToken: cancellationToken);
    }

    internal static async Task EnsureMainUiCoreAsync(
        bool waitForMainUi,
        Func<bool> isCaptureReady,
        Func<bool> isAtPlayableUi,
        Action<TimeSpan>? tryRecoverFocusAndDoor,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        if (!waitForMainUi)
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCaptureReady())
            {
                throw new AgentTaskFailureException("capture_stopped", "等待进入游戏主界面期间截图器已停止。");
            }

            if (isAtPlayableUi())
            {
                return;
            }

            if (sw.Elapsed > timeout)
            {
                throw new AgentTaskFailureException("main_ui_timeout", "等待进入原神主界面超时。");
            }

            tryRecoverFocusAndDoor?.Invoke(sw.Elapsed);
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void SignalCancellation(ActiveRunHandle handle)
    {
        handle.SafeCancel();

        // 停止请求离开运行锁后，旧运行可能已经收尾、后继运行已经接管全局取消上下文。
        // 这里只取消该运行自己持有的取消源，绝不重新读取“当前全局上下文”再取消，
        // 否则会误取消后继运行。
        if (handle.AmbientScope is not { } ambientScope)
        {
            return;
        }

        try
        {
            ambientScope.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 该运行已收尾并释放了自己的取消源，视为已取消。
        }
    }

    private string EnsureInitializedNoLock()
    {
        var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_getInstallRoot()));
        var runsDir = Path.Combine(installRoot, "User", "AgentRuns");
        if (string.Equals(_initializedRunsDir, runsDir, StringComparison.OrdinalIgnoreCase))
        {
            return runsDir;
        }

        _runsById.Clear();
        _runIdByClientRequestId.Clear();
        Directory.CreateDirectory(runsDir);

        var loadedRuns = new List<(AgentRunSnapshot Snapshot, string FilePath)>();
        foreach (var filePath in Directory.EnumerateFiles(runsDir, "*.json"))
        {
            var snapshot = TryReadRunFile(filePath);
            if (snapshot is null || !IsValidRunId(snapshot.RunId))
            {
                continue;
            }

            if (!AgentRunStates.IsTerminal(snapshot.State))
            {
                snapshot = snapshot with
                {
                    Steps = FinishSteps(snapshot.Steps, "interrupted"),
                    Accounts = FinishBatchAccounts(snapshot.Accounts, "interrupted", "host_restarted", "BetterGI 进程在批次完成前已退出。"),
                    State = AgentRunStates.Failed,
                    EndedAt = DateTimeOffset.Now,
                    ErrorCode = "host_restarted",
                    Message = "BetterGI 进程在任务完成前已退出，运行记录已对账为中断。"
                };
                TryPersistRunBestEffort(runsDir, snapshot);
            }

            loadedRuns.Add((snapshot, filePath));
        }

        var ordered = loadedRuns
            .OrderByDescending(x => x.Snapshot.CreatedAt)
            .ThenByDescending(x => x.Snapshot.RunId, StringComparer.Ordinal)
            .ToList();

        for (var index = 0; index < ordered.Count; index++)
        {
            var (snapshot, filePath) = ordered[index];
            if (index >= MaxRetainedRuns && AgentRunStates.IsTerminal(snapshot.State))
            {
                TryDeleteFile(filePath);
                continue;
            }

            _runsById[snapshot.RunId] = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.ClientRequestId)
                && !_runIdByClientRequestId.ContainsKey(snapshot.ClientRequestId))
            {
                _runIdByClientRequestId[snapshot.ClientRequestId] = snapshot.RunId;
            }
        }

        _initializedRunsDir = runsDir;
        return runsDir;
    }

    private static AgentRunSnapshot WithDeduplicated(AgentRunSnapshot snapshot) => snapshot with { Deduplicated = true };

    private static bool IsNormalCompletionMessage(string? message) =>
        message is "战斗结束"
            or "对战已结束,停止自动打牌！"
            or "策略中所有指令已经执行完毕，结束自动打牌";

    private static void TryPersistRunBestEffort(string runsDir, AgentRunSnapshot snapshot)
    {
        try
        {
            WriteRunFileAtomically(runsDir, snapshot);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "持久化 Agent 运行记录失败：{RunId}", snapshot.RunId);
        }
    }

    private static void WriteRunFileAtomically(string runsDir, AgentRunSnapshot snapshot)
    {
        WriteJsonAtomically(Path.Combine(runsDir, $"{snapshot.RunId}.json"), snapshot);
    }

    internal static void WriteJsonAtomically(string destination, object value, CancellationToken ct = default,
        string? backupFile = null)
    {
        ct.ThrowIfCancellationRequested();
        AgentStartupAuthorization.CreateDirectoryPreservingProtectedOwnership(Path.GetDirectoryName(destination)!);
        var tempFile = $"{destination}.{Guid.NewGuid():N}.tmp";
        var json = JsonConvert.SerializeObject(value, PersistedJsonSettings);
        try
        {
            using (var stream = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            AgentStartupAuthorization.PreserveProtectedParentOwnership(new FileInfo(tempFile));
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (backupFile is null)
                        File.Move(tempFile, destination, overwrite: true);
                    else
                        File.Replace(tempFile, destination, backupFile);
                    return;
                }
                catch (Exception ex) when (attempt < FileReplaceRetryCount
                                           && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(FileReplaceRetryDelayMs);
                }
            }
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    // 总览禁止触发运行服务初始化，它会对账中断记录并回写磁盘。
    internal static AgentRunSnapshot? TryReadRunFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var json = reader.ReadToEnd();
            return JsonConvert.DeserializeObject<AgentRunSnapshot>(json, PersistedJsonSettings);
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static IReadOnlyDictionary<string, RunnableTaskDefinition> BuildDefinitions()
    {
        var items = new RunnableTaskDefinition[]
        {
            new(
                AgentTaskIds.StartGame,
                "启动原神与截图器",
                WaitForMainUi: false,
                ValidatePreconditions: null,
                CreateTask: null),
            new(
                "auto_cook",
                "自动烹饪",
                WaitForMainUi: true,
                ValidatePreconditions: null,
                CreateTask: _ => new AutoCookTask()),
            new(
                "auto_ley_line_outcrop",
                "自动地脉花",
                WaitForMainUi: true,
                ValidatePreconditions: null,
                CreateTask: config =>
                {
                    NormalizeLeyLineOutcropType(config.AutoLeyLineOutcropConfig);
                    var param = new AutoLeyLineOutcropParam();
                    param.SetAutoLeyLineOutcropConfig(config.AutoLeyLineOutcropConfig);
                    return new AutoLeyLineOutcropTask(param);
                }),
            new(
                "auto_domain",
                "自动秘境",
                WaitForMainUi: true,
                ValidatePreconditions: config => ResolveFightStrategyOrThrow(config.AutoFightConfig.StrategyName),
                CreateTask: config =>
                {
                    var path = ResolveFightStrategyOrThrow(config.AutoFightConfig.StrategyName);
                    return new AutoDomainTask(new AutoDomainParam(0, path));
                }),
            new(
                "auto_boss",
                "自动首领讨伐",
                WaitForMainUi: true,
                ValidatePreconditions: config => ResolveFightStrategyOrThrow(config.AutoBossConfig.StrategyName),
                CreateTask: config =>
                {
                    var path = ResolveFightStrategyOrThrow(config.AutoBossConfig.StrategyName);
                    var param = new AutoBossParam(path);
                    param.SetAutoBossConfig(config.AutoBossConfig);
                    return new AutoBossTask(param);
                }),
            new(
                "auto_fight",
                "自动战斗",
                WaitForMainUi: true,
                ValidatePreconditions: config => ResolveFightStrategyOrThrow(config.AutoFightConfig.StrategyName),
                CreateTask: config =>
                {
                    var path = ResolveFightStrategyOrThrow(config.AutoFightConfig.StrategyName);
                    var param = new AutoFightParam(path, config.AutoFightConfig);
                    return CombatTaskFactoryProvider.GetFactory(path).CreateTask(param);
                }),
            new(
                "auto_wood",
                "自动伐木",
                WaitForMainUi: true,
                ValidatePreconditions: null,
                CreateTask: _ => new AutoWoodTask(new WoodTaskParam(0, 2000))),
            new(
                "auto_fishing",
                "钓鱼独立任务",
                WaitForMainUi: true,
                ValidatePreconditions: null,
                CreateTask: config => new AutoFishingTask(
                    AutoFishingTaskParam.BuildFromConfig(config.AutoFishingConfig, saveScreenshotOnKeyTick: false))),
            new(
                "auto_music_game",
                "自动音游",
                WaitForMainUi: false,
                ValidatePreconditions: null,
                CreateTask: _ => new AutoMusicGameTask(new AutoMusicGameParam())),
            new(
                "auto_album",
                "自动音游专辑",
                WaitForMainUi: false,
                ValidatePreconditions: null,
                CreateTask: _ => new AutoAlbumTask(new AutoMusicGameParam())),
            new(
                "auto_artifact_salvage",
                "圣遗物分解独立任务",
                WaitForMainUi: true,
                ValidatePreconditions: config =>
                {
                    if (!int.TryParse(config.AutoArtifactSalvageConfig.MaxArtifactStar, out var star)
                        || star is < 1 or > 4)
                    {
                        throw new AgentTaskFailureException("invalid_task_config", "圣遗物分解最大星级配置无效（需为 1~4）。");
                    }
                },
                CreateTask: config =>
                {
                    var star = int.Parse(config.AutoArtifactSalvageConfig.MaxArtifactStar);
                    return new AutoArtifactSalvageTask(new AutoArtifactSalvageTaskParam(
                        star,
                        config.AutoArtifactSalvageConfig.JavaScript,
                        config.AutoArtifactSalvageConfig.ArtifactSetFilter,
                        config.AutoArtifactSalvageConfig.MaxNumToCheck,
                        config.AutoArtifactSalvageConfig.RecognitionFailurePolicy));
                }),
            new(
                "auto_genius_invokation",
                "自动七圣召唤",
                WaitForMainUi: false,
                ValidatePreconditions: config => ReadGeniusInvokationStrategyOrThrow(config),
                CreateTask: config =>
                {
                    var strategyContent = ReadGeniusInvokationStrategyOrThrow(config);
                    return new AutoGeniusInvokationTask(new GeniusInvokationTaskParam(strategyContent));
                }),
            new(
                "auto_stygian_onslaught",
                "自动幽境危战",
                WaitForMainUi: false,
                ValidatePreconditions: config => ResolveFightStrategyOrThrow(config.AutoStygianOnslaughtConfig.StrategyName),
                CreateTask: config =>
                {
                    var path = ResolveFightStrategyOrThrow(config.AutoStygianOnslaughtConfig.StrategyName);
                    var param = new AutoStygianOnslaughtParam();
                    param.SetAutoStygianOnslaughtConfig(config.AutoStygianOnslaughtConfig);
                    return new AutoStygianOnslaughtTask(param, path);
                }),
            new(
                "auto_combo_build",
                "自动连招",
                WaitForMainUi: true,
                ValidatePreconditions: null,
                CreateTask: _ => new AutoComboBuildTask())
        };

        return items.ToDictionary(x => x.Id, StringComparer.Ordinal);
    }

    private static void NormalizeLeyLineOutcropType(AutoLeyLineOutcropConfig config)
    {
        var type = AutoLeyLineOutcropConfig.ResolveType(config.LeyLineOutcropType);
        config.LeyLineOutcropType = type is "启示之花" or "藏金之花" ? type : "启示之花";
    }

    private static string ResolveFightStrategyOrThrow(string? strategyName)
    {
        if (string.IsNullOrWhiteSpace(strategyName))
        {
            throw new AgentTaskFailureException("invalid_task_config", "尚未在战斗配置中选择战斗策略。");
        }

        string path;
        if (string.Equals("根据队伍自动选择", strategyName, StringComparison.Ordinal))
        {
            path = Global.Absolute(@"User\AutoFight\");
        }
        else if (string.Equals(AutoFightParam.ComboStrategyName, strategyName, StringComparison.Ordinal))
        {
            return strategyName;
        }
        else
        {
            (path, _) = AutoFightParam.ResolveStrategyPath(strategyName);
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new AgentTaskFailureException("invalid_task_config", $"所选战斗策略文件不存在：{strategyName}");
        }

        return path;
    }

    private static string ReadGeniusInvokationStrategyOrThrow(AllConfig config)
    {
        var strategyName = config.AutoGeniusInvokationConfig.StrategyName;
        if (string.IsNullOrWhiteSpace(strategyName))
        {
            throw new AgentTaskFailureException("invalid_task_config", "尚未选择七圣召唤策略。");
        }

        var path = Global.Absolute(@"User\AutoGeniusInvokation\" + strategyName + ".txt");
        if (!File.Exists(path))
        {
            throw new AgentTaskFailureException("invalid_task_config", $"七圣召唤策略文件不存在：{strategyName}");
        }

        return File.ReadAllText(path);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRunIdRegex();

    private sealed class ActiveRunHandle(
        string runId,
        RunnableTaskDefinition? definition,
        AgentRunSnapshot initialSnapshot,
        string runsDirectory,
        AllConfig? frozenConfig, FrozenPlan? plan, FrozenPlanBatch? batch, SavedAccountTarget? savedAccount)
    {
        public FrozenPlan? Plan { get; } = plan;
        public FrozenPlanBatch? Batch { get; } = batch;
        public SavedAccountTarget? SavedAccount { get; } = savedAccount;
        public string RunId { get; } = runId;

        public RunnableTaskDefinition? Definition { get; } = definition;

        public AgentRunSnapshot InitialSnapshot { get; } = initialSnapshot;

        public string RunsDirectory { get; } = runsDirectory;

        /// <summary>
        /// 提交时冻结的配置副本，与 <see cref="InitialSnapshot"/> 的 ConfigRevision 出自同一次捕获。
        /// </summary>
        public AllConfig? FrozenConfig { get; } = frozenConfig;

        public CancellationTokenSource Cts { get; } = new();

        private CancellationTokenSource? _ambientScope;

        /// <summary>
        /// 本次运行在全局取消上下文（<see cref="CancellationContext"/>）中持有的取消源。
        /// 停止请求只取消这个实例，因此不会命中后来接管的运行。
        /// </summary>
        public CancellationTokenSource? AmbientScope
        {
            get => Volatile.Read(ref _ambientScope);
            set => Volatile.Write(ref _ambientScope, value);
        }

        public volatile bool StopRequested;

        public Task CompletionTask { get; set; } = Task.CompletedTask;

        public void SafeCancel()
        {
            try
            {
                Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void DisposeCts()
        {
            try
            {
                Cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed record AccountIdentityRequest(string? Uid, Func<SavedAccountTarget>? CaptureTarget,
        bool ScanInventory = false)
    {
        public string TaskId => ScanInventory ? "scan_inventory" : CaptureTarget is null ? "verify_account" : "switch_account";
        public string TaskName => ScanInventory ? CaptureTarget is null ? "扫描背包" : "切换后扫描" :
            CaptureTarget is null ? "核验当前账号" : $"切换至账号 {Uid}";
    }

    private sealed record PlanBatchRequest(AgentPlanBatchEntry[] Entries, bool ContinueOnError, Func<FrozenPlanBatch> Freeze)
    {
        internal bool Matches(AgentRunSnapshot snapshot) =>
            snapshot.ContinueOnError == ContinueOnError && snapshot.Accounts is { } accounts &&
            Entries.SequenceEqual(accounts.Select(account => new AgentPlanBatchEntry(account.Uid, account.Day, account.PlanRevision)));
    }
}

internal sealed record RunnableTaskDefinition(
    string Id,
    string Name,
    bool WaitForMainUi,
    Action<AllConfig>? ValidatePreconditions,
    Func<AllConfig, ISoloTask>? CreateTask);

internal sealed record AgentRunExecutionContext(
    string RunId,
    string TaskId,
    string TaskName,
    long ConfigRevision,
    AllConfig? FrozenConfig,
    RunnableTaskDefinition Definition);

internal sealed record AgentSubmitRunOutcome(
    bool Success,
    AgentRunSnapshot? Snapshot,
    string? ErrorCode,
    string? ErrorMessage)
{
    public static AgentSubmitRunOutcome Ok(AgentRunSnapshot snapshot) =>
        new(true, snapshot, null, null);

    public static AgentSubmitRunOutcome Fail(string errorCode, string errorMessage, AgentRunSnapshot? snapshot = null) =>
        new(false, snapshot, errorCode, errorMessage);
}

internal sealed class AgentTaskFailureException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}
