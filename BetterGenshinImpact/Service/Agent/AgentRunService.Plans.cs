using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoDomain;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.AutoStygianOnslaught;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Service.Interface;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

public sealed partial class AgentRunService
{
    private readonly IGameUidVerifier _uidVerifier;
    private readonly Func<AgentPlanStep, CancellationToken, Task>? _planStepExecutor;
    private readonly Func<ScriptGroupProject, CancellationToken, Task>? _planProjectExecutor;

    internal AgentRunSnapshot[] ListRuns(string planId, int limit)
    {
        if (limit is < 1 or > 50) throw new PlanException("invalid_limit", "limit 应为 1 至 50。");
        lock (_sync)
        {
            EnsureInitializedNoLock();
            return _runsById.Values.Select(run => ProjectPlanHistory(run, planId)).OfType<AgentRunSnapshot>()
                .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.RunId, StringComparer.Ordinal)
                .Take(limit).ToArray();
        }
    }

    internal static AgentRunSnapshot? ProjectPlanHistory(AgentRunSnapshot run, string planId)
    {
        if (run.RunKind == "account_plan" && run.PlanId == planId) return run;
        var account = run.Accounts?.FirstOrDefault(item => item.PlanId == planId);
        return account is null ? null : run with
        {
            Uid = account.Uid, Day = account.Day, PlanId = account.PlanId, PlanRevision = account.PlanRevision,
            Assets = account.Assets, Steps = account.Steps, State = account.State, ObservedUid = account.ObservedUid,
            StartedAt = account.StartedAt, EndedAt = account.EndedAt, ErrorCode = account.ErrorCode, Message = account.Message,
            Accounts = null
        };
    }

    internal AgentRunSnapshot? ActiveSnapshot
    {
        get { lock (_sync) return _activeRun == null ? null : _runsById[_activeRun.RunId]; }
    }

    private static AgentRunStepSnapshot[] CreatePlanSteps(FrozenPlan plan) =>
        plan.Plan.Steps.Select((step, index) => new AgentRunStepSnapshot(step.StepId, index + 1,
            step.DriverType, step.EntryRef, step.DisplayName, step.Enabled,
            !step.Enabled ? "skipped_disabled" : index < plan.StartIndex ? "skipped_before_start" : "pending",
            step.ParameterSource)).ToArray();

    private static AgentRunStepSnapshot[]? FinishSteps(AgentRunStepSnapshot[]? steps, string interrupted) =>
        steps?.Select(s => s.State switch
        {
            "pending" => s with { State = "not_run" },
            "running" => s with { State = interrupted, EndedAt = DateTimeOffset.UtcNow,
                ErrorCode = interrupted == "cancelled" ? "cancelled" : "interrupted" },
            _ => s
        }).ToArray();

    private static AgentAccountRunSnapshot[]? FinishBatchAccounts(AgentAccountRunSnapshot[]? accounts,
        string interrupted, string? error, string? message) =>
        accounts?.Select(account => account.State switch
        {
            "pending" => account with { State = "not_run", Steps = FinishSteps(account.Steps, interrupted)!,
                EndedAt = DateTimeOffset.UtcNow, ErrorCode = error, Message = message },
            "running" => account with { State = interrupted == "cancelled" ? "cancelled" : "failed",
                Steps = FinishSteps(account.Steps, interrupted)!, EndedAt = DateTimeOffset.UtcNow,
                ErrorCode = error, Message = message },
            _ => account
        }).ToArray();

    private static AgentRunSnapshot ReplaceBatchAccount(AgentRunSnapshot snapshot, int index, AgentAccountRunSnapshot account)
    {
        var accounts = snapshot.Accounts!.ToArray();
        accounts[index] = account;
        return snapshot with { Accounts = accounts };
    }

    private void StorePlanProgress(ActiveRunHandle handle, AgentRunSnapshot snapshot)
    {
        WriteRunFileAtomically(handle.RunsDirectory, snapshot);
        _runsById[handle.RunId] = snapshot;
    }

    private void UpdateStep(ActiveRunHandle handle, int? batchIndex, int index, string state, string? detail = null, string? error = null)
    {
        lock (_sync)
        {
            var snapshot = _runsById[handle.RunId];
            var account = batchIndex is { } item ? snapshot.Accounts![item] : null;
            var steps = (account?.Steps ?? snapshot.Steps!).ToArray();
            var step = steps[index];
            steps[index] = step with { State = state, Detail = detail, ErrorCode = error,
                StartedAt = step.StartedAt ?? DateTimeOffset.UtcNow,
                EndedAt = state == "running" ? null : DateTimeOffset.UtcNow };
            snapshot = account is null ? snapshot with { Steps = steps } :
                ReplaceBatchAccount(snapshot, batchIndex!.Value, account with { Steps = steps });
            StorePlanProgress(handle, snapshot);
        }
    }

    private void UpdatePlanObservedUid(ActiveRunHandle handle, int? batchIndex, string uid)
    {
        lock (_sync)
        {
            var snapshot = _runsById[handle.RunId];
            snapshot = batchIndex is { } item
                ? ReplaceBatchAccount(snapshot, item, snapshot.Accounts![item] with { ObservedUid = uid })
                : snapshot with { ObservedUid = uid };
            StorePlanProgress(handle, snapshot);
        }
    }

    private static void ClearPlanStart(ActiveRunHandle handle, FrozenPlan plan)
    {
        try { plan.ClearStartOnSuccess?.Invoke(); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "计划结束后清除起点标记失败 {RunId} {PlanId}", handle.RunId, plan.Plan.PlanId); }
    }

    private static bool IsPlanRunCancelled(ActiveRunHandle handle, CancellationToken ct) =>
        ct.IsCancellationRequested
        || handle.StopRequested
        || handle.Cts.IsCancellationRequested
        || handle.AmbientScope is { IsCancellationRequested: true };

    private bool UsesProductionPlanRuntime => _planStepExecutor is null && _planProjectExecutor is null;

    private async Task ExecutePlanAsync(ActiveRunHandle handle, FrozenPlan input, CancellationToken ct, int? batchIndex = null)
    {
        input.RequireSameGameDay();
        var config = handle.FrozenConfig!;
        TaskRunner? runner = null;
        // Tests may inject step/group executors; skip game runtime in that case.
        var useProductionRuntime = UsesProductionPlanRuntime;
        try
        {
            if (useProductionRuntime)
            {
                await EnsureGameRuntimeReadyAsync(config, true, ct, requireWin32Game: input.SwitchTarget is not null);
                runner = new TaskRunner();
                RunnerContext.Instance.Clear();
                runner.Init();
            }
            if (input.SwitchTarget is { } target)
            {
                if (useProductionRuntime) await new ReturnMainUiTask().Start(ct);
                input.RequireSameGameDay();
                var observed = (await _accountExecutor(handle.RunId, target, ct)).ToString(CultureInfo.InvariantCulture);
                UpdatePlanObservedUid(handle, batchIndex, observed);
                if (observed != input.Plan.Uid)
                    throw new AgentTaskFailureException("uid_mismatch", $"切换后的 UID {observed} 与计划 {input.Plan.Uid} 不一致。");
            }
            var identityRecorded = input.SwitchTarget is not null;
            var failed = false;
            for (var i = input.StartIndex; i < input.Plan.Steps.Length; i++)
            {
                var step = input.Plan.Steps[i];
                if (!step.Enabled) continue;
                ct.ThrowIfCancellationRequested();
                if (useProductionRuntime)
                {
                    // Always return to main UI before UID check — including the first enabled step.
                    MainUiGameUidVerifier.CheckCapture();
                    await new ReturnMainUiTask().Start(ct);
                }
                await _uidVerifier.VerifyAsync(input.Plan.Uid, ct);
                if (!identityRecorded)
                {
                    UpdatePlanObservedUid(handle, batchIndex, input.Plan.Uid);
                    identityRecorded = true;
                }
                input.RequireSameGameDay();
                UpdateStep(handle, batchIndex, i, "running");
                try
                {
                    if (_planStepExecutor != null) await _planStepExecutor(step, ct);
                    else if (step.DriverType == PlanService.Group)
                    {
                        var group = await RunPlanGroupAsync(input, step, ct);
                        ct.ThrowIfCancellationRequested();
                        if (useProductionRuntime) MainUiGameUidVerifier.CheckCapture();
                        UpdateStep(handle, batchIndex, i, group.Executed == 0 ? "skipped" : "succeeded",
                            $"已执行 {group.Executed} 次，按调度规则跳过 {group.Skipped} 次。");
                        continue;
                    }
                    else await RunPlanStepAsync(input, config, step, ct);
                    ct.ThrowIfCancellationRequested();
                    if (useProductionRuntime) MainUiGameUidVerifier.CheckCapture();
                }
                catch (AgentTaskFailureException ex) when (ex.ErrorCode == "step_skipped" && !IsPlanRunCancelled(handle, ct))
                {
                    UpdateStep(handle, batchIndex, i, "skipped", ex.Message);
                    continue;
                }
                catch (Exception ex) when (!IsPlanRunCancelled(handle, ct))
                {
                    if (useProductionRuntime)
                    {
                        try { MainUiGameUidVerifier.CheckCapture(); }
                        catch (AgentTaskFailureException captureEx) when (
                            captureEx.ErrorCode is "game_exited" or "capture_not_initialized" or "capture_stopped")
                        {
                            UpdateStep(handle, batchIndex, i, "failed", captureEx.Message, captureEx.ErrorCode);
                            throw;
                        }
                        catch
                        {
                            // Keep the original step exception when capture check itself fails for other reasons.
                        }
                    }

                    var code = (ex as AgentTaskFailureException)?.ErrorCode
                        ?? (ex is OperationCanceledException ? "step_cancelled" : "step_exception");
                    UpdateStep(handle, batchIndex, i, "failed", ex.Message, code);
                    if (code is "uid_mismatch" or "game_exited" or "capture_not_initialized" or "capture_stopped") throw;
                    failed = true;
                    continue;
                }
                UpdateStep(handle, batchIndex, i, "succeeded", step.DriverType == PlanService.Builtin && step.EntryRef == "claim_mail"
                    ? "邮件检查流程已完成，领取结果未核验" : "执行流程已完成，游戏内收益未核验");
            }
            if (failed) throw new AgentTaskFailureException("plan_step_failed", "部分步骤失败，请查看分步记录。");
        }
        finally
        {
            try { runner?.End(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "计划运行清理失败 {RunId}", handle.RunId); }
        }
    }

    private async Task ExecuteBatchAsync(ActiveRunHandle handle, FrozenPlanBatch batch, CancellationToken ct)
    {
        if (UsesProductionPlanRuntime)
        {
            await EnsureGameRuntimeReadyAsync(handle.FrozenConfig!, true, ct, requireWin32Game: true);
            await new ReturnMainUiTask().Start(ct);
        }
        var currentUid = (await _accountExecutor(handle.RunId, null, ct)).ToString(CultureInfo.InvariantCulture);
        if (!batch.Plans[0].SwitchTarget!.RegisteredUids.Contains(currentUid))
            throw new AgentTaskFailureException("source_account_unknown", "当前 UID 未登记，已停止批次。");

        var sequence = Enumerable.Range(0, batch.Plans.Length)
            .OrderBy(index => batch.Plans[index].Plan.Uid == currentUid ? 0 : 1).ToArray();
        var failures = 0;
        for (var position = 0; position < sequence.Length; position++)
        {
            ct.ThrowIfCancellationRequested();
            var index = sequence[position];
            var plan = batch.Plans[index];
            plan.RequireSameGameDay();
            lock (_sync)
            {
                var snapshot = _runsById[handle.RunId];
                StorePlanProgress(handle, ReplaceBatchAccount(snapshot, index, snapshot.Accounts![index] with
                {
                    ExecutionOrder = position + 1, StartedAt = DateTimeOffset.UtcNow, State = "running"
                }));
            }

            try
            {
                await ExecutePlanAsync(handle, plan, ct, index);
                CompleteBatchAccount(handle, index, plan, ct, null);
            }
            catch (AgentTaskFailureException ex) when (!IsPlanRunCancelled(handle, ct))
            {
                if (ex.ErrorCode == "game_day_changed") throw;
                failures++;
                CompleteBatchAccount(handle, index, plan, ct, ex);
                if (!batch.ContinueOnError ||
                    (position + 1 < sequence.Length && !await CanContinueBatchAsync(handle, plan, ex, ct)))
                    throw new AgentTaskFailureException("batch_stopped", $"账号 {plan.Plan.Uid} 执行失败，批次已停止：{ex.Message}");
            }
        }

        if (failures > 0)
            throw new AgentTaskFailureException("batch_account_failed", $"{failures} 个账号未成功执行，请查看分账号结果。");
    }

    private void CompleteBatchAccount(ActiveRunHandle handle, int index, FrozenPlan plan, CancellationToken ct,
        AgentTaskFailureException? failure)
    {
        lock (_sync)
        {
            if (IsPlanRunCancelled(handle, ct))
                throw new OperationCanceledException(ct);

            var snapshot = _runsById[handle.RunId];
            var account = snapshot.Accounts![index];
            StorePlanProgress(handle, ReplaceBatchAccount(snapshot, index, account with
            {
                State = failure is null ? "succeeded" : "failed",
                ErrorCode = failure?.ErrorCode,
                Message = failure?.Message ??
                    (account.Steps.All(step => step.State.StartsWith("skipped", StringComparison.Ordinal))
                        ? "本次计划没有实际执行的步骤，请查看跳过原因。" : "账号计划执行完成。"),
                EndedAt = DateTimeOffset.UtcNow,
                Steps = FinishSteps(account.Steps, "interrupted")!
            }));
            if (failure is null) ClearPlanStart(handle, plan);
        }
    }

    private async Task<bool> CanContinueBatchAsync(ActiveRunHandle handle, FrozenPlan plan,
        AgentTaskFailureException failure, CancellationToken ct)
    {
        if (failure.ErrorCode is "account_verification_required" or "account_game_focus_lost" or
            "account_popup_blocking" or "uid_mismatch" or "game_exited" or "capture_not_initialized" or "capture_stopped")
            return false;
        try
        {
            var current = (await _accountExecutor(handle.RunId, null, ct)).ToString(CultureInfo.InvariantCulture);
            return plan.SwitchTarget!.RegisteredUids.Contains(current);
        }
        catch (AgentTaskFailureException) when (!IsPlanRunCancelled(handle, ct)) { return false; }
    }

    private Task<PlanScriptGroupResult> RunPlanGroupAsync(FrozenPlan input, AgentPlanStep step, CancellationToken ct)
    {
        var group = ScriptGroup.FromJson(input.GroupJson[step.EntryRef]);
        if (_planProjectExecutor is not null)
        {
            var runner = new PlanScriptGroupRunner(_planProjectExecutor, delayBetweenProjects: false);
            return ScriptService.RunProjectsInPlanScopeAsync(group.Projects, step.EntryRef, input.Scripts, runner, ct);
        }

        var scripts = (ScriptService)App.GetService<IScriptService>()!;
        return scripts.RunProjectsInPlanScopeAsync(group.Projects, step.EntryRef, input.Scripts, input.Plan.Uid, ct,
            CreateManagedInventoryScan());
    }

    private ManagedInventoryScan CreateManagedInventoryScan() =>
        new(new InventorySnapshotIngestor(), async (uid, token) =>
        {
            await AccountMainUi.WaitAsync(token);
            await _uidVerifier.VerifyAsync(uid, token);
        }, Global.ScriptPath(), (save, token) =>
        {
            lock (_sync)
            {
                if (_activeRun is not { StopRequested: false } run || run.Cts.Token != token)
                    throw new OperationCanceledException(token);
                token.ThrowIfCancellationRequested();
                return save();
            }
        });

    private async Task ExecuteInventoryScanAsync(string uid, AllConfig config, CancellationToken ct)
    {
        if (!System.IO.File.Exists(System.IO.Path.Combine(Global.ScriptPath(),
                BackpackScannerReportPaths.ScriptFolderName, "manifest.json")))
            throw new AgentTaskFailureException("inventory_scanner_missing",
                "请先在脚本仓库安装 BackpackScanner，再扫描背包。");

        // Leave the auto-enter trigger active until the game has reached a playable screen.
        await EnsureGameRuntimeReadyAsync(config, true, ct, existingWin32GameOnly: true, allowWelkinScreen: true);
        var runner = new TaskRunner();
        RunnerContext.Instance.Clear();
        runner.Init();
        try
        {
            var scripts = (ScriptService)App.GetService<IScriptService>()!;
            await scripts.RunInventoryProjectAsync(uid, CreateManagedInventoryScan(), ct);
        }
        finally
        {
            runner.End();
        }
    }

    private async Task RunPlanStepAsync(FrozenPlan input, AllConfig config, AgentPlanStep step, CancellationToken ct)
    {
        var stepSettings = input.StepSettings.GetValueOrDefault(step.StepId);
        var template = (stepSettings?.OneDragon ?? input.Template)!;
        switch (step.EntryRef)
        {
            case "claim_mail":
                await new ClaimMailRewardsTask().DoOnce(ct);
                break;
            case "craft_resin":
                await new GoToCraftingBenchTask().GoCraftResinOnce(template.CraftingBenchCountry, ct, template);
                break;
            case "claim_serenitea_pot_rewards":
                await new GoToSereniteaPotTask().DoOnce(ct, template);
                break;
            case "claim_daily_rewards":
                if (!string.IsNullOrEmpty(template.DailyRewardPartyName) &&
                    !await new SwitchPartyTask().Start(template.DailyRewardPartyName, ct))
                    throw new InvalidOperationException("未能切换每日奖励队伍。");
                await new ClaimEncounterPointsRewardsTask().DoOnce(ct);
                await new GoToAdventurersGuildTask().DoOnce(template.AdventurersGuildCountry, ct);
                await new ClaimBattlePassRewardsTask().DoOnce(ct);
                break;
            case "auto_domain":
                var (party, domain, sunday, _, _, _) = template.GetDomainSchedule(input.CheckedGameDay.DayOfWeek);
                if (string.IsNullOrWhiteSpace(domain)) throw new InvalidOperationException("模板未选择今日秘境。");
                var strategy = ResolvePlanStrategy(config.AutoFightConfig.StrategyName);
                var domainConfig = stepSettings?.AutoDomainConfig ?? config.AutoDomainConfig;
                var artifactConfig = stepSettings?.AutoArtifactSalvageConfig ?? config.AutoArtifactSalvageConfig;
                var domainParam = new AutoDomainParam(0, strategy, domainConfig, artifactConfig.MaxArtifactStar)
                {
                    PartyName = party, DomainName = domain, SundaySelectedValue = sunday
                };
                await new AutoDomainTask(domainParam, domainConfig).RunInPlanAsync(ct);
                break;
            case "auto_stygian_onslaught":
                var stygian = CloneSection(config.AutoStygianOnslaughtConfig);
                stygian.StrategyName = EffectivePlanStrategyName(stygian.StrategyName);
                var stygianParam = new AutoStygianOnslaughtParam();
                stygianParam.SetAutoStygianOnslaughtConfig(stygian);
                await new AutoStygianOnslaughtTask(stygianParam, ResolvePlanStrategy(stygian.StrategyName)).RunInPlanAsync(ct);
                break;
            case "auto_boss":
                var boss = BuildPlanBoss(template, BossProgressCallback(input, step, stepSettings));
                await boss.Start(ct);
                break;
            case "auto_ley_line_outcrop":
                if (!template.ShouldRunLeyLineOn(input.CheckedGameDay.DayOfWeek)) throw new AgentTaskFailureException("step_skipped", "模板未安排今日地脉花。");
                var ley = BuildPlanLeyLineConfig(template, config.AutoLeyLineOutcropConfig, input.CheckedGameDay.DayOfWeek);
                var param = new AutoLeyLineOutcropParam();
                param.SetAutoLeyLineOutcropConfig(ley);
                await new AutoLeyLineOutcropTask(param, template.LeyLineOneDragonMode).RunInPlanAsync(ct);
                break;
            default: throw new AgentTaskFailureException("unknown_entry", step.EntryRef);
        }
    }

    internal static AutoLeyLineOutcropConfig BuildPlanLeyLineConfig(OneDragonFlowConfig template, AutoLeyLineOutcropConfig baseline, DayOfWeek day)
    {
        var ley = CloneSection(baseline);
        (ley.LeyLineOutcropType, ley.Country) = template.GetLeyLineConfig(day, ley);
        ley.IsResinExhaustionMode = template.LeyLineResinExhaustionMode;
        ley.OpenModeCountMin = template.LeyLineOpenModeCountMin;
        if (template.LeyLineRunCount > 0) ley.Count = template.LeyLineRunCount;
        return ley;
    }

    private static T CloneSection<T>(T section) where T : new() =>
        JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(section)) ?? new();

    private static string ResolvePlanStrategy(string? name) =>
        ResolveFightStrategyOrThrow(EffectivePlanStrategyName(name));

    internal static string EffectivePlanStrategyName(string? name) =>
        string.IsNullOrEmpty(name) ? "根据队伍自动选择" : name;

    private static Action? BossProgressCallback(FrozenPlan input, AgentPlanStep step, OfflineBoardSettings? settings)
    {
        var previous = step.OfflineSettingsJson;
        if (settings is null || previous is null || input.SaveBossProgress is not { } save) return null;
        return () =>
        {
            var updated = settings.Serialize();
            if (previous is not null && save(step.StepId, previous, updated))
                previous = updated;
            else
                previous = null;
        };
    }

    private static AutoBossTask BuildPlanBoss(OneDragonFlowConfig t, Action? onRewardClaimed)
    {
        if (t.IsBossRunLimitReached) throw new AgentTaskFailureException("step_skipped", "首领累计次数已达上限。");
        if (string.IsNullOrWhiteSpace(t.AutoBossName)) throw new InvalidOperationException("模板未选择首领。");
        var p = AutoBossParam.CreateWithoutDefaultConfig(ResolvePlanStrategy(t.AutoBossStrategyName));
        p.BossName = t.AutoBossName;
        p.StrategyName = EffectivePlanStrategyName(t.AutoBossStrategyName);
        p.TeamName = t.AutoBossTeamName;
        p.SpecifyRunCount = t.AutoBossSpecifyRunCount;
        p.RunCount = t.AutoBossRunCount;
        if (p.SpecifyRunCount && t.AutoBossTotalRunCountLimit > 0)
        {
            var remaining = t.AutoBossTotalRunCountLimit - t.AutoBossCompletedRunCount;
            p.RunCount = Math.Min(p.RunCount, remaining);
            p.RewardClaimedCallback = () =>
            {
                t.AutoBossCompletedRunCount++;
                onRewardClaimed?.Invoke();
            };
        }
        p.UseTransientResin = t.AutoBossUseTransientResin;
        p.UseFragileResin = t.AutoBossUseFragileResin;
        p.ReviveRetryCount = t.AutoBossReviveRetryCount;
        p.ReturnToStatueAfterEachRound = t.AutoBossReturnToStatueAfterEachRound;
        p.RewardRecognitionEnabled = t.AutoBossRewardRecognitionEnabled;
        p.Timeout = t.AutoBossTimeout;
        return new AutoBossTask(p);
    }
}
