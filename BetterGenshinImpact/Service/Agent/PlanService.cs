using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed class PlanException(string code, string message, object? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public object? Details { get; } = details;
}

public sealed partial class PlanService
{
    internal const string Builtin = "one_dragon_builtin";
    internal const string Group = "script_group";
    private static readonly AgentPlanEntry[] Builtins =
    [
        new(Builtin, "claim_mail", "领取邮件", false),
        new(Builtin, "craft_resin", "合成树脂", true),
        new(Builtin, "auto_domain", "自动秘境", true),
        new(Builtin, "auto_boss", "自动首领讨伐", true),
        new(Builtin, "auto_stygian_onslaught", "自动幽境危战", false),
        new(Builtin, "claim_daily_rewards", "领取每日奖励", true),
        new(Builtin, "claim_serenitea_pot_rewards", "领取尘歌壶奖励", true),
        new(Builtin, "auto_ley_line_outcrop", "自动地脉花", true)
    ];

    private readonly object _sync = new();
    private readonly string _user;
    private readonly IServerTimeProvider _clock;
    private string AccountsPath => Path.Combine(_user, "Plans", "accounts.json");
    public event Action<AgentAccountPlan>? Saved;
    internal event Action? AccountRegistered;

    public PlanService(IServerTimeProvider clock) : this(clock, Path.Combine(Global.StartUpPath, "User")) { }
    internal PlanService(IServerTimeProvider clock, string user) =>
        (_clock, _user) = (clock, Path.GetFullPath(user));
    internal TimeSpan ServerOffset => _clock.GetServerTimeOffset();

    internal static string Uid(string? value)
    {
        if (value is null || !Regex.IsMatch(value, @"\A[1-9][0-9]{8,9}\z"))
            throw new PlanException("invalid_uid", "请输入无前导零的 9 至 10 位 UID。");
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new PlanException("uid_unsupported", "当前版本支持的 UID 上限为 2147483647。");
        return value;
    }

