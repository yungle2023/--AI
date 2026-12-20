using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoDomain;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

// 模板和计划共用步骤投影。界面直接消费结构化结果，不再反序列化 MCP 响应。
[JsonObject(NamingStrategyType = typeof(Newtonsoft.Json.Serialization.CamelCaseNamingStrategy))]
internal sealed record DragonPreviewStep(string? StepId, string? DisplayName, string DriverType, string? EntryRef,
    bool Enabled, bool BeforeStart, string State, string? ParameterSource = null, JObject? Sources = null,
    JObject? Parameters = null, JObject? Effective = null, List<string>? Issues = null);

internal sealed record EffectivePlanPreview(PlanPreflight Check, IReadOnlyList<DragonPreviewStep> Steps);

public sealed partial class PlanService
{
    internal object PreviewEffectivePlan(string uid, string? day, AllConfig defaults, bool usePlanDay)
    {
        var (check, steps) = ReadPlanPreview(uid, day, defaults, usePlanDay);
        var input = check.Input;
        var preview = new
        {
            scope = "next_submission", input.Plan.Uid, input.Plan.Day, input.Plan.PlanRevision,
            input.Plan.TemplateName, templateLoaded = input.Template != null,
            check.GameDay, check.ScheduleDay, usePlanDay, input.StartIndex, steps, check.HasErrors,
            issues = check.Issues.Select(i => new { i.Severity, i.Code, i.StepId, i.Parameter }).ToArray()
        };
        if (Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(preview)) > 512 * 1024)
            throw new PlanException("preview_too_large", "计划明细超过预览容量。");
        return preview;
    }

    internal EffectivePlanPreview ReadPlanPreview(string uid, string? day, AllConfig defaults, bool usePlanDay = false)
    {
        Uid(uid);
        // 复用提交前的冻结与排期校验。不会导入模板，也不会取代已提交任务持有的快照。
        PlanPreflight check;
        try { check = Inspect(uid, day, defaults, usePlanDay: usePlanDay); }
        catch (PlanException ex) when (ex.Code is not ("plan_not_found" or "no_enabled_steps" or "template_required" or "template_not_found"))
        {
            // 预检的底层异常可能含原始脚本、路径或配置片段。
            throw new PlanException(ex.Code, "计划或引用的资源无法预览，请检查保存的计划和本地配置。");
        }
        var input = check.Input;
        var weekday = DateOnly.ParseExact(check.ScheduleDay, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayOfWeek;
        var steps = new List<DragonPreviewStep>();
        foreach (var step in input.Plan.Steps)
        {
            var beforeStart = steps.Count < input.StartIndex;
            if (beforeStart || !step.Enabled || step.DriverType == Group)
            {
                steps.Add(new(step.StepId, step.DisplayName, step.DriverType, step.EntryRef, step.Enabled, beforeStart,
                    beforeStart ? "before_start" : !step.Enabled ? "disabled" : "script_group"));
                continue;
            }
            var snapshot = input.StepSettings.GetValueOrDefault(step.StepId);
            var settings = snapshot ?? OfflineBoardSettings.FromDefaults(input.Template, defaults);
            steps.Add(PreviewDragonStep(step.StepId, step.DisplayName, true, false, false,
                settings, defaults, weekday, step.EntryRef, snapshot != null));
        }
        return new(check, steps);
    }

    // 只读磁盘快照。原版 ViewModel 在初始化、变更选择和执行时都可能保存配置，不能用于查询。
    internal object PreviewOneDragon(string? templateName, AllConfig defaults, DateOnly scheduleDay)
    {
        try
        {
            var folder = Path.Combine(_user, "OneDragon");
            if (Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new PlanException("invalid_asset_ref", "无法预览链接目录中的配置。");
            if (string.IsNullOrEmpty(templateName)) return OneDragonCatalog(defaults);
            if (!SafeDragonName(templateName)) throw new PlanException("invalid_asset_ref", "请使用目录中的配置名。");
            var (flow, digest) = ReadDragonFile(templateName);
            var issues = new List<string>();
            if (flow.Name != templateName) issues.Add("配置内部名称与文件名不同，按文件名预览。");
            var enabled = flow.TaskEnabledList ?? throw InvalidTemplate("缺少有效的任务开关表。");
            var legacy = flow.TaskDefinitions is not { Count: > 0 };
            var order = flow.TaskOrder is { Count: > 0 } ? flow.TaskOrder : enabled.Keys.ToList();
            if (order.Count > 256) throw InvalidTemplate("任务过多，无法完整预览。");
            var rows = new List<(string Key, string Name, bool Enabled)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // 与 LoadDisplayTaskListFromConfig 保持一致：有显式顺序时不补排其余键，保留同名和重复步骤。
            foreach (var key in order)
            {
                if (string.IsNullOrEmpty(key)) throw InvalidTemplate("存在空的任务标识。");
                if (!seen.Add(key)) issues.Add("顺序中有重复标识，原版会重复加载该任务。");
                if (!enabled.TryGetValue(key, out var on))
                {
                    issues.Add("有顺序项缺少任务开关，原版加载时跳过。");
                    continue;
                }
                var name = legacy ? key : flow.TaskDefinitions!.GetValueOrDefault(key);
                if (name is null)
                {
                    issues.Add("有顺序项缺少任务定义，原版加载时跳过。");
                    continue;
                }
                rows.Add((key, name, on));
            }
            if (enabled.Keys.Any(k => !seen.Contains(k))) issues.Add("部分开关未列入任务顺序，不参与加载。");
            var startIndex = 0;
            if (!string.IsNullOrEmpty(flow.NextTaskId))
            {
                // 旧格式用任务名作为键，原版加载时生成新 GUID，不能用旧键命中续跑 ID。
                var found = legacy ? -1 : rows.FindIndex(r => r.Key == flow.NextTaskId);
                if (found < 0) issues.Add("未匹配到原版续跑标记，按从头开始预览。");
                else startIndex = found;
            }
            if (!rows.Skip(startIndex).Any(x => x.Enabled)) issues.Add("起点之后没有可用的已启用任务。");
            var settings = OfflineBoardSettings.FromDefaults(flow, defaults);
            var steps = new List<object>();
            var remainingBytes = 512 * 1024;
            foreach (var row in rows)
            {
                var step = PreviewDragonStep(row.Key, row.Name, row.Enabled, legacy, steps.Count < startIndex,
                    settings, defaults, scheduleDay.DayOfWeek);
                remainingBytes -= Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(step));
                if (remainingBytes < 0) throw InvalidTemplate("任务明细超过预览容量。");
                steps.Add(step);
            }
            var completionAction = flow.CompletionAction switch
            {
                null or "" or "无" => "无",
                "关闭游戏" or "关闭软件" or "关闭游戏和软件" or "关机" => flow.CompletionAction,
                _ => "未知"
            };
            return new
            {
                templateName, source = "one_dragon_file", sha256 = digest,
                scheduleDay = scheduleDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                completionAction, startIndex, steps, issues,
                scope = "已保存的原版配置和当前主配置。未核验队伍、策略、游戏状态、动态奖励或实际消耗。"
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new PlanException("plan_storage_error", "无法读取原版一条龙配置。");
        }
    }

    private object OneDragonCatalog(AllConfig defaults)
    {
        var templates = new List<string>();
        var matched = new List<string>();
        var issues = new List<string>();
        var names = Names("OneDragon");
        long remaining = 8 * 1024 * 1024;
        if (names.Length > 512) throw InvalidTemplate("配置数量超过预览容量。");
        foreach (var name in names)
        {
            if (!SafeDragonName(name)) { issues.Add("已跳过不支持的配置名。"); continue; }
            try
            {
                remaining -= new FileInfo(AssetPath("OneDragon", name)).Length;
                if (remaining < 0) throw new InvalidDataException("配置总量超过预览容量。");
                var (flow, _) = ReadDragonFile(name);
                templates.Add(name);
                // 原版按配置内部 Name 匹配主配置的选择，文件名仅用于定位文件。
                if (flow.Name == defaults.SelectedOneDragonFlowConfigName) matched.Add(name);
            }
            catch (Exception ex) when (ex is PlanException or IOException or UnauthorizedAccessException)
            {
                issues.Add($"无法读取配置「{name}」，已跳过。");
            }
        }
        // 选择失效时原版回退到文件系统枚举的第一项，不能用这里的排序代替。
        string? selectedTemplate = issues.Count == 0 && matched.Count == 1 ? matched[0] : null;
        if (selectedTemplate == null)
            issues.Add(names.Length == 0 ? "没有已保存的配置，未生成默认文件。" : "无法唯一确认原版选择，请指定配置名。");
        return new { templates, selectedTemplate, issues };
    }

    private (OneDragonFlowConfig Flow, string Sha256) ReadDragonFile(string name)
    {
        var path = AssetPath("OneDragon", name);
        if (!File.Exists(path)) throw new PlanException("template_not_found", "找不到指定的一条龙配置。");
        RequireLocalFile(_user, path, name);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 512 * 1024) throw InvalidTemplate("单个配置文件过大。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            var root = JObject.Parse(Decode(bytes), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            var flow = root.ToObject<OneDragonFlowConfig>() ?? throw InvalidTemplate("空配置。");
            return (flow, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException)
        {
            throw InvalidTemplate("文件格式无效。");
        }
    }

    private static bool SafeDragonName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 240 || value.Contains('@')) return false;
        try { AssetName(value); return true; }
        catch (PlanException) { return false; }
    }

    private DragonPreviewStep PreviewDragonStep(string key, string name, bool enabled, bool legacy, bool beforeStart,
        OfflineBoardSettings settings, AllConfig defaults, DayOfWeek day, string? planEntry = null, bool frozenStep = false)
    {
        var issues = new List<string>();
        var builtin = planEntry == null ? Builtins.FirstOrDefault(x => x.DisplayName == name)
            : Builtins.Single(x => x.EntryRef == planEntry);
        var entryRef = builtin?.EntryRef ?? (SafeDragonName(name) ? name : null);
        var flow = settings.OneDragon;
        // 仅投影本体支持的字段，不序列化整个主配置、扩展属性、脚本内容或战斗策略文件。
        var parameters = builtin != null && PlanStepParameters.Supports(builtin.EntryRef)
            ? PlanStepParameters.Read(builtin.EntryRef, settings) : null;
        var source = frozenStep ? "step_settings" : "template";
        var state = beforeStart ? "before_start" : !enabled ? "disabled" : builtin == null ? "script_group" : "configured";
        string parameterSource = frozenStep ? "账号计划保存的步骤设置" : "原版一条龙配置";
        object? sources = null;
        object? effective = null;
        switch (builtin?.EntryRef)
        {
            case "auto_domain":
                var d = flow.GetDomainSchedule(day);
                var domain = settings.AutoDomainConfig;
                parameterSource += frozenStep ? "，战斗策略沿用主配置" : "，战斗策略、秘境树脂与圣遗物设置沿用主配置";
                sources = new { schedule = source, strategyName = "global", domainSettings = frozenStep ? source : "global" };
                if (string.IsNullOrWhiteSpace(d.Domain))
                {
                    issues.Add(planEntry == null ? "未选择当日秘境，原版会跳过。" : "未选择当日秘境，计划预检不通过。");
                    if (state == "configured") state = planEntry == null ? "skipped" : "invalid";
                }
                if (d.Domain == AutoDomainTask.TrainingGuideOption) issues.Add("培养指南目标与实际轮次取决于运行时识别。");
                effective = new
                {
                    domainName = d.Domain, partyName = d.Party, sundaySelectedValue = d.Reward,
                    domainField = d.DomainField, partyField = d.PartyField, rewardField = d.RewardField,
                    strategyName = AgentRunService.EffectivePlanStrategyName(defaults.AutoFightConfig.StrategyName),
                    specifyResinUse = domain.SpecifyResinUse, resinPriorityList = domain.ResinPriorityList,
                    originalResin20UseCount = domain.OriginalResin20UseCount, originalResin40UseCount = domain.OriginalResin40UseCount
                };
                break;
            case "auto_ley_line_outcrop":
                var ley = AgentRunService.BuildPlanLeyLineConfig(flow, defaults.AutoLeyLineOutcropConfig, day);
                var scheduled = flow.ShouldRunLeyLineOn(day);
                if (!scheduled)
                {
                    issues.Add("指定游戏日未安排地脉花，会跳过。");
                    if (state == "configured") state = "skipped";
                }
                parameterSource += "，未指定的花种、地区和次数沿用主配置地脉花设置";
                sources = new { schedule = source, count = flow.LeyLineRunCount > 0 ? source : "global", team = "global" };
                effective = new
                {
                    scheduled, type = ley.LeyLineOutcropType, country = ley.Country,
                    count = state == "configured" ? Math.Max(1, ley.Count) : (int?)null,
                    countMode = !ley.IsResinExhaustionMode ? "fixed" : ley.OpenModeCountMin ? "resin_capped" : "resin_dynamic",
                    openModeCountMin = ley.OpenModeCountMin,
                    exhaustionMode = flow.LeyLineResinExhaustionMode, team = ley.Team, friendshipTeam = ley.FriendshipTeam,
                    useTransientResin = ley.UseTransientResin, useFragileResin = ley.UseFragileResin,
                    strategyName = string.IsNullOrWhiteSpace(ley.FightConfig?.StrategyName)
                        ? defaults.AutoFightConfig.StrategyName : ley.FightConfig.StrategyName
                };
                break;
            case "auto_boss":
                var limit = flow.AutoBossSpecifyRunCount && flow.AutoBossTotalRunCountLimit > 0;
                if (flow.IsBossRunLimitReached)
                {
                    issues.Add("首领累计领奖次数已达上限，会跳过。");
                    if (state == "configured") state = "skipped";
                }
                else if (string.IsNullOrWhiteSpace(flow.AutoBossName))
                {
                    issues.Add(planEntry == null ? "未选择首领，原版会跳过。" : "未选择首领，计划预检不通过。");
                    if (state == "configured") state = planEntry == null ? "skipped" : "invalid";
                }
                effective = new
                {
                    completedRunCount = flow.AutoBossCompletedRunCount, limitReached = flow.IsBossRunLimitReached,
                    runCount = !flow.AutoBossSpecifyRunCount ? (int?)null : !limit ? flow.AutoBossRunCount :
                        Math.Max(0, Math.Min(flow.AutoBossRunCount, flow.AutoBossTotalRunCountLimit - flow.AutoBossCompletedRunCount)),
                    timeout = flow.AutoBossTimeout, strategyName = AgentRunService.EffectivePlanStrategyName(flow.AutoBossStrategyName)
                };
                break;
            case "auto_stygian_onslaught":
                var stygian = defaults.AutoStygianOnslaughtConfig;
                parameterSource = "主配置的自动幽境危战设置";
                effective = new
                {
                    bossNum = stygian.BossNum, team = stygian.FightTeamName, autoArtifactSalvage = stygian.AutoArtifactSalvage,
                    strategyName = AgentRunService.EffectivePlanStrategyName(stygian.StrategyName),
                    specifyResinUse = stygian.SpecifyResinUse, resinPriorityList = stygian.ResinPriorityList,
                    originalResinUseCount = stygian.OriginalResinUseCount, condensedResinUseCount = stygian.CondensedResinUseCount,
                    transientResinUseCount = stygian.TransientResinUseCount, fragileResinUseCount = stygian.FragileResinUseCount
                };
                break;
            case "claim_mail":
                parameterSource = "原版内置任务，无独立步骤参数";
                break;
            case "craft_resin":
            case "claim_serenitea_pot_rewards":
                if (planEntry == null) issues.Add("此处为模板保存值，原版在运行时会按所选配置重新读取。");
                break;
            case null:
                parameterSource = "原版配置组，未展开组内步骤和运行时进度";
                if (entryRef == null) issues.Add("配置组名称不安全，未读取。");
                else
                {
                    try { RequireLocalFile(_user, AssetPath("ScriptGroup", entryRef), entryRef); }
                    catch (PlanException) { issues.Add("配置组文件缺失或引用无效。"); }
                }
                break;
        }
        var values = effective == null ? null : JObject.FromObject(effective);
        foreach (var data in new[] { parameters, values }.OfType<JObject>())
        foreach (var text in data.Descendants().OfType<JValue>().Where(x => x.Type == JTokenType.String))
        {
            var value = (string)text!;
            if (value.Length <= 128 && !value.Any(char.IsControl) && value.IndexOfAny(['/', '\\', ':', '@']) < 0) continue;
            text.Value = null;
            if (!issues.Contains("已隐藏路径或异常文本。")) issues.Add("已隐藏路径或异常文本。");
        }
        // 账号计划的 ID 不是文件名，必须和预检错误中的 StepId 一致。
        return new(planEntry != null || (!legacy && SafeDragonName(key)) ? key : null,
            entryRef == null ? null : name, builtin == null ? Group : Builtin, entryRef,
            enabled, beforeStart, state, parameterSource, sources == null ? null : JObject.FromObject(sources),
            parameters, values, issues);
    }
}
