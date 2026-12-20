using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recorder;
using BetterGenshinImpact.Core.Recorder.Model;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Core.Script.Project;
using BetterGenshinImpact.Core.Script.Utils;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoDomain;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.Helpers;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record PlanPreflightIssue(string Severity, string Code, string Message, string? StepId = null,
    string? DisplayName = null, string? Parameter = null, string? AssetRef = null)
{
    public string Describe() => DisplayName is null ? Message : $"「{DisplayName}」{Message}";
}

internal sealed record PlanWindowCheck(string State, int? Width = null, int? Height = null, float? DpiScale = null);

internal sealed record PlanPreflight(FrozenPlan Input, string GameDay, string ScheduleDay,
    PlanWindowCheck Window, PlanPreflightIssue[] Issues, bool CanSubmitToday)
{
    public bool HasErrors => Issues.Any(issue => issue.Severity == "error");
    public bool CanSubmit => !HasErrors && CanSubmitToday;
}

public sealed partial class PlanService
{
    internal PlanPreflight Inspect(string uid, string? day, AllConfig config, bool switchAccount = false, bool usePlanDay = false)
    {
        var input = Preflight(uid, day, switchAccount);
        var currentGameDay = CurrentGameDay();
        var currentDate = currentGameDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var planDay = DateOnly.ParseExact(input.Plan.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var scheduleDay = usePlanDay ? planDay : currentGameDay;
        var scheduleDate = scheduleDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var issues = ValidateInputs(input, config, scheduleDay);
        var todayFirstError = (scheduleDay == currentGameDay ? issues : ValidateInputs(input, config, currentGameDay))
            .FirstOrDefault(issue => issue.Severity == "error");
        if (input.Plan.Day != currentDate)
        {
            if (!usePlanDay)
            {
                issues.Add(new("warning", "plan_day_differs", $"所选计划日期为 {input.Plan.Day}，本次预检按当前游戏日 {currentDate} 的星期排期检查。"));
            }
            else
            {
                issues.Add(new("warning", "plan_day_differs", todayFirstError is null
                    ? $"所选计划日期为 {input.Plan.Day}（已按该日期星期排期检查）；当前游戏日为 {currentDate}，若今日直接提交将按今日排期运行。"
                    : $"所选计划日期为 {input.Plan.Day}（已按该日期星期排期检查）；当前游戏日 {currentDate} 排期未就绪（{todayFirstError.Describe()}），今日不可直接提交。"));
            }
        }
        var window = ReadPlanWindow();
        if (CheckPlanWindow(window, switchAccount) is { } warning) issues.Add(warning);
        return new(input, currentDate, scheduleDate, window, issues.ToArray(), todayFirstError is null);
    }

    private DateOnly CurrentGameDay() => DateOnly.FromDateTime(_clock.GetServerTimeNow().AddHours(-4).DateTime);

    private static void RequireNoPreflightErrors(List<PlanPreflightIssue> issues)
    {
        if (issues.FirstOrDefault(issue => issue.Severity == "error") is { } first)
            throw new PlanException("plan_preflight_failed", first.Describe(), new { Issues = issues.ToArray() });
    }

    private List<PlanPreflightIssue> ValidateInputs(FrozenPlan input, AllConfig config, DateOnly gameDay)
    {
        var issues = new List<PlanPreflightIssue>();
        var strategies = new Dictionary<(string Name, bool AllowCombo), string?>();
        foreach (var step in input.Plan.Steps.Skip(input.StartIndex).Where(step => step.Enabled))
        {
            void Error(string code, string message, string? field = null, string? asset = null) =>
                issues.Add(new("error", code, message, step.StepId, step.DisplayName, field, asset));

            if (step.DriverType == Group)
            {
                ValidateGroup(input, step, issues, config);
                continue;
            }

            void Party(string? pattern, string field)
            {
                if (string.IsNullOrEmpty(pattern)) return;
                try { _ = new Regex(pattern); }
                catch (ArgumentException) { Error("invalid_party_pattern", "队伍名称的匹配表达式无效。", field); }
            }

            void Strategy(string? name, string field, bool allowCombo = false)
            {
                var key = (Name: name ?? string.Empty, AllowCombo: allowCombo);
                if (!strategies.TryGetValue(key, out var error))
                    strategies[key] = error = CheckFightStrategy(key.Name, key.AllowCombo);
                if (error is not null) Error("invalid_fight_strategy", error, field);
            }

            // 与 ResinUseRecord.BuildFromDomainParam 的两个重载一致，任务构造时就会检查，早于培养指南识别。
            void ResinCounts(bool specified, string field, params int[] counts)
            {
                if (specified && !counts.Any(count => count > 0))
                    Error("invalid_resin_counts", "已指定树脂次数，请至少为一种树脂设置正数。", field);
            }

            void Domain(string name, string field)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    Error("domain_required", $"游戏日 {gameDay:yyyy-MM-dd} 未安排秘境。", field);
                    return;
                }
                try
                {
                    if (!MapLazyAssets.Get().DomainPositionMap.ContainsKey(name))
                        Error("unknown_domain", $"本体秘境目录中没有「{name}」。", field);
                }
                catch (Exception ex)
                {
                    Error("domain_catalog_unavailable", $"无法读取本体秘境目录。{ex.Message}", field);
                }
            }

            var settings = input.StepSettings.GetValueOrDefault(step.StepId);
            var flow = settings?.OneDragon ?? input.Template;
            switch (step.EntryRef)
            {
                case "craft_resin" when flow is not null:
                    if (flow.CraftingBenchCountry is not ("枫丹" or "稻妻" or "璃月" or "蒙德"))
                        Error("invalid_crafting_country", "请选择本体支持的合成台地区。", "craftingBenchCountry");
                    break;
                case "auto_domain" when flow is not null:
                    var schedule = flow.GetDomainSchedule(gameDay.DayOfWeek);
                    var domainConfig = settings?.AutoDomainConfig ?? config.AutoDomainConfig;
                    ResinCounts(domainConfig.SpecifyResinUse, settings is null ? "autoDomainConfig.specifyResinUse" : "specifyResinUse",
                        domainConfig.OriginalResinUseCount, domainConfig.OriginalResin20UseCount, domainConfig.OriginalResin40UseCount,
                        domainConfig.CondensedResinUseCount, domainConfig.TransientResinUseCount, domainConfig.FragileResinUseCount);
                    if (schedule.Domain == AutoDomainTask.TrainingGuideOption)
                    {
                        if (domainConfig.TrainingGuideCalculateRunsEnabled &&
                            !string.IsNullOrWhiteSpace(domainConfig.TrainingGuideFallbackDomainName))
                            Domain(domainConfig.TrainingGuideFallbackDomainName, "trainingGuideFallbackDomainName");
                    }
                    else
                        Domain(schedule.Domain, schedule.DomainField);
                    Party(schedule.Party, schedule.PartyField);
                    if (schedule.Reward is not (null or "" or "0" or "1" or "2" or "3"))
                        Error("invalid_domain_reward", "生效的周日奖励选项无效。", schedule.RewardField);
                    Strategy(AgentRunService.EffectivePlanStrategyName(config.AutoFightConfig.StrategyName),
                        "autoFightConfig.strategyName", allowCombo: true);
                    break;
                case "auto_boss" when flow is not null:
                    if (flow.IsBossRunLimitReached)
                    {
                        issues.Add(new("warning", "boss_limit_reached", "首领累计次数已达上限，执行时会跳过。",
                            step.StepId, step.DisplayName, "autoBossTotalRunCountLimit"));
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(flow.AutoBossName))
                        Error("boss_required", "请选择首领。", "autoBossName");
                    else if (!AutoBossData.IsSupportedBoss(flow.AutoBossName))
                        Error("unknown_boss", $"本体首领目录中没有「{flow.AutoBossName}」。", "autoBossName");
                    Party(flow.AutoBossTeamName, "autoBossTeamName");
                    Strategy(AgentRunService.EffectivePlanStrategyName(flow.AutoBossStrategyName), "autoBossStrategyName");
                    break;
                case "auto_ley_line_outcrop" when flow is not null:
                    if (!flow.ShouldRunLeyLineOn(gameDay.DayOfWeek))
                    {
                        issues.Add(new("warning", "ley_line_not_scheduled", $"游戏日 {gameDay:yyyy-MM-dd} 未安排地脉花，执行时会跳过。",
                            step.StepId, step.DisplayName));
                        break;
                    }
                    var ley = config.AutoLeyLineOutcropConfig;
                    var (type, country) = flow.GetLeyLineConfig(gameDay.DayOfWeek, ley);
                    if (type is not ("启示之花" or "藏金之花"))
                        Error("invalid_ley_line_type", $"生效的地脉花种类「{type}」无效。", "leyLineOutcropType");
                    if (country is not ("蒙德" or "璃月" or "稻妻" or "须弥" or "枫丹" or "纳塔" or "挪德卡莱" or "至冬"))
                        Error("invalid_ley_line_country", "请选择生效的地脉花地区。", "country");
                    Party(ley.Team, "autoLeyLineOutcropConfig.team");
                    Party(ley.FriendshipTeam, "autoLeyLineOutcropConfig.friendshipTeam");
                    if (string.IsNullOrWhiteSpace(ley.Team) && !string.IsNullOrWhiteSpace(ley.FriendshipTeam))
                        Error("ley_line_team_required", "启用好感队伍时需要先指定战斗队伍。", "autoLeyLineOutcropConfig.team");
                    var usesGlobalStrategy = string.IsNullOrWhiteSpace(ley.FightConfig?.StrategyName);
                    Strategy(usesGlobalStrategy ? config.AutoFightConfig.StrategyName : ley.FightConfig?.StrategyName,
                        usesGlobalStrategy ? "autoFightConfig.strategyName" : "autoLeyLineOutcropConfig.fightConfig.strategyName");
                    break;
                case "claim_daily_rewards" when flow is not null:
                    if (flow.AdventurersGuildCountry is not ("枫丹" or "稻妻" or "璃月" or "蒙德" or "挪德卡莱"))
                        Error("invalid_guild_country", "请选择本体支持的冒险家协会地区。", "adventurersGuildCountry");
                    Party(flow.DailyRewardPartyName, "dailyRewardPartyName");
                    break;
                case "claim_serenitea_pot_rewards" when flow is not null:
                    if (flow.SereniteaPotTpType is not ("地图传送" or "尘歌壶道具"))
                        Error("invalid_pot_teleport", "请选择尘歌壶传送方式。", "sereniteaPotTpType");
                    break;
                case "auto_stygian_onslaught":
                    var stygian = config.AutoStygianOnslaughtConfig;
                    ResinCounts(stygian.SpecifyResinUse, "autoStygianOnslaughtConfig.specifyResinUse",
                        stygian.OriginalResinUseCount, stygian.CondensedResinUseCount, stygian.TransientResinUseCount, stygian.FragileResinUseCount);
                    Strategy(AgentRunService.EffectivePlanStrategyName(stygian.StrategyName), "autoStygianOnslaughtConfig.strategyName");
                    break;
            }
        }
        return issues;
    }

    private string? CheckFightStrategy(string name, bool allowCombo)
    {
        if (string.IsNullOrWhiteSpace(name)) return "尚未选择战斗策略。";
        if (name == AutoFightParam.ComboStrategyName)
            return allowCombo ? null : "此任务不支持自动连招策略。";
        try
        {
            var directory = Path.Combine(_user, "AutoFight");
            ChildPath(directory, name + ".txt");
            var (path, type) = AutoFightParam.ResolveStrategyPath(name, directory);
            if (name == "根据队伍自动选择")
                return Directory.Exists(path) && Directory.EnumerateFiles(path, "*.txt", RecursiveAssets).Any(HasFightCommands)
                    ? null : "自动选择策略需要至少一份有效的 TXT 战斗脚本。";
            if (!File.Exists(path)) return $"找不到战斗策略「{name}」。";
            if (type == "json") JsonCombatStrategyParser.ParseDefinition(Decode(ReadBytes(path)));
            else if (CombatScriptParser.Parse(path).CombatCommands.Count == 0) return $"战斗策略「{name}」没有有效的战斗指令。";
            return null;
        }
        catch (Exception ex)
        {
            return $"战斗策略「{name}」无法读取或解析。{ex.Message}";
        }
    }

    private static bool HasFightCommands(string path)
    {
        try { return CombatScriptParser.Parse(path).CombatCommands.Count > 0; }
        catch (Exception) { return false; }
    }

    private static readonly EnumerationOptions RecursiveAssets = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    private void ValidateGroup(FrozenPlan input, AgentPlanStep step, List<PlanPreflightIssue> issues, AllConfig? config = null)
    {
        void Error(string code, string message, string? field, string? asset) =>
            issues.Add(new("error", code, message, step.StepId, step.DisplayName, field, asset));

        var group = ScriptGroup.FromJson(input.GroupJson[step.EntryRef]);
        var pathing = group.Config?.PathingConfig;
        var groupStrategy = pathing is { Enabled: true, AutoFightEnabled: true } ? pathing.AutoFightConfig?.StrategyName : null;
        var checkedStrategy = !string.IsNullOrWhiteSpace(groupStrategy) && groupStrategy != "根据队伍自动选择";
        if (checkedStrategy && CheckFightStrategy(groupStrategy!, allowCombo: true) is { } strategyError)
            Error("invalid_fight_strategy", strategyError, "pathingConfig.autoFightConfig.strategyName", groupStrategy);

        foreach (var project in group.Projects.Where(project => project.Status == "Enabled"))
        {
            var asset = project.Type == "Javascript" ? project.FolderName : project.Name;
            try
            {
                switch (project.Type)
                {
                    case "Javascript":
                        var script = input.Scripts[project.FolderName];
                        var manifest = Manifest.FromJson(script.ManifestJson);
                        if (!string.IsNullOrWhiteSpace(manifest.BgiVersion) && Global.IsNewVersion(manifest.BgiVersion))
                            Error("script_requires_newer_version", $"脚本「{manifest.Name}」需要 BetterGI {manifest.BgiVersion}。", "bgiVersion", asset);
                        if (!string.IsNullOrWhiteSpace(manifest.SettingsUi))
                        {
                            var settingsPath = ChildPath(script.ProjectPath, manifest.SettingsUi);
                            asset = Path.GetRelativePath(_user, settingsPath).Replace('\\', '/');
                            RequireFile(settingsPath);
                            manifest.LoadSettingItems(script.ProjectPath);
                        }
                        foreach (var image in Directory.EnumerateFiles(script.ProjectPath, "*", RecursiveAssets))
                        {
                            if (HasValidImageHeader(image)) continue;
                            var reference = Path.GetRelativePath(_user, image).Replace('\\', '/');
                            Error("invalid_script_image", $"脚本图片「{reference}」的文件头与扩展名不符。", null, reference);
                            break;
                        }
                        break;
                    case "Pathing":
                        var routePath = ChildPath(Path.Combine(_user, "AutoPathing"), Path.Combine(project.FolderName, project.Name));
                        var route = PathingTask.BuildFromJson(JsonMerger.getMergePathingJson(routePath, strict: true));
                        if (route.Positions is not { Count: > 0 } || route.Positions.Any(point => point is null))
                            Error("empty_pathing_route", $"路线「{asset}」没有有效点位。", "positions", asset);
                        if (!string.IsNullOrWhiteSpace(route.Info?.BgiVersion) && Global.IsNewVersion(route.Info.BgiVersion))
                            Error("script_requires_newer_version", $"路线「{asset}」需要 BetterGI {route.Info.BgiVersion}。", "bgiVersion", asset);
                        if (!checkedStrategy && route.Positions?.Any(point =>
                                point?.Action == GameTask.AutoPathing.Model.Enum.ActionEnum.Fight.Code) == true)
                        {
                            checkedStrategy = true;
                            if (pathing is { Enabled: true })
                            {
                                var strategy = AgentRunService.EffectivePlanStrategyName(
                                    pathing.AutoFightEnabled ? groupStrategy : config?.AutoFightConfig.StrategyName);
                                if (CheckFightStrategy(strategy, allowCombo: true) is { } fightError)
                                    Error("invalid_fight_strategy", fightError, pathing.AutoFightEnabled
                                        ? "pathingConfig.autoFightConfig.strategyName" : "autoFightConfig.strategyName", asset);
                            }
                            else
                                issues.Add(new("warning", "route_strategy_dynamic", "路线使用按队伍匹配的战斗配置，需在运行时核对。", step.StepId, step.DisplayName, AssetRef: asset));
                        }
                        break;
                    case "KeyMouse":
                        var macroPath = ChildPath(Path.Combine(_user, "KeyMouseScript"), project.Name);
                        var macro = System.Text.Json.JsonSerializer.Deserialize<KeyMouseScript>(Decode(ReadBytes(macroPath)), KeyMouseRecorder.JsonOptions);
                        if (macro?.MacroEvents is not { Count: > 0 } || macro.MacroEvents.Any(item => item is null))
                            Error("empty_key_mouse_script", $"键鼠脚本「{asset}」没有有效事件。", "macroEvents", asset);
                        break;
                }
            }
            catch (Exception ex)
            {
                Error("invalid_plan_asset", $"配置组项目「{asset}」无法读取或解析。{ex.Message}", null, asset);
            }
        }
    }

    private static bool HasValidImageHeader(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".ico" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp"))
            return true;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[12];
        var bytes = header[..stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)];
        return extension switch
        {
            ".png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" or ".jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
            ".ico" => bytes.StartsWith(new byte[] { 0, 0, 1, 0 }),
            ".gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
            ".bmp" => bytes.StartsWith("BM"u8),
            ".tif" or ".tiff" => bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)
                || bytes.StartsWith("II+\0"u8) || bytes.StartsWith("MM\0+"u8),
            ".webp" => bytes.Length == 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].SequenceEqual("WEBP"u8),
            _ => true
        };
    }

    internal static PlanPreflightIssue? CheckPlanWindow(PlanWindowCheck window, bool switchAccount)
    {
        if (window.State == "minimized")
            return new("warning", "game_window_minimized", "游戏窗口已最小化，启动前需确认画面可见。");
        if (window.Width is not int width || window.Height is not int height) return null;
        if (width * 9L != height * 16L || (switchAccount && (width < 1280 || height < 720)))
            return new("warning", "game_window_resolution", switchAccount
                ? $"游戏客户区为 {width}×{height}，保存账号切换需要至少 1280×720 的 16:9 画面。"
                : $"游戏客户区为 {width}×{height}，依赖画面识别的任务请使用 16:9 分辨率。");
        if (width < 1920 || height < 1080)
            return new("warning", "game_window_low_resolution", $"游戏客户区为 {width}×{height}，部分识别素材需要 1920×1080 画面。");
        return null;
    }

    private static PlanWindowCheck ReadPlanWindow()
    {
        try { return FindPlanWindow(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return new("not_available");
        }
    }

    private static PlanWindowCheck FindPlanWindow()
    {
        if (TaskContext.Instance().Runtime?.Window is { IsAlive: true } attached)
        {
            if (attached.IsMinimized) return new("minimized");
            var viewport = attached.Viewport;
            if (viewport.Width > 0 && viewport.Height > 0)
                return new("available", viewport.Width, viewport.Height, viewport.DpiScale);
        }
        if (ConfigService.Config is null || App.Current is null) return new("not_available");
        var handle = SystemControl.FindGenshinImpactHandle();
        if (handle == 0 || !User32.IsWindow(handle)) return new("not_available");
        if (User32.IsIconic(handle)) return new("minimized");
        var rect = SystemControl.GetGameScreenRect(handle);
        return rect.Width > 0 && rect.Height > 0
            ? new("available", rect.Width, rect.Height, DpiHelper.GetScale(handle).Y) : new("not_available");
    }
}
