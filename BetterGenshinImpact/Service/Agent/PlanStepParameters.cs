using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BetterGenshinImpact.GameTask.AutoArtifactSalvage;
using BetterGenshinImpact.GameTask.AutoDomain.TrainingGuide;
using Newtonsoft.Json.Linq;
using Dragon = BetterGenshinImpact.Core.Config.OneDragonFlowConfig;
using Domain = BetterGenshinImpact.GameTask.AutoDomain.AutoDomainConfig;

namespace BetterGenshinImpact.Service.Agent;

internal static class PlanStepParameters
{
    private static readonly string[] CraftCountries = ["枫丹", "稻妻", "璃月", "蒙德"];
    private static readonly string[] RewardChoices = ["", "0", "1", "2", "3"];
    private static readonly string[] LeyLineTypes = ["", "启示之花", "藏金之花"];
    private static readonly string[] LeyLineCountries = ["", "蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔", "挪德卡莱", "至冬"];
    private static readonly string[] PotSchedule = ["每天重复", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日"];
    private static readonly string[] PotItems = ["布匹", "须臾树脂", "大英雄的经验", "流浪者的经验", "精锻用魔矿", "摩拉", "祝圣精华", "祝圣油膏"];

    private static readonly Dictionary<string, Field[]> Fields = new(StringComparer.Ordinal)
    {
        ["craft_resin"] =
        [
            Flow(nameof(Dragon.CraftingBenchCountry), choices: CraftCountries),
            Flow(nameof(Dragon.MinResinToKeep), note: "合成后保留的原粹树脂数量。")
        ],
        ["auto_domain"] =
        [
            Flow(nameof(Dragon.DomainName)), Flow(nameof(Dragon.PartyName)), Flow(nameof(Dragon.WeeklyDomainEnabled)),
            Flow(nameof(Dragon.SundayEverySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.SundayWeeklySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.MondayDomainName)), Flow(nameof(Dragon.MondayPartyName)), Flow(nameof(Dragon.MondaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.TuesdayDomainName)), Flow(nameof(Dragon.TuesdayPartyName)), Flow(nameof(Dragon.TuesdaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.WednesdayDomainName)), Flow(nameof(Dragon.WednesdayPartyName)), Flow(nameof(Dragon.WednesdaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.ThursdayDomainName)), Flow(nameof(Dragon.ThursdayPartyName)), Flow(nameof(Dragon.ThursdaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.FridayDomainName)), Flow(nameof(Dragon.FridayPartyName)), Flow(nameof(Dragon.FridaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.SaturdayDomainName)), Flow(nameof(Dragon.SaturdayPartyName)), Flow(nameof(Dragon.SaturdaySelectedValue), choices: RewardChoices),
            Flow(nameof(Dragon.SundayDomainName)), Flow(nameof(Dragon.SundayPartyName)), Flow(nameof(Dragon.SundaySelectedValue), choices: RewardChoices),
            DomainSetting(nameof(Domain.SpecifyResinUse)),
            DomainSetting(nameof(Domain.OriginalResinUseCount)), DomainSetting(nameof(Domain.CondensedResinUseCount)),
            DomainSetting(nameof(Domain.TransientResinUseCount)), DomainSetting(nameof(Domain.FragileResinUseCount)),
            DomainSetting(nameof(Domain.AutoArtifactSalvage)),
            new(typeof(AutoArtifactSalvageConfig), nameof(AutoArtifactSalvageConfig.MaxArtifactStar),
                settings => settings.AutoArtifactSalvageConfig, Choices: ["1", "2", "3", "4"]),
            DomainSetting(nameof(Domain.RewardRecognitionEnabled)),
            DomainSetting(nameof(Domain.TrainingGuideCalculateRunsEnabled)),
            DomainSetting(nameof(Domain.TrainingGuideRunPreference), maximum: 1),
            DomainSetting(nameof(Domain.TrainingGuideCraftingBonusReservePercent),
                maximum: TrainingGuideRunCalculator.MaxCraftingBonusReservePercent),
            DomainSetting(nameof(Domain.TrainingGuideFallbackDomainName)),
            DomainSetting(nameof(Domain.TrainingGuideFallbackSundaySelectedValue), choices: RewardChoices)
        ],
        ["auto_boss"] =
        [
            Flow(nameof(Dragon.AutoBossName)), Flow(nameof(Dragon.AutoBossStrategyName)), Flow(nameof(Dragon.AutoBossTeamName)),
            Flow(nameof(Dragon.AutoBossSpecifyRunCount)), Flow(nameof(Dragon.AutoBossRunCount), minimum: 1),
            Flow(nameof(Dragon.AutoBossTotalRunCountLimit), note: "累计运行上限，0 表示不限。"),
            Flow(nameof(Dragon.AutoBossUseTransientResin), note: "开启指定次数后才可启用。"),
            Flow(nameof(Dragon.AutoBossUseFragileResin), note: "开启指定次数后才可启用。"),
            Flow(nameof(Dragon.AutoBossReviveRetryCount)), Flow(nameof(Dragon.AutoBossReturnToStatueAfterEachRound)),
            Flow(nameof(Dragon.AutoBossRewardRecognitionEnabled))
        ],
        ["auto_ley_line_outcrop"] =
        [
            Flow(nameof(Dragon.LeyLineRunCount), note: "0 表示使用独立任务配置的次数。"),
            Flow(nameof(Dragon.LeyLineOneDragonMode)), Flow(nameof(Dragon.LeyLineResinExhaustionMode)),
            Flow(nameof(Dragon.LeyLineOpenModeCountMin)),
            Flow(nameof(Dragon.LeyLineRunMonday)), Flow(nameof(Dragon.LeyLineMondayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineMondayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunTuesday)), Flow(nameof(Dragon.LeyLineTuesdayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineTuesdayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunWednesday)), Flow(nameof(Dragon.LeyLineWednesdayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineWednesdayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunThursday)), Flow(nameof(Dragon.LeyLineThursdayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineThursdayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunFriday)), Flow(nameof(Dragon.LeyLineFridayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineFridayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunSaturday)), Flow(nameof(Dragon.LeyLineSaturdayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineSaturdayCountry), choices: LeyLineCountries),
            Flow(nameof(Dragon.LeyLineRunSunday)), Flow(nameof(Dragon.LeyLineSundayType), choices: LeyLineTypes), Flow(nameof(Dragon.LeyLineSundayCountry), choices: LeyLineCountries)
        ],
        ["claim_daily_rewards"] =
        [
            Flow(nameof(Dragon.AdventurersGuildCountry), choices: ["挪德卡莱", .. CraftCountries]),
            Flow(nameof(Dragon.DailyRewardPartyName))
        ],
        ["claim_serenitea_pot_rewards"] =
        [
            Flow(nameof(Dragon.SereniteaPotTpType), choices: ["地图传送", "尘歌壶道具"]),
            Flow(nameof(Dragon.SecretTreasureObjects), note: "空数组表示不购买。首项是购买日期，其余是商品名称。")
        ]
    };

    internal static bool Supports(string entry) => Fields.ContainsKey(entry);

    internal static JObject? Schema(string entry) => Fields.TryGetValue(entry, out var fields)
        ? new JObject(fields.Select(field => new JProperty(field.Key, field.Schema()))) : null;

    internal static JObject Read(string entry, OfflineBoardSettings settings) =>
        new(Fields[entry].Select(field => new JProperty(field.Key, field.Read(settings))));

    internal static JObject ValidateShape(AgentPlanStep step, JToken parameters)
    {
        if (step.DriverType != PlanService.Builtin || !Fields.ContainsKey(step.EntryRef))
            throw new PlanException("parameters_not_supported", $"步骤「{step.StepId}」不支持结构化参数。");
        return parameters as JObject ??
            throw new PlanException("invalid_step_parameters", $"步骤「{step.StepId}」的 parameters 必须为对象。");
    }

    internal static bool Apply(AgentPlanStep step, OfflineBoardSettings settings, JObject patch)
    {
        var fields = Fields[step.EntryRef];
        foreach (var property in patch.Properties())
        {
            if (!fields.Any(field => field.Key == property.Name))
                throw new PlanException("unknown_step_parameter", $"步骤「{step.StepId}」不支持参数「{property.Name}」。",
                    new { step.StepId, Parameter = property.Name });
        }

        var changes = new List<(Field Field, object Value)>();
        foreach (var field in fields)
        {
            if (patch[field.Key] is not { } value) continue;
            var previous = field.Read(settings);
            // A legacy value may be outside today's input constraints. Echoing it preserves the saved version.
            if (JToken.DeepEquals(value, previous)) continue;
            var validated = field.Validate(step.StepId, value);
            if (field.Name == nameof(Dragon.AutoBossStrategyName))
            {
                validated = Dragon.NormalizeBossStrategyRef((string)validated);
                if (JToken.DeepEquals(JToken.FromObject(validated), previous)) continue;
            }
            changes.Add((field, validated));
        }

        if (step.EntryRef == "auto_boss" &&
            !((bool?)patch["autoBossSpecifyRunCount"] ?? settings.OneDragon.AutoBossSpecifyRunCount))
        {
            foreach (var key in new[] { "autoBossUseTransientResin", "autoBossUseFragileResin" })
            {
                if (patch[key] is { Type: JTokenType.Boolean } supplied && (bool)supplied &&
                    changes.Any(change => change.Field.Key == key || change.Field.Key == "autoBossSpecifyRunCount"))
                    throw Invalid(step.StepId, key, "需先开启指定运行次数。");
            }
        }

        foreach (var (field, value) in changes)
            field.Property.SetValue(field.Section(settings), value);
        return changes.Count != 0;
    }

    private static Field Flow(string name, int minimum = 0, string[]? choices = null, string? note = null) =>
        new(typeof(Dragon), name, settings => settings.OneDragon, minimum, Choices: choices, Note: note);

    private static Field DomainSetting(string name, int maximum = int.MaxValue, string[]? choices = null) =>
        new(typeof(Domain), name, settings => settings.AutoDomainConfig, Maximum: maximum, Choices: choices);

    private static PlanException Invalid(string stepId, string key, string expectation) =>
        new("invalid_step_parameter", $"步骤「{stepId}」的参数「{key}」无效。{expectation}", new { StepId = stepId, Parameter = key });

    private sealed record Field(Type Owner, string Name, Func<OfflineBoardSettings, object> Section, int Minimum = 0,
        int Maximum = int.MaxValue, string[]? Choices = null, string? Note = null)
    {
        internal PropertyInfo Property { get; } = Owner.GetProperty(Name)!;
        internal string Key { get; } = char.ToLowerInvariant(Name[0]) + Name[1..];

        internal JToken Read(OfflineBoardSettings settings) =>
            Property.GetValue(Section(settings)) is { } value ? JToken.FromObject(value) : JValue.CreateNull();

        internal JObject Schema()
        {
            var type = Property.PropertyType;
            var schema = new JObject { ["type"] = type == typeof(int) ? "integer" :
                type == typeof(bool) ? "boolean" : type == typeof(string) ? "string" : "array" };
            if (type == typeof(int))
            {
                schema["minimum"] = Minimum;
                schema["maximum"] = Maximum;
            }
            if (Choices is not null) schema["enum"] = new JArray(Choices);
            if (type == typeof(List<string>))
            {
                schema["schedules"] = new JArray(PotSchedule);
                schema["items"] = new JObject { ["type"] = "string" };
                schema["shoppingItems"] = new JArray(PotItems);
            }
            if (Note is not null) schema["description"] = Note;
            return schema;
        }

        internal object Validate(string stepId, JToken value)
        {
            var type = Property.PropertyType;
            if (type == typeof(bool))
                return value.Type == JTokenType.Boolean ? (bool)value : throw Invalid(stepId, Key, "需要布尔值。");
            if (type == typeof(int))
            {
                if (value.Type == JTokenType.Integer &&
                    int.TryParse(value.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    && number >= Minimum && number <= Maximum) return number;
                throw Invalid(stepId, Key, $"需要 {Minimum} 至 {Maximum} 的整数。");
            }
            if (type == typeof(string))
            {
                if (value.Type == JTokenType.String && (string?)value is { } text &&
                    (Choices is null || Choices.Contains(text, StringComparer.Ordinal))) return text;
                throw Invalid(stepId, Key, Choices is null ? "需要字符串。" : $"允许值为 {string.Join("、", Choices.Select(item => $"「{item}」"))}。");
            }
            if (value is JArray array && array.All(item => item.Type == JTokenType.String))
            {
                var list = array.Values<string>().OfType<string>().ToList();
                var items = list.Skip(1).ToArray();
                if (list.Count == 0 || (PotSchedule.Contains(list[0], StringComparer.Ordinal) &&
                    items.All(item => PotItems.Contains(item, StringComparer.Ordinal)) &&
                    items.Distinct(StringComparer.Ordinal).Count() == items.Length))
                    return list;
            }
            throw Invalid(stepId, Key, "需要空数组，或包含有效购买日期和不重复商品的字符串数组。");
        }
    }
}