    internal string Day(string? value)
    {
        if (value is null) return _clock.GetServerTimeNow().AddHours(-4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new PlanException("invalid_day", "日期格式应为 yyyy-MM-dd。");
        return value;
    }

    private static string AssetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Trim() != name || name.EndsWith('.') || Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase))
            throw new PlanException("invalid_asset_ref", $"无效资产名称「{name}」。");
        return name;
    }

    private string PlanPath(string uid, string day) => Path.Combine(_user, "Plans", Uid(uid), Day(day) + ".json");
    private string AssetPath(string folder, string name) => Path.Combine(_user, folder, AssetName(name) + ".json");
    private string[] Names(string folder) => Directory.Exists(Path.Combine(_user, folder))
        ? Directory.GetFiles(Path.Combine(_user, folder), "*.json").Select(p => Path.GetFileNameWithoutExtension(p))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray() : [];

    internal OneDragonFlowConfig? ReadTemplateForEditor(string? name) =>
        name is null ? null : ReadOptional<OneDragonFlowConfig>(AssetPath("OneDragon", name));

    private static byte[] ReadBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static string Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
    private static T? ReadOptional<T>(string path) where T : class
    {
        try
        {
            return JsonConvert.DeserializeObject<T>(Decode(ReadBytes(path))) ?? throw new InvalidDataException(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            throw new PlanException("invalid_plan_file", $"无法读取「{path}」：{ex.Message}");
        }
    }

    private SortedDictionary<string, PlanAccountRecord> Accounts()
    {
        var stored = ReadOptional<JObject>(AccountsPath);
        var accounts = stored?.ToObject<SortedDictionary<string, PlanAccountRecord>>() ?? new();
        if (stored?.Properties().Any(account => account.Value is JObject details &&
            (details.Property("password", StringComparison.OrdinalIgnoreCase) is not null ||
             details.Property("login", StringComparison.OrdinalIgnoreCase) is not null)) == true)
        {
            AgentRunService.WriteJsonAtomically(AccountsPath, accounts);
        }
        return accounts;
    }

    private bool RegisterAccountNoLock(string uid, string? note)
    {
        Uid(uid);
        var accounts = Accounts();
        if (accounts.TryGetValue(uid, out var old) && (note is null || old.Note == note)) return false;
        accounts[uid] = new PlanAccountRecord { Note = note };
        AgentRunService.WriteJsonAtomically(AccountsPath, accounts);
        return true;
    }

    internal void Register(string uid, string? note = null)
    {
        bool registered;
        lock (_sync) registered = RegisterAccountNoLock(uid, note);
        if (registered) AccountRegistered?.Invoke();
    }

    internal (string Uid, string? Note)[] AccountRoster()
    {
        lock (_sync) return Accounts().Select(entry => (entry.Key, entry.Value.Note)).ToArray();
    }

    internal PlanAccountRecord? GetAccount(string uid)
    {
        lock (_sync) return Accounts().TryGetValue(Uid(uid), out var record) ? record : null;
    }

    internal bool Unregister(string uid)
    {
        lock (_sync)
        {
            var key = Uid(uid);
            var accounts = Accounts();
            if (!accounts.Remove(key)) return false;
            AgentRunService.WriteJsonAtomically(AccountsPath, accounts);
        }
        AccountRegistered?.Invoke();
        return true;
    }

    internal AgentPlanCatalog Catalog()
    {
        lock (_sync) return new(Accounts().Keys.ToArray(), Names("OneDragon"),
            Builtins.Concat(Names("ScriptGroup").Where(IsPlanScriptGroup).Select(n => new AgentPlanEntry(Group, n, n, false))).ToArray());
    }

    internal AgentAccountPlan? Get(string uid, string? day)
    {
        lock (_sync)
        {
            var date = Day(day);
            var plan = ReadOptional<AgentAccountPlan>(PlanPath(uid, date));
            if (plan is null) return null;
            if (plan.Uid != uid || plan.Day != date || plan.Steps is null || plan.PlanRevision < 1)
                throw new PlanException("invalid_plan_file", $"计划文件与「{uid}/{date}」不匹配。");

            for (var index = 0; index < plan.Steps.Length; index++)
            {
                var step = plan.Steps[index];
                if (step is not null)
                {
                    plan.Steps[index] = step with
                    {
                        ParameterSource = DescribeStepParameterSource(
                            step.DriverType, step.EntryRef, plan.TemplateName, step.OfflineSettingsJson)
                    };
                }
            }
            return plan;
        }
    }

    internal static string DescribeStepParameterSource(
        string driver, string entry, string? template, string? offlineSettingsJson)
    {
        if (offlineSettingsJson is not null && driver == Builtin)
        {
            try
            {
                var summary = OfflineBoardSettings.Parse(offlineSettingsJson).Summary(entry);
                return string.IsNullOrWhiteSpace(summary) ? "计划保存的任务设置" : $"计划保存的任务设置（{summary}）";
            }
            catch (Exception ex) when (ex is PlanException or JsonException)
            {
                return "计划保存的任务设置";
            }
        }

        return Source(driver, entry, template);
    }

    internal static string Source(string driver, string entry, string? template)
    {
        if (driver == Group) return $"配置组：{entry}。提交时固定配置组、JS 清单和主入口。依赖与资源在执行时读取。";
        var item = Builtins.FirstOrDefault(x => x.EntryRef == entry)
            ?? throw new PlanException("unknown_entry", $"未知内置入口「{entry}」。");
        return item.RequiresTemplate ? $"任务配置：{template ?? "待选择"}。" : "原生任务及其独立配置";
    }

    internal static void CheckRevision(AgentAccountPlan? plan, long expected)
    {
        if ((plan?.PlanRevision ?? 0) != expected)
            throw new PlanException("plan_revision_conflict", "计划已更新，请刷新核对。",
                new { currentPlan = plan, currentPlanRevision = plan?.PlanRevision ?? 0 });
    }

    internal AgentAccountPlan Save(string uid, string? day, long expected, AgentPlanStep[] steps, string updatedBy,
        string? template = null, string? offlineConfigurationId = null, string? offlineNextStepId = null,
        string? accountNote = null, bool preserveBoardSettings = false, AllConfig? defaults = null)
    {
        AgentAccountPlan saved;
        bool registered;
        bool changed;
        lock (_sync)
        {
            var date = Day(day);
            var old = Get(uid, date);
            CheckRevision(old, expected);
            // null = keep previous; "" = clear; non-empty = bind after AssetName validation.
            if (template is null) template = old?.TemplateName;
            else if (template.Length == 0) template = null;
            else AssetName(template);
            var configurationId = preserveBoardSettings ? old?.OfflineConfigurationId : offlineConfigurationId;
            var previousSteps = preserveBoardSettings ? old?.Steps.ToDictionary(step => step.StepId, StringComparer.Ordinal) : null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var synthesized = new List<AgentPlanStep>();
            steps = steps.Select(s =>
            {
                if (s is null || string.IsNullOrWhiteSpace(s.StepId) || !ids.Add(s.StepId) ||
                    string.IsNullOrWhiteSpace(s.DisplayName) || s.DriverType is not (Builtin or Group))
                    throw new PlanException("invalid_step", $"无效或重复的步骤「{s?.StepId}」。");
                AssetName(s.EntryRef);
                if (previousSteps?.TryGetValue(s.StepId, out var previous) == true &&
                    previous.DriverType == s.DriverType && previous.EntryRef == s.EntryRef)
                {
                    s = s with { OfflineSettingsJson = previous.OfflineSettingsJson };
                }
                else if (preserveBoardSettings && s.OfflineSettingsJson is null &&
                         s.DriverType == Builtin && OfflineBoardSettings.HasEditor(s.EntryRef))
                {
                    var initialJson = SynthesizeInitialStepSettingsNoLock(
                        uid, s.EntryRef, old, synthesized, configurationId, template, defaults);
                    if (initialJson is not null)
                        s = s with { OfflineSettingsJson = initialJson };
                }

                var updated = s with
                {
                    ParameterSource = DescribeStepParameterSource(s.DriverType, s.EntryRef, template, s.OfflineSettingsJson)
                };
                synthesized.Add(updated);
                return updated;
            }).ToArray();
            var nextStepId = ValidOfflineStart(steps, preserveBoardSettings ? old?.OfflineNextStepId : offlineNextStepId);
            changed = old is null || old.TemplateName != template || old.OfflineConfigurationId != configurationId ||
                old.OfflineNextStepId != nextStepId || !steps.SequenceEqual(old.Steps);
            registered = RegisterAccountNoLock(uid, accountNote);
            if (changed)
            {
                saved = new(uid, date, checked(expected + 1), template, DateTimeOffset.UtcNow, updatedBy, steps)
                {
                    OfflineConfigurationId = configurationId,
                    OfflineNextStepId = nextStepId
                };
                AgentRunService.WriteJsonAtomically(PlanPath(uid, date), saved);
            }
            else
            {
                saved = old!;
            }
        }
        if (registered) AccountRegistered?.Invoke();
        if (changed) Saved?.Invoke(saved);
        return saved;
    }

    private string? SynthesizeInitialStepSettingsNoLock(
        string uid,
        string entryRef,
        AgentAccountPlan? previousPlan,
        IReadOnlyList<AgentPlanStep> pendingSteps,
        string? configurationId,
        string? templateName,
        AllConfig? defaults)
    {
        var sameEntryJson = pendingSteps.FirstOrDefault(x => x.DriverType == Builtin && x.EntryRef == entryRef && x.OfflineSettingsJson is not null)?.OfflineSettingsJson
            ?? previousPlan?.Steps.FirstOrDefault(x => x.DriverType == Builtin && x.EntryRef == entryRef && x.OfflineSettingsJson is not null)?.OfflineSettingsJson;
        if (sameEntryJson is null && configurationId is not null)
        {
            sameEntryJson = ReadOptional<OfflineBoardConfiguration[]>(OfflineConfigurationsPath(uid))
                ?.FirstOrDefault(c => c.Id == configurationId)
                ?.Steps.FirstOrDefault(x => x.DriverType == Builtin && x.EntryRef == entryRef && x.OfflineSettingsJson is not null)
                ?.OfflineSettingsJson;
        }

        if (sameEntryJson is not null)
        {
            var cloned = OfflineBoardSettings.Parse(sameEntryJson);
            cloned.OneDragon.AutoBossCompletedRunCount = 0;
            return cloned.Serialize();
        }

        OneDragonFlowConfig? legacyConfig = null;
        if (templateName is not null)
        {
            legacyConfig = ReadTemplateForEditor(templateName);
            if (legacyConfig is null) return null;
            legacyConfig.TaskDefinitions = new();
            legacyConfig.TaskEnabledList = new();
            legacyConfig.TaskOrder = [];
            legacyConfig.NextTaskId = string.Empty;
            legacyConfig.AutoBossCompletedRunCount = 0;
        }

        return new OfflineBoardSettings
        {
            OneDragon = legacyConfig ?? new(),
            AutoDomainConfig = defaults?.AutoDomainConfig ?? new(),
            AutoArtifactSalvageConfig = defaults?.AutoArtifactSalvageConfig ?? new()
        }.Serialize();
    }

    internal AgentImportResult Import(string uid, string? day, string template, long expected, AllConfig? defaults = null)
    {
        var date = Day(day);
        CheckRevision(Get(uid, date), expected);
        var path = AssetPath("OneDragon", template);
        if (!File.Exists(path)) throw new PlanException("template_not_found", $"找不到模板「{template}」。");
        var json = Decode(ReadBytes(path));
        try
        {
            var root = JObject.Parse(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            JToken? Field(string key) => root.GetValue(key, StringComparison.OrdinalIgnoreCase);
            var enabled = Field("TaskEnabledList") as JObject ?? throw InvalidTemplate("TaskEnabledList");
            var definitions = Field("TaskDefinitions");
            var order = Field("TaskOrder");
            if (definitions?.Type is not (null or JTokenType.Null or JTokenType.Object)) throw InvalidTemplate("TaskDefinitions");
            if (order?.Type is not (null or JTokenType.Null or JTokenType.Array)) throw InvalidTemplate("TaskOrder");
            var keys = enabled.Properties().Select(p => p.Name).ToArray();
            var ordered = order is JArray { Count: > 0 } list ? list.Select(k =>
                k.Type == JTokenType.String ? (string)k! : throw InvalidTemplate(k.ToString())).ToArray() : keys;
            var seen = new HashSet<string>();
            var steps = new List<AgentPlanStep>();
            foreach (var key in ordered)
            {
                if (!seen.Add(key) || enabled[key]?.Type != JTokenType.Boolean) throw InvalidTemplate(key);
                var name = definitions is JObject { Count: > 0 } defs ?
                    (defs[key]?.Type == JTokenType.String ? (string?)defs[key] : null) : key;
                if (string.IsNullOrWhiteSpace(name)) throw InvalidTemplate(key);
                var entry = Builtins.FirstOrDefault(b => b.DisplayName == name);
                try { AssetName(name); }
                catch (PlanException) { throw InvalidTemplate(key); }
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template + "\0" + key)));
                steps.Add(new("step_" + id[..24], entry?.DriverType ?? Group, entry?.EntryRef ?? name, name, (bool)enabled[key]!));
            }
            var extra = keys.Concat((definitions as JObject)?.Properties().Select(p => p.Name) ?? []).FirstOrDefault(k => !seen.Contains(k));
            if (extra != null) throw InvalidTemplate(extra);
            var next = Field("NextTaskId");
            if (next?.Type is not (null or JTokenType.Null or JTokenType.String)) throw InvalidTemplate("NextTaskId");
            var source = root.ToObject<OneDragonFlowConfig>() ?? throw InvalidTemplate(template);
            source.TaskDefinitions = new();
            source.TaskEnabledList = new();
            source.TaskOrder = [];
            source.NextTaskId = string.Empty;
            source.AutoBossCompletedRunCount = 0;
            var snapshot = new OfflineBoardSettings
            {
                OneDragon = source,
                AutoDomainConfig = defaults?.AutoDomainConfig ?? new(),
                AutoArtifactSalvageConfig = defaults?.AutoArtifactSalvageConfig ?? new()
            }.Serialize();
            steps = steps.Select(step => step.DriverType == Builtin && OfflineBoardSettings.HasEditor(step.EntryRef)
                ? step with { OfflineSettingsJson = snapshot } : step).ToList();
            var plan = Save(uid, date, expected, steps.ToArray(), "template_import", template);
            return new(plan, string.IsNullOrEmpty((string?)next) ? [] : ["template_resume_ignored"]);
        }
        catch (JsonException ex) { throw InvalidTemplate(ex.Message); }
    }

    private static PlanException InvalidTemplate(string key) => new("invalid_plan_template", $"模板无法还原步骤「{key}」。");
}

/// <summary>看板账号名册条目。旧版 accounts.json 仅存备注字符串，读取时兼容。</summary>
[JsonConverter(typeof(PlanAccountRecordJsonConverter))]
internal sealed class PlanAccountRecord
{
    [JsonProperty("note")] public string? Note { get; set; }

}

internal sealed class PlanAccountRecordJsonConverter : JsonConverter<PlanAccountRecord>
{
    public override PlanAccountRecord? ReadJson(JsonReader reader, Type objectType, PlanAccountRecord? existingValue, bool hasExistingValue, JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null) return new PlanAccountRecord();
        if (reader.TokenType == JsonToken.String)
            return new PlanAccountRecord { Note = reader.Value as string };

        var obj = JObject.Load(reader);
        return new PlanAccountRecord
        {
            Note = (string?)obj["note"] ?? (string?)obj["Note"]
        };
    }

    public override void WriteJson(JsonWriter writer, PlanAccountRecord? value, JsonSerializer serializer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("note");
        writer.WriteValue(value?.Note);
        writer.WriteEndObject();
    }
}
