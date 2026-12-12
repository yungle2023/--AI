using System;
using System.Globalization;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Service.Agent;

internal sealed record ReserveGoal(string Name, long Target);
internal sealed record MaterialGoal(string Name, long Required, string? Note = null, string? NoteScannedAt = null,
    string? ActionKind = null, string? LinkedEntryRef = null, string? LinkedStepId = null);
internal sealed record MaterialGoalGroup(string Name, MaterialGoal[] Materials);
internal sealed record CharacterGoal(string Id, string Name, string? Progress, bool Archived, MaterialGoalGroup[] Groups);
internal sealed record AccountGoals(string Uid, long GoalRevision, ReserveGoal[] Reserves, CharacterGoal[] Characters);
internal sealed record MaterialBalance(string Name, long Target, string State, int? Count, long? Missing);
internal sealed record CharacterGoalBalance(string Id, MaterialBalance[] Materials);
internal sealed record GoalView(AccountGoals Goals, string? ScannedAt, string? SourceHash, MaterialBalance[] ReserveBalances,
    CharacterGoalBalance[] CharacterBalances);

internal sealed class GoalService
{
    private static readonly object Gate = new();
    private readonly string _userRoot;
    private readonly InventoryStore _inventory;

    internal GoalService(string? userRoot = null)
    {
        _userRoot = userRoot ?? Global.Absolute("User");
        _inventory = new InventoryStore(_userRoot);
    }

    internal GoalView Get(string? uid)
    {
        var normalized = PlanService.Uid(uid);
        AccountGoals goals;
        lock (Gate) goals = Read(normalized);
        var snapshot = _inventory.Load(normalized);
        var items = snapshot?.Items.ToLookup(i => i.Name, StringComparer.Ordinal);

        MaterialBalance Balance(string name, long target)
        {
            var item = items?[name].FirstOrDefault();
            var count = item?.State == InventoryItemState.Unknown ? null : item?.Count;
            return new(name, target,
                item?.State switch
                {
                    InventoryItemState.Confirmed => "confirmed",
                    InventoryItemState.ConfirmedAbsent => "confirmed_absent",
                    _ => "unknown"
                }, count, count is null ? null : Math.Max(0, target - count.Value));
        }

        return new(goals, snapshot?.ScannedAt, snapshot?.SourceHash, goals.Reserves.Select(r => Balance(r.Name, r.Target)).ToArray(),
            goals.Characters.Select(c => new CharacterGoalBalance(c.Id,
                c.Groups.SelectMany(g => g.Materials).Select(m => Balance(m.Name, m.Required)).ToArray())).ToArray());
    }

    internal AccountGoals Save(string? uid, long expectedGoalRevision, ReserveGoal[] reserves, CharacterGoal[] characters)
    {
        var normalized = PlanService.Uid(uid);
        var normalizedReserves = reserves.Select(r =>
            r is null ? throw Invalid("储备项不能为空。") : r with { Name = Label(r.Name) }).ToArray();
        var normalizedCharacters = characters.Select(NormalizeCharacter).ToArray();
        CheckUnique(normalizedReserves.Select(r => r.Name).ToArray(), "储备名称");
        CheckUnique(normalizedCharacters.Select(c => c.Id).ToArray(), "角色卡 ID");
        if (normalizedReserves.Any(r => r.Target < 0)) throw Invalid("储备目标必须为非负整数。");

        lock (Gate)
        {
            var current = Read(normalized);
            if (current.GoalRevision != expectedGoalRevision)
                throw new PlanException("goal_revision_conflict", "目标已更新，请重新读取后再保存。",
                    new { currentGoalRevision = current.GoalRevision });
            var updated = new AccountGoals(normalized, checked(current.GoalRevision + 1), normalizedReserves, normalizedCharacters);
            AgentRunService.WriteJsonAtomically(PathFor(normalized), updated);
            return updated;
        }
    }

    private AccountGoals Read(string uid)
    {
        var path = PathFor(uid);
        if (!File.Exists(path)) return new(uid, 0, [], []);
        var document = JsonConvert.DeserializeObject<AccountGoals>(File.ReadAllText(path));
        if (document is null || document.Uid != uid || document.GoalRevision < 1 ||
            document.Reserves is null || document.Characters is null)
            throw new PlanException("invalid_goals_file", "目标文件无效。");
        return document;
    }

    private string PathFor(string uid) => Path.Combine(_userRoot, "Goals", uid + ".json");

    private static CharacterGoal NormalizeCharacter(CharacterGoal character)
    {
        if (character?.Groups is null) throw Invalid("角色卡必须包含材料分组数组。");
        var groups = character.Groups.Select(g =>
        {
            if (g?.Materials is null) throw Invalid("材料分组必须包含材料数组。");
            return g with { Name = Label(g.Name), Materials = g.Materials.Select(NormalizeMaterial).ToArray() };
        }).ToArray();
        if (groups.All(group => group.Materials.Length == 0))
            throw Invalid("角色目标至少需要一项材料。");
        CheckUnique(groups.Select(g => g.Name).ToArray(), "分组名称");
        CheckUnique(groups.SelectMany(g => g.Materials).Select(m => m.Name).ToArray(), "卡内材料名称");
        return character with { Id = Label(character.Id), Name = Label(character.Name), Groups = groups };
    }

    private static MaterialGoal NormalizeMaterial(MaterialGoal material)
    {
        if (material is null || material.Required < 0) throw Invalid("材料需求必须为非负整数。");
        if (material.ActionKind is not (null or "plan" or "manual")) throw Invalid("actionKind 必须为 plan 或 manual。");
        if (material.NoteScannedAt is { } time && !DateTime.TryParseExact(time,
                BackpackScannerReportParser.TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw Invalid("noteScannedAt 必须使用库存快照的扫描时间格式。");
        return material with { Name = Label(material.Name) };
    }

    private static string Label(string? value) => string.IsNullOrWhiteSpace(value)
        ? throw Invalid("目标名称和 ID 不能为空。") : value.Trim();

    private static void CheckUnique(string[] items, string label)
    {
        if (items.Distinct(StringComparer.Ordinal).Count() != items.Length) throw Invalid($"{label}不能重复。");
    }

    private static PlanException Invalid(string message) => new("invalid_goals", message);
}
