using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class TargetBoardViewModel
{
    private const string AllGoalAccounts = "all";
    private const string CrownOfInsight = "智识之冕";
    private static readonly (string Name, (string Item, string? Label)[] Items)[] CommonReserveCards =
    [
        ("摩拉", [("摩拉", null)]),
        ("大英雄的经验", [("大英雄的经验", null)]),
        ("精锻用魔矿", [("精锻用魔矿", null)]),
        ("圣遗物经验", [("祝圣精华", "大瓶 · 祝圣精华"), ("祝圣油膏", "小瓶 · 祝圣油膏")])
    ];
    private static readonly HashSet<string> EditableReserveNames =
        CommonReserveCards.SelectMany(card => card.Items.Select(item => item.Item)).ToHashSet(StringComparer.Ordinal);
    private readonly GoalService _goals;
    private AccountGoals? _draftBase;
    private string? _editingCardId;
    private string? _inventoryRunId;
    private bool _updatingGoalFilters;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingOneGoalAccount), nameof(ShowingAllGoalAccounts))]
    private string? _goalFilter = AllGoalAccounts;
    [ObservableProperty] private GoalAccountFilter[] _goalFilters = [];
    [ObservableProperty] private string _inventorySummary = "";
    [ObservableProperty] private GoalAccountSection[] _goalAccounts = [];
    [ObservableProperty] private GoalWeekAccount[] _weekAccounts = [];
    [ObservableProperty] private GoalReserveDraftCard[] _reserveDraft = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectGoalAccount))]
    private bool _editingGoals;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditingReserveGoal))]
    private bool _editingCharacterGoal;
    [ObservableProperty] private string _characterName = "";
    [ObservableProperty] private string _targetLevel = "";
    [ObservableProperty] private string _targetNormalAttack = "";
    [ObservableProperty] private string _targetElementalSkill = "";
    [ObservableProperty] private string _targetElementalBurst = "";
    [ObservableProperty] private string _goalEditorTitle = "";

    public bool CanSelectGoalAccount => !EditingGoals;
    public bool EditingReserveGoal => !EditingCharacterGoal;
    public bool ShowingOneGoalAccount => GoalFilter is not (null or AllGoalAccounts);
    public bool ShowingAllGoalAccounts => !ShowingOneGoalAccount;

    partial void OnGoalFilterChanged(string? value)
    {
        if (!_updatingGoalFilters) Guard(() => RefreshGoalBoard());
    }

    private void RefreshGoalBoard()
    {
        if (OfflinePreview) return;
        var filters = Overview.Select(row => new GoalAccountFilter(row.Uid, row.AccountLabel))
            .Prepend(new GoalAccountFilter(AllGoalAccounts, "全部账号")).ToArray();
        if (!filters.SequenceEqual(GoalFilters))
        {
            var current = GoalFilter;
            _updatingGoalFilters = true;
            try
            {
                GoalFilters = filters;
                GoalFilter = filters.Any(filter => filter.Uid == current) ? current : AllGoalAccounts;
            }
            finally { _updatingGoalFilters = false; }
        }

        var previous = GoalAccounts.ToDictionary(row => row.Uid, StringComparer.Ordinal);
        var sections = Overview.Where(row => ShowingAllGoalAccounts || row.Uid == GoalFilter).Select(row =>
        {
            try
            {
                var view = _goals.Get(row.Uid, includePendingInventory: true);
                UpdateReserveDraftHoldings(row.Uid, view.Inventory);
                if (previous.TryGetValue(row.Uid, out var old) && old.Revision == view.Goals.GoalRevision &&
                    old.ScannedAt == view.ScannedAt && old.SourceHash == view.SourceHash && old.Label == row.AccountLabel)
                    return old;
                return ToGoalSection(row, view);
            }
            catch (Exception ex) when (ex is PlanException or IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                UpdateReserveDraftHoldings(row.Uid, null);
                if (previous.TryGetValue(row.Uid, out var old) && old.Revision == -1 && old.Label == row.AccountLabel)
                    return old;
                return new GoalAccountSection(row.Uid, row.AccountLabel, "无法读取目标或库存", [], [], [], -1, null, null);
            }
        }).ToArray();
        if (!sections.SequenceEqual(GoalAccounts)) GoalAccounts = sections;
        InventorySummary = ShowingOneGoalAccount ? sections.FirstOrDefault()?.InventorySummary ?? "" : "";
    }

    private void RefreshWeekAccounts()
    {
        if (OfflinePreview) return;
        var today = DateOnly.ParseExact(_plans.Day(null), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var remainingDays = ((int)DayOfWeek.Sunday - (int)today.DayOfWeek + 7) % 7;
        WeekAccounts = Overview.Select(account => new GoalWeekAccount(account.AccountLabel,
            Enumerable.Range(0, remainingDays + 1).Select(offset =>
            {
                var date = today.AddDays(offset);
                var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string summary;
                try
                {
                    var entries = _plans.Get(account.Uid, day)?.Steps.Where(s => s.Enabled).Select(s => s.DisplayName).ToArray();
                    summary = entries is { Length: > 0 } ? string.Join(" · ", entries) : "暂未安排";
                }
                catch (PlanException) { summary = "无法读取安排"; }
                return new GoalWeekDay(account.Uid, day, date.ToString("MM/dd ddd", CultureInfo.GetCultureInfo("zh-CN")), summary);
            }).ToArray())).ToArray();
    }

    private static GoalAccountSection ToGoalSection(PlanOverviewRow row, GoalView view)
    {
        var reserveBalances = view.ReserveBalances.ToDictionary(balance => balance.Name, StringComparer.Ordinal);
        var reserves = CommonReserveCards.Where(card => card.Items.Any(item => reserveBalances.ContainsKey(item.Item)))
            .Select(card => new GoalReserveCard(card.Name, card.Items.Select(item =>
                reserveBalances.TryGetValue(item.Item, out var balance)
                    ? ToReserveStock(item.Label, balance)
                    : new GoalReserveStock(item.Label, FormatHeld(HeldCount(view.Inventory, item.Item)), "—", "—", null))
                .ToArray()))
            .Concat(view.ReserveBalances.Where(balance => !EditableReserveNames.Contains(balance.Name) && balance.Name != CrownOfInsight)
                .Select(balance => new GoalReserveCard(balance.Name, [ToReserveStock(null, balance)])))
            .ToArray();
        var cards = view.Goals.Characters.Select((card, index) =>
        {
            var matches = view.CharacterBalances[index].Materials;
            var summary = card.NeedsMaterialReview == true ? "待 AI 更新材料" : matches.Length == 0 ? "暂无材料需求" :
                $"按本卡核对 · 已备齐 {matches.Count(b => b.Missing == 0)} / {matches.Length} 种";
            var target = card.TrainingTarget;
            var levels = target is null ? card.Progress : string.Join(" · ", new[]
            {
                Format("等级", target.Level), Format("普攻", target.NormalAttack),
                Format("战技", target.ElementalSkill), Format("爆发", target.ElementalBurst)
            }.OfType<string>());
            var byName = matches.ToDictionary(balance => balance.Name, StringComparer.Ordinal);
            var materialGroups = card.Groups.Where(group => group.Materials.Length > 0).Select(group =>
                new GoalMaterialGroup(group.Name, group.Materials.Select(item => ToGoalMaterial(byName[item.Name],
                    card.NeedsMaterialReview == true, item.Name == CrownOfInsight || item.ActionKind == "manual")).ToArray())).ToArray();
            var emptyMessage = card.NeedsMaterialReview == true ? "AI 更新材料后显示持有量与缺口。" : "暂无材料需求。";
            return new GoalCardRow(row.Uid, card.Id, card.Name, levels, card.Archived, summary, materialGroups, emptyMessage);
        }).ToArray();

        return new(row.Uid, row.AccountLabel, view.ScannedAt is { Length: > 0 } time
                ? $"最近有效库存 · {time}" : "库存待核验", reserves, cards.Where(card => !card.Archived).ToArray(),
            cards.Where(card => card.Archived).ToArray(), view.Goals.GoalRevision, view.ScannedAt, view.SourceHash);

        static string? Format(string name, int? level) => level is int value ? $"{name} {value}" : null;
    }

    private static int? HeldCount(InventorySnapshot? snapshot, string name) =>
        snapshot?.Find(name) is { State: InventoryItemState.Confirmed or InventoryItemState.ConfirmedAbsent } item ? item.Count : null;

    internal static string FormatHeld(int? count) => count?.ToString("N0", CultureInfo.CurrentCulture) ?? "待核验";

    private static GoalReserveStock ToReserveStock(string? label, MaterialBalance balance)
    {
        double? percent = balance.Count is int count
            ? balance.Target == 0 ? 100 : Math.Min(100, 100.0 * count / balance.Target)
            : null;
        return new(label, FormatHeld(balance.Count), $"{balance.Target:N0}",
            balance.Missing is long missing ? $"{missing:N0}" : "待核验", percent);
    }

    private static GoalMaterialProgress ToGoalMaterial(MaterialBalance balance, bool pending, bool manual) =>
        new(balance.Name, FormatHeld(balance.Count), pending ? "待核算" : $"{balance.Target:N0}",
            pending ? "待核算" : balance.Missing is long missing ? $"{missing:N0}" : "待核验", manual);

    [RelayCommand]
    private void OpenWeekDay(GoalWeekDay? row)
    {
        if (row is not null) Open(new PlanOverviewRow(row.Uid, row.Day, row.Label, "", ""));
    }

    [RelayCommand]
    private void ScanInventory(string? uid) => Guard(() =>
    {
        if (_runs is null || _config is null || !Accounts.Contains(uid, StringComparer.Ordinal)) return;
        var (config, revision) = _config.CaptureFrozenConfig();
        var result = _runs.SubmitInventoryScan(uid!, revision, config);
        if (result.Success) _inventoryRunId = result.Snapshot!.RunId;
        Status = result.Success ? $"扫描已提交 · UID {uid}" : result.ErrorMessage ?? "无法启动背包扫描。";
        RefreshRuns();
    });

    private void RefreshInventoryRun()
    {
        if (_inventoryRunId is null || _runs?.GetRun(_inventoryRunId) is not { EndedAt: not null } result) return;
        _inventoryRunId = null;
        Status = result.Message ?? StatusLabel(result.State);
        RefreshGoalBoard();
    }

    [RelayCommand] private void EditReserves(string? uid) => Guard(() => BeginGoalDraft(uid, false, null));
    [RelayCommand] private void NewGoal(string? uid) => Guard(() => BeginGoalDraft(uid, true, null));
    [RelayCommand] private void EditGoal(GoalCardRow? row) => Guard(() =>
    {
        if (row is not null) BeginGoalDraft(row.Uid, true, row.Id);
    });

    private void BeginGoalDraft(string? uid, bool character, string? id)
    {
        if (!CanLeaveGoalDraft() || !Accounts.Contains(uid, StringComparer.Ordinal)) return;
        _draftBase = _goals.GetSaved(uid);
        _editingCardId = id;
        EditingCharacterGoal = character;
        var existing = _draftBase.Characters.FirstOrDefault(c => c.Id == id);
        if (id is not null && existing is null) throw new PlanException("goal_not_found", "该角色目标已移除。");
        CharacterName = existing?.Name ?? "";
        var target = existing?.TrainingTarget;
        TargetLevel = FormatInput(target?.Level);
        TargetNormalAttack = FormatInput(target?.NormalAttack);
        TargetElementalSkill = FormatInput(target?.ElementalSkill);
        TargetElementalBurst = FormatInput(target?.ElementalBurst);
        var title = character ? (id is null ? "新建角色目标" : "编辑角色目标") : "编辑长期储备";
        GoalEditorTitle = $"{title} · {uid}";
        ReserveDraft = character ? [] : CommonReserveCards.Select(card =>
            new GoalReserveDraftCard(card.Name, card.Items.Select(item =>
                new GoalReserveDraft(item.Item, item.Label,
                    Array.Find(_draftBase.Reserves, reserve => reserve.Name == item.Item)?.Target)).ToArray())).ToArray();
        if (!character)
        {
            try { UpdateReserveDraftHoldings(_draftBase.Uid, _goals.LoadInventory(_draftBase.Uid)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                // 编辑仍可继续，库存和缺口保持待核验。
            }
        }
        EditingGoals = true;
    }

    private void UpdateReserveDraftHoldings(string uid, InventorySnapshot? inventory)
    {
        if (_draftBase?.Uid != uid) return;
        foreach (var item in ReserveDraft.SelectMany(card => card.Items))
            item.HeldCount = HeldCount(inventory, item.Name);
    }

    private static string FormatInput(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    [RelayCommand]
    private void CancelGoalEdit()
    {
        EditingGoals = false;
        _draftBase = null;
        _editingCardId = null;
        ReserveDraft = [];
    }

    [RelayCommand]
    private void SaveGoalEdit() => Guard(() =>
    {
        if (_draftBase is not { } existing) return;
        if (!Accounts.Contains(existing.Uid, StringComparer.Ordinal))
            throw new PlanException("goal_account_changed", "目标草稿所属账号已移除，请取消编辑。");
        var reserves = existing.Reserves;
        var characters = existing.Characters;
        if (EditingCharacterGoal)
        {
            var original = characters.FirstOrDefault(c => c.Id == _editingCardId);
            var target = new CharacterTrainingTarget(ParseTarget(TargetLevel, "角色等级"), ParseTarget(TargetNormalAttack, "普通攻击"),
                ParseTarget(TargetElementalSkill, "元素战技"), ParseTarget(TargetElementalBurst, "元素爆发"));
            if (!target.HasTarget) throw new PlanException("invalid_goals", "至少填写一个等级或天赋目标。");
            var name = CharacterName.Trim();
            var changed = original is null || original.TrainingTarget != target || original.Name != name;
            var card = new CharacterGoal(original?.Id ?? Guid.NewGuid().ToString("N"), name,
                original?.Progress, original?.Archived ?? false, original?.Groups ?? [], target,
                changed ? true : original!.NeedsMaterialReview);
            characters = original is null ? characters.Append(card).ToArray()
                : characters.Select(c => c.Id == card.Id ? card : c).ToArray();
        }
        else
            reserves = ReserveDraft.SelectMany(card => card.Items).Where(row => !string.IsNullOrWhiteSpace(row.Amount))
                .Select(row => new ReserveGoal(row.Name, row.ParseAmount()))
                .Concat(existing.Reserves.Where(reserve => !EditableReserveNames.Contains(reserve.Name)))
                .ToArray();

        _goals.Save(existing.Uid, existing.GoalRevision, reserves, characters);
        CancelGoalEdit();
        RefreshGoalBoard();
        Status = "目标已保存。";
    });

    private static int? ParseTarget(string input, string label) =>
        string.IsNullOrWhiteSpace(input) ? null :
        int.TryParse(input.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value :
        throw new PlanException("invalid_goals", $"{label}目标须为正整数。");

    [RelayCommand]
    private void ToggleGoalArchive(GoalCardRow? row) => Guard(() =>
    {
        if (!CanLeaveGoalDraft() || row is null || !Accounts.Contains(row.Uid, StringComparer.Ordinal)) return;
        var current = _goals.Get(row.Uid).Goals;
        if (!current.Characters.Any(card => card.Id == row.Id && card.Archived == row.Archived)) return;
        var updated = current.Characters.Select(card => card.Id == row.Id ? card with { Archived = !row.Archived } : card).ToArray();
        _goals.Save(current.Uid, current.GoalRevision, current.Reserves, updated);
        RefreshGoalBoard();
    });

    [RelayCommand]
    private void DeleteGoal(GoalCardRow? row) => Guard(() =>
    {
        if (!CanLeaveGoalDraft() || row is null || !Accounts.Contains(row.Uid, StringComparer.Ordinal)) return;
        var current = _goals.Get(row.Uid).Goals;
        if (!current.Characters.Any(card => card.Id == row.Id)) return;
        if (ThemedMessageBox.Show($"删除角色目标「{row.Name}」？", "目标看板",
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        var updated = current.Characters.Where(card => card.Id != row.Id).ToArray();
        _goals.Save(current.Uid, current.GoalRevision, current.Reserves, updated);
        RefreshGoalBoard();
        Status = "角色目标已删除。";
    });

    private bool CanLeaveGoalDraft()
    {
        if (!EditingGoals) return true;
        Status = "请先保存或取消当前目标草稿。";
        return false;
    }
}

public sealed record GoalAccountFilter(string Uid, string Label);
public sealed record GoalWeekDay(string Uid, string Day, string Label, string Summary);
public sealed record GoalWeekAccount(string Label, GoalWeekDay[] Days);
public sealed record GoalReserveCard(string Name, GoalReserveStock[] Items);
public sealed record GoalReserveStock(string? Label, string Held, string Target, string Gap, double? Percent)
{
    public bool HasLabel => Label is not null;
    public bool ShowProgress => Percent.HasValue;
}
public sealed record GoalMaterialProgress(string Name, string Held, string Required, string Gap, bool Manual);
public sealed record GoalMaterialGroup(string Name, GoalMaterialProgress[] Materials);
public sealed record GoalAccountSection(string Uid, string Label, string InventorySummary, GoalReserveCard[] Reserves,
    GoalCardRow[] Active, GoalCardRow[] Archived, long Revision, string? ScannedAt, string? SourceHash)
{
    public string ArchivedHeader => $"已归档（{Archived.Length}）";
    public bool HasNoGoals => Active.Length == 0;
    public bool HasNoReserves => Reserves.Length == 0;
    public bool HasNoArchived => Archived.Length == 0;
}
public sealed record GoalCardRow(string Uid, string Id, string Name, string? Progress, bool Archived, string Summary,
    GoalMaterialGroup[] MaterialGroups, string EmptyMaterialsMessage)
{
    public string ArchiveLabel => Archived ? "恢复目标" : "归档目标";
    public bool HasProgress => !string.IsNullOrWhiteSpace(Progress);
    public bool HasNoMaterials => MaterialGroups.Length == 0;
}

public sealed record GoalReserveDraftCard(string Name, GoalReserveDraft[] Items);

public sealed partial class GoalReserveDraft(string name, string? label, long? amount) : ObservableObject
{
    public string Name { get; } = name;
    public string? Label { get; } = label;
    public bool HasLabel => Label is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Gap))]
    private string _amount = amount?.ToString(CultureInfo.InvariantCulture) ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Held), nameof(Gap))]
    private int? _heldCount;

    public string Held => TargetBoardViewModel.FormatHeld(HeldCount);
    public string Gap => ReadAmount() is not long target ? "—"
        : HeldCount is not int count ? "待核验" : $"{Math.Max(0, target - count):N0}";

    private long? ReadAmount() => long.TryParse(Amount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var target)
        ? target : null;

    internal long ParseAmount() => ReadAmount()
        ?? throw new PlanException("invalid_goals", $"请输入「{Name}」的非负整数目标数量。");
}
