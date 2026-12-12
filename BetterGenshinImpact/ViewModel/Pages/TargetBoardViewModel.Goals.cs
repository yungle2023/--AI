using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class TargetBoardViewModel
{
    private readonly GoalService _goals;
    private GoalView? _goalView;
    private AccountGoals? _draftBase;
    private string? _editingCardId;
    private string? _inventoryRunId;

    [ObservableProperty] private string? _goalUid;
    [ObservableProperty] private string _inventorySummary = "请选择账号";
    [ObservableProperty] private GoalWeekDay[] _week = [];
    [ObservableProperty] private GoalMaterialRow[] _reserveRows = [];
    [ObservableProperty] private GoalCardRow[] _activeGoals = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchivedGoalsHeader), nameof(HasNoArchivedGoals))]
    private GoalCardRow[] _archivedGoals = [];
    [ObservableProperty] private string[] _materialChoices = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectGoalAccount))]
    private bool _editingGoals;
    [ObservableProperty] private bool _editingCharacterGoal;
    [ObservableProperty] private string _characterName = "";
    [ObservableProperty] private string _characterProgress = "";
    [ObservableProperty] private string _goalEditorTitle = "";
    public ObservableCollection<GoalEditRow> GoalDraft { get; } = [];
    public bool CanSelectGoalAccount => !EditingGoals;
    public string ArchivedGoalsHeader => $"已归档（{ArchivedGoals.Length}）";
    public bool HasNoArchivedGoals => ArchivedGoals.Length == 0;

    partial void OnGoalUidChanged(string? value) => Guard(() => RefreshGoalBoard(force: true));

    private void RefreshGoalBoard(bool force = false)
    {
        if (OfflinePreview) return;
        if (GoalUid is null || !Accounts.Contains(GoalUid, StringComparer.Ordinal))
        {
            if (Accounts.FirstOrDefault() is { } first)
            {
                GoalUid = first;
                return;
            }
            GoalUid = null;
            Week = [];
            ReserveRows = [];
            ActiveGoals = [];
            ArchivedGoals = [];
            InventorySummary = "请先登记账号";
            _goalView = null;
            return;
        }

        var uid = GoalUid;
        var today = DateOnly.ParseExact(_plans.Day(null), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var remainingDays = ((int)DayOfWeek.Sunday - (int)today.DayOfWeek + 7) % 7;
        var week = Enumerable.Range(0, remainingDays + 1).Select(offset =>
        {
            var date = today.AddDays(offset);
            var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var entries = _plans.Get(uid, day)?.Steps.Where(s => s.Enabled).Select(s => s.DisplayName).ToArray();
            return new GoalWeekDay(uid, day, date.ToString("MM/dd ddd", CultureInfo.GetCultureInfo("zh-CN")),
                entries is { Length: > 0 } ? string.Join(" · ", entries) : "暂未安排");
        }).ToArray();
        if (!week.SequenceEqual(Week)) Week = week;

        var view = _goals.Get(uid);
        if (!force && _goalView is { } shown && shown.Goals.Uid == uid && shown.Goals.GoalRevision == view.Goals.GoalRevision &&
            shown.ScannedAt == view.ScannedAt && shown.SourceHash == view.SourceHash) return;
        _goalView = view;
        InventorySummary = view.ScannedAt is { Length: > 0 } time ? $"最近有效库存 · {time}" : "库存待核验";
        ReserveRows = view.ReserveBalances.Select(b => ToMaterial(b, null, view.ScannedAt)).ToArray();
        var cards = view.Goals.Characters.Select((card, index) =>
        {
            var balances = view.CharacterBalances[index].Materials.ToDictionary(b => b.Name, StringComparer.Ordinal);
            var groups = card.Groups.Select(group => new GoalGroupRow(group.Name, group.Materials.Select(material =>
                ToMaterial(balances[material.Name], material, view.ScannedAt)).ToArray())).ToArray();
            return new GoalCardRow(uid, card.Id, card.Name, card.Progress, card.Archived, groups,
                $"按本卡核对 · 已备齐 {balances.Values.Count(b => b.Missing == 0)} / {balances.Count} 种");
        }).ToArray();
        ActiveGoals = cards.Where(card => !card.Archived).ToArray();
        ArchivedGoals = cards.Where(card => card.Archived).ToArray();
    }

    private static GoalMaterialRow ToMaterial(MaterialBalance balance, MaterialGoal? material, string? time)
    {
        var count = balance.Count?.ToString("N0", CultureInfo.CurrentCulture) ?? "?";
        var state = balance.Missing switch { null => "待核验", 0 => "已备齐", var missing => $"缺 {missing:N0}" };
        var note = material?.Note;
        if (note is not null && material?.NoteScannedAt is { } noteTime &&
            string.CompareOrdinal(time, noteTime) > 0)
            note += " · 基于旧库存";
        var reference = material is { ActionKind: "plan" }
            ? new GoalPlanLink(material.LinkedStepId, material.LinkedEntryRef) : null;
        return new(balance.Name, $"{count} / {balance.Target:N0} · {state}",
            balance.Count is int value ? (balance.Target == 0 ? 100 : Math.Min(100, 100.0 * value / balance.Target)) : 0,
            note, reference, material?.ActionKind == "manual");
    }

    [RelayCommand]
    private void OpenWeekDay(GoalWeekDay? row)
    {
        if (row is not null) Open(new PlanOverviewRow(row.Uid, row.Day, row.Label, "", ""));
    }

    [RelayCommand]
    private void OpenGoalPlan(GoalPlanLink? link)
    {
        if (GoalUid is null || link is null) return;
        Open(new PlanOverviewRow(GoalUid, _plans.Day(null), GoalUid, "", ""));
        if (!Editing) return;
        var exact = link.StepId is null ? null : Steps.FirstOrDefault(row => row.StepId == link.StepId &&
            (link.EntryRef is null || row.EntryRef == link.EntryRef));
        var matches = link.EntryRef is null ? [] : Steps.Where(row => row.EntryRef == link.EntryRef).ToArray();
        if (exact is not null || matches.Length == 1) SelectedStep = exact ?? matches[0];
    }

    [RelayCommand]
    private void ScanInventory() => Guard(() =>
    {
        if (_runs is null || _config is null || GoalUid is null) return;
        var (config, revision) = _config.CaptureFrozenConfig();
        var result = _runs.SubmitInventoryScan(GoalUid, revision, config);
        _inventoryRunId = result.Success ? result.Snapshot!.RunId : null;
        Status = result.Success ? $"扫描已提交 · UID {GoalUid}" : result.ErrorMessage ?? "无法启动背包扫描。";
        RefreshRuns();
    });

    private void RefreshInventoryRun()
    {
        if (_inventoryRunId is null || _runs?.GetRun(_inventoryRunId) is not { EndedAt: not null } result) return;
        _inventoryRunId = null;
        Status = result.Message ?? StatusLabel(result.State);
        RefreshGoalBoard(force: true);
    }

    [RelayCommand] private void EditReserves() => Guard(() => BeginGoalDraft(false, null));
    [RelayCommand] private void NewGoal() => Guard(() => BeginGoalDraft(true, null));
    [RelayCommand] private void EditGoal(GoalCardRow? row) => Guard(() =>
    {
        if (row is not null && row.Uid == GoalUid) BeginGoalDraft(true, row.Id);
    });

    private void BeginGoalDraft(bool character, string? id)
    {
        if (GoalUid is null) return;
        if (EditingGoals)
        {
            Status = "请先保存或取消当前目标草稿。";
            return;
        }
        _draftBase = _goals.Get(GoalUid).Goals;
        _editingCardId = id;
        GoalDraft.Clear();
        EditingCharacterGoal = character;
        var existing = _draftBase.Characters.FirstOrDefault(c => c.Id == id);
        CharacterName = existing?.Name ?? "";
        CharacterProgress = existing?.Progress ?? "";
        GoalEditorTitle = character ? (id is null ? "新建角色目标" : "编辑角色目标") : "编辑长期储备";
        if (character)
        {
            foreach (var group in existing?.Groups ?? [])
            foreach (var material in group.Materials)
                GoalDraft.Add(new GoalEditRow(material.Name, material.Required, group.Name) { Source = material });
        }
        else
        {
            foreach (var reserve in _draftBase.Reserves)
                GoalDraft.Add(new GoalEditRow(reserve.Name, reserve.Target));
        }
        if (GoalDraft.Count == 0) AddGoalRow();
        LoadMaterialChoices(_draftBase.Uid);
        EditingGoals = true;
    }

    private void LoadMaterialChoices(string uid)
    {
        var names = new InventoryStore(_plans.UserRoot).Load(uid)?.Items.Select(item => item.Name).ToList() ?? [];
        var path = Path.Combine(Global.ScriptPath(), BackpackScannerReportPaths.ScriptFolderName, "assets", "meta", "catalog.json");
        try
        {
            if (File.Exists(path) && JObject.Parse(File.ReadAllText(path))["tabs"] is JObject tabs)
                names.AddRange(tabs.Properties().SelectMany(tab => (tab.Value as JObject)?["items"] as JArray ?? new JArray())
                    .OfType<JObject>().Select(item => (string?)item["name"]).OfType<string>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            // Free text and the snapshot remain available when the optional script catalog cannot be read.
        }
        MaterialChoices = names.Concat(["摩拉", "大英雄的经验"]).Distinct(StringComparer.Ordinal).Order().ToArray();
    }

    [RelayCommand] private void AddGoalRow() => GoalDraft.Add(new GoalEditRow("", group: EditingCharacterGoal ? "材料" : ""));
    [RelayCommand] private void RemoveGoalRow(GoalEditRow? row) { if (row is not null) GoalDraft.Remove(row); }
    [RelayCommand]
    private void CancelGoalEdit()
    {
        EditingGoals = false;
        _draftBase = null;
        _editingCardId = null;
        GoalDraft.Clear();
    }

    [RelayCommand]
    private void SaveGoalEdit() => Guard(() =>
    {
        if (_draftBase is not { } existing) return;
        if (existing.Uid != GoalUid)
            throw new PlanException("goal_account_changed", "目标草稿所属账号已变更，请取消后重新打开编辑。");
        var reserves = existing.Reserves;
        var characters = existing.Characters;
        if (EditingCharacterGoal)
        {
            var original = characters.FirstOrDefault(c => c.Id == _editingCardId);
            var groups = GoalDraft.GroupBy(row => row.Group.Trim()).Select(group => new MaterialGoalGroup(group.Key,
                group.Select(row => row.ToMaterial()).ToArray())).ToArray();
            var card = new CharacterGoal(original?.Id ?? Guid.NewGuid().ToString("N"), CharacterName,
                CharacterProgress.Trim(), original?.Archived ?? false, groups);
            characters = original is null ? characters.Append(card).ToArray()
                : characters.Select(c => c.Id == card.Id ? card : c).ToArray();
        }
        else
            reserves = GoalDraft.Where(row => !row.IsBlank)
                .Select(row => new ReserveGoal(row.Name, row.ParseAmount())).ToArray();

        _goals.Save(existing.Uid, existing.GoalRevision, reserves, characters);
        CancelGoalEdit();
        RefreshGoalBoard(force: true);
        Status = "目标已保存。";
    });

    [RelayCommand]
    private void ToggleGoalArchive(GoalCardRow? row) => Guard(() =>
    {
        if (!CanLeaveGoalDraft() || row is null || _goalView?.Goals is not { } current || current.Uid != row.Uid) return;
        var updated = current.Characters.Select(card => card.Id == row.Id ? card with { Archived = !row.Archived } : card).ToArray();
        _goals.Save(current.Uid, current.GoalRevision, current.Reserves, updated);
        RefreshGoalBoard(force: true);
    });

    [RelayCommand]
    private void DeleteGoal(GoalCardRow? row) => Guard(() =>
    {
        if (!CanLeaveGoalDraft() || row is null || _goalView?.Goals is not { } current || current.Uid != row.Uid) return;
        if (ThemedMessageBox.Show($"删除角色目标「{row.Name}」？", "目标看板",
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        var updated = current.Characters.Where(card => card.Id != row.Id).ToArray();
        _goals.Save(current.Uid, current.GoalRevision, current.Reserves, updated);
        RefreshGoalBoard(force: true);
        Status = "角色目标已删除。";
    });

    private bool CanLeaveGoalDraft()
    {
        if (!EditingGoals) return true;
        Status = "请先保存或取消当前目标草稿。";
        return false;
    }
}

public sealed record GoalWeekDay(string Uid, string Day, string Label, string Summary);
public sealed record GoalPlanLink(string? StepId, string? EntryRef);
public sealed record GoalMaterialRow(string Name, string Summary, double Percent, string? Note, GoalPlanLink? Link, bool Manual)
{
    public bool HasLink => Link is not null;
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);
}
public sealed record GoalGroupRow(string Name, GoalMaterialRow[] Materials);
public sealed record GoalCardRow(string Uid, string Id, string Name, string? Progress, bool Archived, GoalGroupRow[] Groups, string Summary)
{
    public string ArchiveLabel => Archived ? "恢复目标" : "归档目标";
    public bool HasProgress => !string.IsNullOrWhiteSpace(Progress);
}

public sealed class GoalEditRow(string name, long? amount = null, string group = "")
{
    public string Name { get; set; } = name;
    public string Amount { get; set; } = amount?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string Group { get; set; } = group;
    internal MaterialGoal? Source { get; init; }
    internal bool IsBlank => string.IsNullOrWhiteSpace(Name) && string.IsNullOrWhiteSpace(Amount);

    internal long ParseAmount() => long.TryParse(Amount, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
        ? amount : throw new PlanException("invalid_goals", $"请输入「{Name}」的非负整数目标数量。");

    internal MaterialGoal ToMaterial() => Source is { } source && source.Name == Name.Trim()
        ? source with { Name = Name, Required = ParseAmount() } : new(Name, ParseAmount());
}
