using System;
using System.Collections.Generic;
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
            return _runsById.Values.Where(r => r.PlanId == planId && r.RunKind == "account_plan")
                .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.RunId, StringComparer.Ordinal)
                .Take(limit).ToArray();
        }
    }

    internal AgentRunSnapshot? ActiveSnapshot
    {
        get { lock (_sync) return _activeRun == null ? null : _runsById[_activeRun.RunId]; }
    }

    private static AgentRunStepSnapshot[]? FinishSteps(AgentRunSnapshot run, string interrupted) =>
        run.Steps?.Select(s => s.State switch
        {
            "pending" => s with { State = "not_run" },
            "running" => s with { State = interrupted, EndedAt = DateTimeOffset.UtcNow,
                ErrorCode = interrupted == "cancelled" ? "cancelled" : "interrupted" },
            _ => s
        }).ToArray();

    private void UpdateStep(ActiveRunHandle handle, int index, string state, string? detail = null, string? error = null)
    {
        lock (_sync)
        {
            var snapshot = _runsById[handle.RunId];
            var steps = snapshot.Steps!.ToArray();
            var step = steps[index];
            steps[index] = step with { State = state, Detail = detail, ErrorCode = error,
                StartedAt = step.StartedAt ?? DateTimeOffset.UtcNow,
                EndedAt = state == "running" ? null : DateTimeOffset.UtcNow };
            snapshot = snapshot with { Steps = steps };
            WriteRunFileAtomically(handle.RunsDirectory, snapshot);
            _runsById[handle.RunId] = snapshot;
        }
    }

    private static bool IsPlanRunCancelled(ActiveRunHandle handle, CancellationToken ct) =>
        ct.IsCancellationRequested
        || handle.StopRequested
        || handle.Cts.IsCancellationRequested
        || handle.AmbientScope is { IsCancellationRequested: true };

    private async Task ExecutePlanAsync(ActiveRunHandle handle, FrozenPlan input, CancellationToken ct)
    {
        var config = handle.FrozenConfig!;
        TaskRunner? runner = null;
        // Tests may inject step/group executors; skip game runtime in that case.
        var useProductionRuntime = _planStepExecutor is null && _planProjectExecutor is null;
        try
        {
            if (useProductionRuntime)
            {
                await EnsureGameRuntimeReadyAsync(config, true, ct);
                runner = new TaskRunner();
                RunnerContext.Instance.Clear();
                runner.Init();
            }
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
                UpdateStep(handle, i, "running");
                try
                {
                    if (_planStepExecutor != null) await _planStepExecutor(step, ct);
                    else if (step.DriverType == PlanService.Group)
                    {
                        var group = await RunPlanGroupAsync(input, step, ct);
                        ct.ThrowIfCancellationRequested();
                        if (useProductionRuntime) MainUiGameUidVerifier.CheckCapture();
                        UpdateStep(handle, i, group.Executed == 0 ? "skipped" : "succeeded",
                            $"已执行 {group.Executed} 次，按调度规则跳过 {group.Skipped} 次。");
                        continue;
                    }
                    else await RunPlanStepAsync(input, config, step, ct);
                    ct.ThrowIfCancellationRequested();
                    if (useProductionRuntime) MainUiGameUidVerifier.CheckCapture();
                }
                catch (AgentTaskFailureException ex) when (ex.ErrorCode == "step_skipped" && !IsPlanRunCancelled(handle, ct))
                {
                    UpdateStep(handle, i, "skipped", ex.Message);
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
                            UpdateStep(handle, i, "failed", captureEx.Message, captureEx.ErrorCode);
                            throw;
                        }
                        catch
                        {
                            // Keep the original step exception when capture check itself fails for other reasons.
                        }
                    }

                    var code = (ex as AgentTaskFailureException)?.ErrorCode
                        ?? (ex is OperationCanceledException ? "step_cancelled" : "step_exception");
                    UpdateStep(handle, i, "failed", ex.Message, code);
                    if (code is "uid_mismatch" or "game_exited" or "capture_not_initialized" or "capture_stopped") throw;
                    failed = true;
                    continue;
                }
                UpdateStep(handle, i, "succeeded", step.DriverType == PlanService.Builtin && step.EntryRef == "claim_mail"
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

    private Task<PlanScriptGroupResult> RunPlanGroupAsync(FrozenPlan input, AgentPlanStep step, CancellationToken ct)
    {
        var group = ScriptGroup.FromJson(input.GroupJson[step.EntryRef]);
        if (_planProjectExecutor is not null)
        {
            var runner = new PlanScriptGroupRunner(_planProjectExecutor, delayBetweenProjects: false);
            return ScriptService.RunProjectsInPlanScopeAsync(group.Projects, step.EntryRef, input.Scripts, runner, ct);
        }

        var scripts = (ScriptService)App.GetService<IScriptService>()!;
        return scripts.RunProjectsInPlanScopeAsync(group.Projects, step.EntryRef, input.Scripts, input.Plan.Uid, ct);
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
                var (party, domain, sunday) = template.GetDomainConfig();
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
                if (string.IsNullOrEmpty(stygian.StrategyName))
                    stygian.StrategyName = "根据队伍自动选择";
                var stygianParam = new AutoStygianOnslaughtParam();
                stygianParam.SetAutoStygianOnslaughtConfig(stygian);
                await new AutoStygianOnslaughtTask(stygianParam, ResolvePlanStrategy(stygian.StrategyName)).RunInPlanAsync(ct);
                break;
            case "auto_boss":
                var boss = BuildPlanBoss(template, BossProgressCallback(input, step, stepSettings));
                await boss.Start(ct);
                break;
            case "auto_ley_line_outcrop":
                if (!template.ShouldRunLeyLineToday()) throw new AgentTaskFailureException("step_skipped", "模板未安排今日地脉花。");
                var ley = BuildPlanLeyLineConfig(template, config.AutoLeyLineOutcropConfig);
                var param = new AutoLeyLineOutcropParam();
                param.SetAutoLeyLineOutcropConfig(ley);
                await new AutoLeyLineOutcropTask(param, template.LeyLineOneDragonMode).RunInPlanAsync(ct);
                break;
            default: throw new AgentTaskFailureException("unknown_entry", step.EntryRef);
        }
    }

    internal static AutoLeyLineOutcropConfig BuildPlanLeyLineConfig(OneDragonFlowConfig template, AutoLeyLineOutcropConfig baseline)
    {
        var ley = CloneSection(baseline);
        (ley.LeyLineOutcropType, ley.Country) = template.GetLeyLineConfigForToday(ley);
        ley.IsResinExhaustionMode = template.LeyLineResinExhaustionMode;
        ley.OpenModeCountMin = template.LeyLineOpenModeCountMin;
        if (template.LeyLineRunCount > 0) ley.Count = template.LeyLineRunCount;
        return ley;
    }

    private static T CloneSection<T>(T section) where T : new() =>
        JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(section)) ?? new();

    private static string ResolvePlanStrategy(string? name) =>
        ResolveFightStrategyOrThrow(string.IsNullOrEmpty(name) ? "根据队伍自动选择" : name);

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
        if (string.IsNullOrWhiteSpace(t.AutoBossName)) throw new InvalidOperationException("模板未选择首领。");
        var p = AutoBossParam.CreateWithoutDefaultConfig(ResolvePlanStrategy(t.AutoBossStrategyName));
        p.BossName = t.AutoBossName;
        p.StrategyName = string.IsNullOrEmpty(t.AutoBossStrategyName) ? "根据队伍自动选择" : t.AutoBossStrategyName;
        p.TeamName = t.AutoBossTeamName;
        p.SpecifyRunCount = t.AutoBossSpecifyRunCount;
        p.RunCount = t.AutoBossRunCount;
        if (p.SpecifyRunCount && t.AutoBossTotalRunCountLimit > 0)
        {
            var remaining = t.AutoBossTotalRunCountLimit - t.AutoBossCompletedRunCount;
            if (remaining <= 0) throw new AgentTaskFailureException("step_skipped", "首领累计次数已达上限。");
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
