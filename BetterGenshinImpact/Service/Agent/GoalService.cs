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
internal sealed record CharacterTrainingTarget(int? Level, int? NormalAttack, int? ElementalSkill, int? ElementalBurst)
{
    internal bool HasTarget => Level.HasValue || NormalAttack.HasValue || ElementalSkill.HasValue || ElementalBurst.HasValue;
}
internal sealed record CharacterGoal(string Id, string Name, string? Progress, bool Archived, MaterialGoalGroup[] Groups,
    CharacterTrainingTarget? TrainingTarget = null, bool? NeedsMaterialReview = null);
internal sealed record AccountGoals(string Uid, long GoalRevision, ReserveGoal[] Reserves, CharacterGoal[] Characters);
internal sealed record MaterialBalance(string Name, long Target, string State, int? Count, long? Missing);
internal sealed record CharacterGoalBalance(string Id, MaterialBalance[] Materials);
internal sealed record GoalView(AccountGoals Goals, string? ScannedAt, string? SourceHash, MaterialBalance[] ReserveBalances,
    CharacterGoalBalance[] CharacterBalances)
{
    internal InventorySnapshot? Inventory { get; init; }
}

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

    internal GoalView Get(string? uid, bool includePendingInventory = false)
    {
        var goals = GetSaved(uid);
        var snapshot = LoadInventory(goals.Uid);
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
            goals.Characters.Select(card =>
            {
                if (card.NeedsMaterialReview == true && !includePendingInventory)
                    return new CharacterGoalBalance(card.Id, []);
                var rows = card.Groups.SelectMany(group => group.Materials).Select(material =>
                {
                    var balance = Balance(material.Name, material.Required);
                    return card.NeedsMaterialReview == true ? balance with { Missing = null } : balance;
                }).ToArray();
                return new CharacterGoalBalance(card.Id, rows);
            }).ToArray()) { Inventory = snapshot };
    }

    internal InventorySnapshot? LoadInventory(string uid) => _inventory.Load(uid);

    internal AccountGoals GetSaved(string? uid)
    {
        var normalized = PlanService.Uid(uid);
        lock (Gate) return Read(normalized);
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
            var previous = current.Characters.ToDictionary(card => card.Id, StringComparer.Ordinal);
            var merged = normalizedCharacters.Select(card =>
            {
                previous.TryGetValue(card.Id, out var old);
                var target = card.TrainingTarget ?? old?.TrainingTarget;
                var hasMaterials = card.Groups.Any(group => group.Materials.Length > 0);
                if (!hasMaterials && target is null)
                    throw Invalid("角色目标至少需要一个等级或天赋目标，或一项材料。");
                var targetChanged = old is not null && (old.TrainingTarget != target || old.Name != card.Name);
                var review = card.NeedsMaterialReview ?? (targetChanged ? true : old?.NeedsMaterialReview) ??
                    (hasMaterials ? null : true);
                return card with { TrainingTarget = target, NeedsMaterialReview = review };
            }).ToArray();
            var updated = new AccountGoals(normalized, checked(current.GoalRevision + 1), normalizedReserves, merged);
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
        if (character.TrainingTarget is { } target &&
            (!target.HasTarget || target.Level is <= 0 || target.NormalAttack is <= 0 ||
             target.ElementalSkill is <= 0 || target.ElementalBurst is <= 0))
            throw Invalid("请填写至少一个目标等级，等级与天赋须为正整数。");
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
