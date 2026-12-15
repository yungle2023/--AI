using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record CharacterFact(string Key, string Value, string Source, DateTimeOffset ImportedAt);
internal sealed record CharacterProfile(string Name, CharacterFact[] Facts, string? CharacterId = null)
{
    internal string Key => CharacterId ?? "name:" + Name;
    internal CharacterProfile Identified() => CharacterId != null ? this : this with { CharacterId = CharacterCatalog.IdFor(Name) };
}
internal sealed record CharacterDraft(string Source, string? SourceUid, int? ReportedCount, CharacterProfile[] Characters);
internal sealed record TrainingSelection(string[] Intent, string[] Priority)
{
    internal static readonly TrainingSelection Empty = new([], []);

    internal bool Valid() => Intent != null && Priority != null &&
        Intent.All(id => id == CharacterCatalog.Traveler || CharacterCatalog.Find(id) != null) &&
        Intent.Distinct().Count() == Intent.Length && Priority.Distinct().Count() == Priority.Length &&
        Priority.All(id => Intent.Contains(id));
}

internal sealed record CharacterFile(int Schema, string Uid, long Revision, CharacterProfile[] Characters,
    CharacterDraft? Pending, int? LastReportedCount = null, TrainingSelection? Training = null);

/// <summary>每个账号只有一份待审稿。AI 仅可送审，合并与丢弃由管理中心操作。</summary>
internal sealed class CharacterArchive(PlanService plans)
{
    private static readonly object Gate = new();
    private readonly ManagementRoster _roster = new(plans);
    internal static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["level"] = "等级", ["element"] = "元素", ["constellation"] = "命座",
        ["normal"] = "普攻", ["skill"] = "战技", ["burst"] = "爆发",
        ["weapon"] = "装备", ["weaponLevel"] = "装备等级", ["refinement"] = "精炼",
        ["artifacts"] = "圣遗物", ["rating"] = "来源评级", ["stats"] = "面板属性"
    };

    private static PlanException Bad(string message) => new("invalid_characters", message);

    private string FilePath(string uid) => Path.Combine(plans.UserRoot, "ManagementCenter", "Characters", PlanService.Uid(uid) + ".json");

    internal string[] Accounts() => _roster.Read().Entries.Where(x => !x.Removed).Select(x => x.Uid).ToArray();

    internal CharacterFile Read(string uid)
    {
        lock (Gate)
        {
            var path = FilePath(uid);
            if (!Accounts().Contains(uid)) throw Bad("请先在管理中心添加或恢复该账号。");
            if (!File.Exists(path)) return new(1, uid, 0, [], null);
            var doc = JsonConvert.DeserializeObject<CharacterFile>(File.ReadAllText(path));
            if (doc is not { Schema: 1, Revision: > 0 } || doc.Uid != uid || !Valid(doc.Characters) ||
                doc.Training?.Valid() == false || doc.LastReportedCount is < 1 or > 300 ||
                doc.Pending is { } p && (p.SourceUid != null && p.SourceUid != uid || !Text(p.Source, 24) ||
                    !Valid(p.Characters) || p.Characters.Length == 0 || p.ReportedCount is < 1 or > 300 ||
                    p.Characters.Any(c => c.Facts.Any(f => f.Source != p.Source))))
                throw new InvalidDataException("角色档案损坏或版本不支持。");
            // 旧档案和旧待审稿仅在内存补齐 ID，玩家下一次保存时才落盘。
            return doc with
            {
                Characters = doc.Characters.Select(c => c.Identified()).ToArray(),
                Pending = doc.Pending is { } draft ? draft with
                    { Characters = draft.Characters.Select(c => c.Identified()).ToArray() } : null
            };
        }
    }

    private static bool Valid(CharacterProfile[]? rows) => rows is { Length: <= 300 } &&
        rows.All(c => c != null && Text(c.Name, 32) && CharacterCatalog.Matches(c.Name, c.CharacterId) &&
            c.Facts is { Length: > 0 } &&
            c.Facts.All(f => f != null && Text(f.Source, 24) && f.ImportedAt != default && Text(f.Key, 32)
                && Text(f.Value, 160) && ValidValue(f.Key, f.Value)) &&
            c.Facts.DistinctBy(f => f.Key).Count() == c.Facts.Length) &&
        rows.DistinctBy(c => c.Name).Count() == rows.Length;

    private static bool Text(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max &&
        s.Trim() == s && !s.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format);

    private static bool Numeric(string key) => key is "level" or "constellation" or "normal" or "skill" or "burst" or "weaponLevel" or "refinement";

    private static bool ValidValue(string key, string value)
    {
        if (!Labels.ContainsKey(key)) return false;
        if (key == "element") return value is "风" or "岩" or "雷" or "草" or "水" or "火" or "冰";
        if (!Numeric(key)) return Text(value, key == "stats" ? 160 : 60);
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
        return key switch
        {
            "level" => n is >= 1 and <= 100,
            "weaponLevel" => n is >= 1 and <= 90,
            "refinement" => n is >= 1 and <= 5,
            "constellation" => n is >= 0 and <= 6,
            _ => n is >= 1 and <= 15
        };
    }

    internal static CharacterDraft Parse(string uid, string json)
    {
        if (json.Length > 256000) throw Bad("资料过大，请分批导入。");
        JObject input;
        try
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, MaxDepth = 6 };
            input = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read()) throw Bad("一次只接受一份资料。");
        }
        catch (JsonException) { throw Bad("请检查 JSON 结构和重复字段。"); }
        if (input.Properties().Any(p => p.Name is not ("source" or "sourceUid" or "reportedCount" or "characters"))
            || input["source"]?.Type != JTokenType.String || !Text((string?)input["source"], 24)
            || input["characters"] is not JArray { Count: > 0 and <= 300 } rows)
            throw Bad("需要来源和 1 至 300 条角色资料，请检查字段。");
        var source = (string)input["source"]!;
        if (input["sourceUid"] is { Type: not JTokenType.Null } sourceId &&
            (sourceId.Type != JTokenType.String || (string?)sourceId != uid)) throw Bad("截图 UID 与当前账号不同，请核对账号。");
        int? reported = null;
        if (input["reportedCount"] is { Type: not JTokenType.Null } count)
        {
            if (count.Type != JTokenType.Integer || !int.TryParse(count.ToString(), out var n) || n < 1 || n > 300)
                throw Bad("来源标注总数必须为 1 至 300。");
            reported = n;
        }
        var result = new List<CharacterProfile>();
        var now = DateTimeOffset.Now;
        foreach (var item in rows)
        {
            if (item is not JObject row || row["name"]?.Type != JTokenType.String || !Text((string?)row["name"], 32))
                throw Bad("每行需要有效的角色名。");
            var name = (string)row["name"]!;
            if (result.Any(c => c.Name == name)) throw Bad($"同一批中有重复角色「{name}」。");
            var id = CharacterCatalog.IdFor(name);
            if (row["characterId"] is { Type: not JTokenType.Null } supplied &&
                (supplied.Type != JTokenType.String || (string?)supplied != id))
                throw Bad($"「{name}」与角色 ID 不一致，请核对图鉴。");
            var facts = new List<CharacterFact>();
            foreach (var field in row.Properties().Where(x => x.Name is not ("name" or "characterId")))
            {
                if (!Labels.ContainsKey(field.Name)) throw Bad($"「{name}」存在不支持的字段。");
                if (field.Value.Type == JTokenType.Null) continue;
                var value = field.Value.ToString();
                if (field.Value.Type != (Numeric(field.Name) ? JTokenType.Integer : JTokenType.String)
                    || !ValidValue(field.Name, value)) throw Bad($"「{name}」的{Labels[field.Name]}格式或范围有误。");
                facts.Add(new(field.Name, value, source, now));
            }
            if (facts.Count == 0) throw Bad($"「{name}」没有可用资料。");
            if (CharacterCatalog.Find(id)?.Element is string element &&
                facts.Any(f => f.Key == "element" && f.Value != element))
                throw Bad($"「{name}」与图鉴元素不一致，请核对识别结果。");
            result.Add(new(name, facts.ToArray(), id));
        }
        return new(source, (string?)input["sourceUid"], reported, result.ToArray());
    }

    private CharacterFile Change(string uid, long revision, Func<CharacterFile, CharacterFile> change)
    {
        lock (Gate)
        {
            var old = Read(uid);
            if (old.Revision != revision) throw new PlanException("character_revision_conflict", "角色资料已变化，请刷新。");
            var next = change(old) with { Revision = checked(revision + 1) };
            AgentRunService.WriteJsonAtomically(FilePath(uid), next);
            return next;
        }
    }

    // 意向和优先顺序只存 ID。目标数值仍由目标服务提供，未收录的角色也可以提前规划。
    internal CharacterFile SetTraining(string uid, long revision, string id, string action) => Change(uid, revision, old =>
    {
        if (CharacterCatalog.Find(id) == null &&
            !(id == CharacterCatalog.Traveler && old.Characters.Any(c => c.CharacterId == id)))
            throw Bad("请先匹配公共角色库。");
        var selection = old.Training ?? TrainingSelection.Empty;
        var intent = selection.Intent.ToList();
        var priority = selection.Priority.ToList();
        var index = priority.IndexOf(id);
        switch (action)
        {
            case "add" when !intent.Contains(id):
                intent.Add(id);
                break;
            case "forget" when index < 0 && intent.Contains(id):
                intent.Remove(id);
                break;
            case "focus" when index < 0:
                if (!intent.Contains(id)) intent.Add(id);
                priority.Add(id);
                break;
            case "defer" when index >= 0:
                priority.RemoveAt(index);
                break;
            case "up" when index > 0:
            case "down" when index >= 0 && index + 1 < priority.Count:
                var to = index + (action == "up" ? -1 : 1);
                (priority[index], priority[to]) = (priority[to], priority[index]);
                break;
            default:
                throw Bad("当前无法调整该角色，请刷新后重试。");
        }
        return old with { Training = new(intent.ToArray(), priority.ToArray()) };
    });

    internal CharacterFile Stage(string uid, long revision, string json) => Change(uid, revision, old =>
    {
        if (old.Pending != null) throw Bad("请先处理现有待核对资料。");
        var draft = Parse(uid, json);
        if (old.Characters.Concat(draft.Characters).DistinctBy(c => c.Key).Count() > 300)
            throw Bad("合并后超出角色数量限制。");
        return old with { Pending = draft };
    });

    internal CharacterFile Discard(string uid, long revision) => Change(uid, revision, old => old.Pending == null
        ? throw Bad("没有待核对的资料。") : old with { Pending = null });

    internal CharacterFile Confirm(string uid, long revision, string confirmedUid,
        IReadOnlySet<(string Name, string Key)> replacements, IReadOnlySet<string>? skipped = null) => Change(uid, revision, old =>
    {
        var draft = old.Pending ?? throw Bad("没有待核对的资料。");
        if (draft.SourceUid == null && confirmedUid != uid) throw Bad("请核实来源并输入当前账号的完整 UID。");
        if (draft.Characters.All(c => skipped?.Contains(c.Name) == true)) throw Bad("请至少选中一个角色。");
        var profiles = old.Characters.ToDictionary(c => c.Key);
        foreach (var row in draft.Characters)
        {
            if (skipped?.Contains(row.Name) == true) continue;
            var facts = profiles.GetValueOrDefault(row.Key)?.Facts.ToDictionary(f => f.Key) ?? new();
            if (facts.TryGetValue("element", out var element) &&
                row.Facts.Any(f => f.Key == "element" && f.Value != element.Value))
                throw Bad($"「{row.Name}」元素不同，请取消勾选该行并单独核对。");
            foreach (var f in row.Facts)
            {
                if (!facts.TryGetValue(f.Key, out var prior) || prior.Value != f.Value && replacements.Contains((row.Name, f.Key)))
                    facts[f.Key] = f;
            }
            profiles[row.Key] = row with { Facts = facts.Values.ToArray() };
        }
        return old with { Pending = null, Characters = profiles.Values.ToArray(),
            LastReportedCount = draft.ReportedCount ?? old.LastReportedCount };
    });
}
