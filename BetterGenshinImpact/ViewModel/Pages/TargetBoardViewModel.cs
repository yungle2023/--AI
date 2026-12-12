using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GongSolutions.Wpf.DragDrop;
using Newtonsoft.Json;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class TargetBoardViewModel : ViewModel, IDropTarget
{
    private readonly PlanService _plans;
    private readonly AgentRunService? _runs;
    private readonly ConfigService? _config;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private AgentAccountPlan? _plan;
    private string? _planId;
    private AgentRunSnapshot? _latest;
    private bool _overviewStale;
    private string? _overviewDay;

    [ObservableProperty] private string _newUid = "";
    [ObservableProperty] private string _newNote = "";
    [ObservableProperty] private string _newSavedAccountText = "";
    [ObservableProperty] private string _newOcrAliases = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountDialogTitle))]
    private bool _editingAccount;
    [ObservableProperty] private string _addAccountError = "";
    [ObservableProperty] private bool _showAddAccount;
    [ObservableProperty] private bool _showDeleteAccount;
    [ObservableProperty] private string _deleteAccountLabel = "";
    private string? _deleteUid;
    [ObservableProperty] private string[] _accounts = [];
    [ObservableProperty] private AgentPlanEntry[] _entries = [];
    [ObservableProperty] private string? _selectedUid;
    [ObservableProperty] private DateTime? _selectedDate;
    [ObservableProperty] private bool _switchAccountBeforeRun;
    [ObservableProperty] private bool _editing;
    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _hasExternalConflict;
    [ObservableProperty] private string _runSummary = "暂无运行记录";
    [ObservableProperty] private string _activeRunText = "";
    [ObservableProperty] private string[] _assetChanges = [];
    [ObservableProperty] private PlanRunStepRow[] _runSteps = [];
    [ObservableProperty] private PlanOverviewRow[] _overview = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedStep))]
    private PlanStepRow? _selectedStep;

    public bool HasSelectedStep => SelectedStep is not null;
    public bool HasActiveRunText => !string.IsNullOrWhiteSpace(ActiveRunText);
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);
    public bool HasAddAccountError => !string.IsNullOrWhiteSpace(AddAccountError);
    public string AccountDialogTitle => EditingAccount ? "账号设置" : "添加账号";
    public bool ShowStepEditor => SelectedStep is { HasEditor: true };
    public bool ShowStepEmptyState => HasSelectedStep && !ShowStepEditor;

    partial void OnSelectedStepChanged(PlanStepRow? value)
    {
        OnPropertyChanged(nameof(ShowStepEditor));
        OnPropertyChanged(nameof(ShowStepEmptyState));
    }

    partial void OnActiveRunTextChanged(string value) => OnPropertyChanged(nameof(HasActiveRunText));
    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnAddAccountErrorChanged(string value) => OnPropertyChanged(nameof(HasAddAccountError));
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _dirty;

    public ObservableCollection<PlanStepRow> Steps { get; } = [];
    public string ServerDay => $"游戏日按 UTC{(_plans.ServerOffset < TimeSpan.Zero ? "-" : "+")}{_plans.ServerOffset.Duration():hh\\:mm} 04:00 切换";
    private long Revision => _plan?.PlanRevision ?? 0;
    private string? Day => SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);


    public TargetBoardViewModel(PlanService plans, AgentRunService? runs, ConfigService? config)
    {
        _plans = plans;
        _goals = new GoalService(plans.UserRoot);
        _runs = runs;
        _config = config;
        Steps.CollectionChanged += (_, _) =>
        {
            if (!_loadingRows) MarkDirty();
        };
        InitializeStepEditor();
        _plans.Saved += plan => _timer.Dispatcher.BeginInvoke(() => OnSaved(plan));
        _plans.AccountRegistered += () => _timer.Dispatcher.BeginInvoke(() => _overviewStale = true);
        _timer.Tick += (_, _) => Guard(() =>
        {
            RefreshRuns();
            RefreshInventoryRun();
            if (!Editing) RefreshGoalBoard();
        });
    }

    public override void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(ServerDay));
        Guard(() =>
        {
            RefreshCatalog();
            if (!Editing) RefreshOverview();
            else if (!Dirty) Load();
            RefreshRuns();
        });
        if (!OfflinePreview) _timer.Start();
    }

    public override void OnNavigatedFrom() => _timer.Stop();

    private void RefreshCatalog()
    {
        var uid = SelectedUid;
        var catalog = _plans.Catalog();
        Accounts = catalog.Accounts;
        SelectedUid = uid ?? Accounts.FirstOrDefault();
        Entries = catalog.Entries;
    }

    private void RefreshOverview()
    {
        var day = _plans.Day(null);
        _overviewDay = day;
        var accounts = _plans.AccountRoster();
        Overview = accounts.Select(account =>
        {
            var uid = account.Uid;
            try
            {
                var plan = _plans.Get(uid, day);
                var run = _runs?.ListRuns($"{uid}/{day}", 1).FirstOrDefault();
                var configName = _plans.GetConfigurationName(uid, plan?.OfflineConfigurationId) ?? plan?.TemplateName ?? "未关联配置";
                return new PlanOverviewRow(uid, day, account.Note == null ? uid : $"{account.Note} · {uid}", configName,
                    OfflinePreview ? "" : run == null ? "暂无运行记录" : StatusLabel(run.State));
            }
            catch (PlanException ex)
            {
                return new PlanOverviewRow(uid, day, account.Note == null ? uid : $"{account.Note} · {uid}",
                    $"计划文件损坏（{ex.Code}）",
                    OfflinePreview ? "" : "无法读取运行记录");
            }
        }).Select((row, index) => row with { CanMoveEarlier = index > 0, CanMoveLater = index < accounts.Length - 1 }).ToArray();
        _overviewStale = false;
        RefreshWeekAccounts();
        RefreshGoalBoard();
    }

    [RelayCommand]
    private void MoveAccountEarlier(PlanOverviewRow? row) => MoveAccountBy(row, -1);

    [RelayCommand]
    private void MoveAccountLater(PlanOverviewRow? row) => MoveAccountBy(row, 1);

    private void MoveAccountBy(PlanOverviewRow? row, int offset)
    {
        if (row is null) return;
        var index = Array.FindIndex(Overview, item => item.Uid == row.Uid);
        var target = index + offset;
        if (index >= 0 && target >= 0 && target < Overview.Length) MoveAccount(row, Overview[target]);
    }

    private void MoveAccount(PlanOverviewRow from, PlanOverviewRow to) => Guard(() =>
    {
        if (_plans.MoveBoardAccount(from.Uid, to.Uid)) RefreshOverview();
    });

    void IDropTarget.DragOver(IDropInfo dropInfo)
    {
        if (dropInfo.Data is not PlanOverviewRow from || dropInfo.TargetItem is not PlanOverviewRow to || from.Uid == to.Uid)
            return;
        dropInfo.Effects = DragDropEffects.Move;
        dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
    }

    void IDropTarget.Drop(IDropInfo dropInfo)
    {
        if (dropInfo.Data is PlanOverviewRow from && dropInfo.TargetItem is PlanOverviewRow to)
            MoveAccount(from, to);
    }

    [RelayCommand]
    private void BeginAddAccount()
    {
        ClearAccountEditor();
        ShowAddAccount = true;
    }

    [RelayCommand]
    private void EditAccount(PlanOverviewRow? row)
    {
        if (row is null) return;
        Guard(() =>
        {
            var account = _plans.GetAccount(row.Uid);
            if (account is null) throw new PlanException("account_not_found", "账号已从名册移除。");
            EditingAccount = true;
            AddAccountError = "";
            NewUid = row.Uid;
            NewNote = account.Note ?? "";
            NewSavedAccountText = account.SavedAccountText ?? "";
            NewOcrAliases = string.Join(Environment.NewLine, account.OcrAliases);
            ShowAddAccount = true;
        });
    }

    [RelayCommand]
    private void CancelAddAccount()
    {
        ClearAccountEditor();
        ShowAddAccount = false;
    }

    private void ClearAccountEditor()
    {
        EditingAccount = false;
        AddAccountError = NewNote = NewUid = NewSavedAccountText = NewOcrAliases = "";
    }

    [RelayCommand]
    private void ConfirmAddAccount()
    {
        try
        {
            var uid = NewUid.Trim();
            var aliases = NewOcrAliases.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // With the add dialog, omitted values preserve an existing registration.
            var note = EditingAccount || !string.IsNullOrWhiteSpace(NewNote) ? NewNote.Trim() : null;
            var savedText = EditingAccount || !string.IsNullOrWhiteSpace(NewSavedAccountText) ? NewSavedAccountText.Trim() : null;
            if (EditingAccount && _plans.GetAccount(uid) is null)
                throw new PlanException("account_not_found", "账号已从名册移除。");
            _plans.Register(uid, note, savedText, EditingAccount || aliases.Length > 0 ? aliases : null);
            ClearAccountEditor();
            ShowAddAccount = false;
            RefreshCatalog();
            RefreshOverview();
            Status = $"已保存账号 {uid}";
        }
        catch (PlanException ex)
        {
            AddAccountError = $"{ex.Message}（{ex.Code}）";
            Status = AddAccountError;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AddAccountError = ex.Message;
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private void DismissStatus()
    {
        Status = "";
        HasExternalConflict = false;
    }

    [RelayCommand]
    private void AskDeleteAccount(PlanOverviewRow? row)
    {
        if (row is null || !CanLeaveGoalDraft()) return;
        ShowAddAccount = false;
        _deleteUid = row.Uid;
        DeleteAccountLabel = row.AccountLabel;
        ShowDeleteAccount = true;
    }

    [RelayCommand]
    private void CancelDeleteAccount()
    {
        _deleteUid = null;
        DeleteAccountLabel = "";
        ShowDeleteAccount = false;
    }

    [RelayCommand]
    private void ConfirmDeleteAccount() => Guard(() =>
    {
        if (string.IsNullOrEmpty(_deleteUid) || !CanLeaveGoalDraft()) return;
        var uid = _deleteUid;
        if (!_plans.Unregister(uid))
        {
            Status = $"名册中没有 UID {uid}";
            CancelDeleteAccount();
            return;
        }
        if (SelectedUid == uid) SelectedUid = null;
        _deleteUid = null;
        DeleteAccountLabel = "";
        ShowDeleteAccount = false;
        RefreshCatalog();
        RefreshOverview();
        Status = $"已删除 UID {uid}";
    });

    [RelayCommand]
    private void Open(PlanOverviewRow? row) => Guard(() =>
    {
        if (row is null || !CanLeaveGoalDraft()) return;
        SetSelection(row.Uid, DateTime.ParseExact(row.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        Editing = true;
        SelectedTab = 0;
        Status = "";
        Load();
    });

    [RelayCommand]
    private void Back() => Guard(() =>
    {
        if (!DiscardDraft()) return;
        Editing = false;
        Dirty = false;
        HasExternalConflict = false;
        _planId = null;
        Status = "";
        RefreshCatalog();
        RefreshOverview();
    });

    [RelayCommand]
    private void RefreshPlan() => Guard(() =>
    {
        if (!DiscardDraft()) return;
        Load();
        Status = "已读取所选账号和日期。";
    });

    private bool DiscardDraft() => !Dirty || ThemedMessageBox.Show("放弃未保存的计划编辑？", "目标看板",
        MessageBoxButton.OKCancel) == MessageBoxResult.OK;

    private void Load()
    {
        if (SelectedUid is null) return;
        var date = _plans.Day(Day);
        var plan = _plans.Get(SelectedUid, date);
        Apply(plan, $"{SelectedUid}/{date}");
    }

    private void Apply(AgentAccountPlan? plan, string planId)
    {
        _plan = plan;
        _planId = planId;
        ReplaceRows(plan?.Steps ?? []);
        OpenOfflineConfigurations(plan);
        Dirty = false;
        HasExternalConflict = false;
        Heading = $"{planId}  ·  {(plan == null ? "未保存" : $"v{plan.PlanRevision}")}";
        if ((SelectedConfiguration?.Name ?? plan?.TemplateName) is { } name) Heading += $"  ·  {name}";
        _latest = null;
        RefreshRuns();
    }

    private void ReplaceRows(AgentPlanStep[] steps)
    {
        var selectedId = SelectedStep?.StepId;
        _loadingRows = true;
        try
        {
            foreach (var row in Steps) row.PropertyChanged -= RowChanged;
            Steps.Clear();
            foreach (var step in steps) AddRow(step);
            SelectedStep = Steps.FirstOrDefault(row => row.StepId == selectedId) ?? Steps.FirstOrDefault();
        }
        finally { _loadingRows = false; }
    }

    private void OnSaved(AgentAccountPlan plan)
    {
        Guard(() =>
        {
            _overviewStale = true;
            if (!Editing) return;
            if (plan.PlanId != _planId || plan.PlanRevision <= Revision) return;
            if (Dirty)
            {
                HasExternalConflict = true;
                Status = $"计划已在别处更新至 v{plan.PlanRevision}。已保留本地草稿，可点击右侧「重新加载」放弃草稿并读取最新版。";
            }
            else
                Apply(plan, plan.PlanId);
        });
    }

    private bool EnsureCurrentSelection()
    {
        if (_planId == $"{SelectedUid}/{_plans.Day(Day)}") return true;
        Status = "账号或日期已改变，请重新选择账号或日期以加载计划。";
        return false;
    }

    [RelayCommand(CanExecute = nameof(Dirty))]
    private void Save() => Guard(() =>
    {
        if (!EnsureCurrentSelection()) return;
        var stepsToSave = Steps.Select(row =>
        {
            var value = row.Value;
            if (_plan?.TemplateName is null && value.OfflineSettingsJson is null && row.Config is not null)
            {
                var json = row.Config.Serialize();
                return value with
                {
                    OfflineSettingsJson = json,
                    ParameterSource = PlanService.DescribeStepParameterSource(value.DriverType, value.EntryRef, null, json)
                };
            }

            return value;
        }).ToArray();
        var plan = _plans.Save(SelectedUid!, Day, Revision, stepsToSave, "user",
            offlineConfigurationId: _appliedConfigurationId, offlineNextStepId: _nextStepId);
        Apply(plan, plan.PlanId);
        Status = $"计划已保存至 v{plan.PlanRevision}。";
    });

    public void AddEntries(AgentPlanEntry[] entries)
    {
        Guard(() =>
        {
            if (!EnsureCurrentSelection()) return;
            var templateName = _plan?.TemplateName;
            var newSteps = entries.Select(entry =>
            {
                var settingsJson = entry.DriverType == PlanService.Builtin && OfflineBoardSettings.HasEditor(entry.EntryRef)
                    ? CreateNewStepSettings(entry.EntryRef, templateName)
                    : null;
                return new AgentPlanStep($"step_{Guid.NewGuid():N}", entry.DriverType, entry.EntryRef, entry.DisplayName, true,
                    PlanService.DescribeStepParameterSource(entry.DriverType, entry.EntryRef, templateName, settingsJson),
                    settingsJson);
            }).ToArray();
            foreach (var step in newSteps) AddRow(step);
            if (newSteps.Length > 0)
            {
                SelectedStep = Steps[Steps.Count - newSteps.Length];
                MarkConfigEdited();
            }
        });
    }

    internal void RefreshEntries() => Guard(RefreshCatalog);

    private void AddRow(AgentPlanStep step)
    {
        var initial = step.OfflineSettingsJson is null && step.DriverType == PlanService.Builtin &&
            OfflineBoardSettings.HasEditor(step.EntryRef) ? CreateStepSettings(_plans.ReadTemplateForEditor(_plan?.TemplateName)) : null;
        var row = new PlanStepRow(step, _stepStrategies, initial);
        row.PropertyChanged += RowChanged;
        Steps.Add(row);
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PlanStepRow.IsNextStep)) MarkConfigEdited();
    }

    private void MarkDirty()
    {
        if (_loadingRows) return;
        if (_nextStepId is not null && !Steps.Any(row => row.StepId == _nextStepId && row.Enabled)) SetStart(null);
        Dirty = !Steps.Select(row => row.Value).SequenceEqual(_plan?.Steps ?? [])
            || _appliedConfigurationId != _configurationBaselineId
            || _nextStepId != _plan?.OfflineNextStepId;
    }

    private string CreateNewStepSettings(string entryRef, string? templateName)
    {
        var sameTask = SelectedStep is { Config: not null } selected && selected.EntryRef == entryRef
            ? selected
            : Steps.FirstOrDefault(row => row.EntryRef == entryRef && row.Config is not null);
        var settings = sameTask?.Config is { } current
            ? OfflineBoardSettings.Parse(current.Serialize())
            : CreateStepSettings(templateName is null ? null : _plans.ReadTemplateForEditor(templateName)
                ?? throw new PlanException("template_not_found", $"找不到任务配置「{templateName}」。"));
        settings.OneDragon.AutoBossCompletedRunCount = 0;
        return settings.Serialize();
    }

    private OfflineBoardSettings CreateStepSettings(OneDragonFlowConfig? legacyTemplate)
    {
        var current = _config is null ? null : ConfigService.Config;
        var defaults = OfflineBoardSettings.FromDefaults(legacyTemplate, current);
        return OfflineBoardSettings.Parse(defaults.Serialize());
    }

    [RelayCommand] private void MoveUp(PlanStepRow? row) => Move(row, -1);
    [RelayCommand] private void MoveDown(PlanStepRow? row) => Move(row, 1);

    private void Move(PlanStepRow? row, int offset)
    {
        if (row is null) return;
        var index = Steps.IndexOf(row);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= Steps.Count) return;
        Steps.Move(index, target);
        MarkConfigEdited();
    }

    [RelayCommand]
    private void Remove(PlanStepRow? row)
    {
        if (row is null || !Steps.Remove(row)) return;
        row.PropertyChanged -= RowChanged;
        MarkConfigEdited();
    }

    private bool RequireSaved()
    {
        if (!EnsureCurrentSelection()) return false;
        if (!Dirty) return true;
        Status = "请先保存计划。";
        return false;
    }

    [RelayCommand]
    private void Preflight() => Guard(() =>
    {
        if (OfflinePreview || _config is null || !RequireSaved()) return;
        var check = _plans.Inspect(SelectedUid!, Day, _config.CaptureFrozenConfig().Config, SwitchAccountBeforeRun, usePlanDay: true);
        var input = check.Input;
        var state = !check.HasErrors ? "预检通过" : "预检未通过";
        var dayLabel = check.ScheduleDay == check.GameDay ? $"游戏日 {check.GameDay}" : $"计划日 {check.ScheduleDay}（当前游戏日 {check.GameDay}）";
        var summary = $"v{input.Plan.PlanRevision} {state} · {dayLabel} · {input.Plan.Steps.Skip(input.StartIndex).Count(s => s.Enabled)} 个待检查步骤";
        if (check.ScheduleDay != check.GameDay)
            summary += check.CanSubmitToday ? " · 今日输入可提交" : " · 今日输入不可提交";
        var preview = check.Issues.OrderBy(issue => issue.Severity == "error" ? 0 : 1)
            .Take(4).Select(issue => issue.Describe());
        var details = check.Window.State switch
        {
            "available" => preview.Append($"游戏客户区 {check.Window.Width}×{check.Window.Height} · DPI {check.Window.DpiScale:P0}"),
            "not_available" => preview.Append("游戏窗口尺寸待确认"),
            _ => preview
        };
        if (check.Issues.Length > 4) details = details.Append($"另有 {check.Issues.Length - 4} 项预检结果");
        Status = string.Join(Environment.NewLine, details.Prepend(summary));
    });

    [RelayCommand]
    private void Start() => Guard(() =>
    {
        if (_config is null || _runs is null || !RequireSaved()) return;
        var (config, revision) = _config.CaptureFrozenConfig();
        var result = _plans.Submit(_runs, SelectedUid!, Day, Revision, null, config, revision, SwitchAccountBeforeRun);
        Status = result.Success ? $"已提交 {result.Snapshot!.RunId}" : result.ErrorMessage ?? "计划提交失败。";
        RefreshRuns();
    });

    private bool CanStop() => _runs?.HasActiveRun == true;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (_runs is null) return;
        var active = _runs.ActiveSnapshot;
        if (active is null) return;
        try
        {
            var stopped = await _runs.StopRunAsync(active.RunId);
            Status = stopped?.Message ?? "本次运行已结束。";
            RefreshRuns();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Status = ex.Message; }
    }

    private void RefreshRuns()
    {
        if (_runs is null) return;
        var active = _runs.ActiveSnapshot;
        var runningAccount = active?.Accounts?.FirstOrDefault(account => account.State == "running");
        ActiveRunText = active == null ? "" : runningAccount is null
            ? $"活动运行 · {active.TaskName} · {StatusLabel(active.State)}"
            : $"活动运行 · {active.TaskName} · {runningAccount.ExecutionOrder}/{active.Accounts!.Length} · UID {runningAccount.Uid}";
        StopCommand.NotifyCanExecuteChanged();
        if (!Editing)
        {
            if (_overviewStale || _overviewDay != _plans.Day(null))
            {
                RefreshCatalog();
                RefreshOverview();
                return;
            }

            var updated = Overview.Select(row =>
            {
                var run = _runs.ListRuns($"{row.Uid}/{row.Day}", 1).FirstOrDefault();
                return row with { RunState = run == null ? "暂无运行记录" : StatusLabel(run.State) };
            }).ToArray();
            if (!updated.SequenceEqual(Overview)) Overview = updated;
            return;
        }

        if (_planId == null) return;
        var history = _runs.ListRuns(_planId, 2);
        var latest = history.FirstOrDefault();
        if (ReferenceEquals(latest, _latest) && latest?.EndedAt != null) return;
        _latest = latest;
        RunSteps = latest?.Steps?.Select(s => new PlanRunStepRow(s.DisplayName, StatusLabel(s.State),
            s.Detail ?? s.ErrorCode, s.StartedAt is { } started ? Duration((s.EndedAt ?? DateTimeOffset.UtcNow) - started) : "")).ToArray() ?? [];
        RunSummary = latest == null ? "暂无运行记录" :
            $"v{latest.PlanRevision} · {StatusLabel(latest.State)} · {latest.CreatedAt.ToLocalTime():MM-dd HH:mm:ss}\n{latest.Message}";
        AssetChanges = AssetDiff(latest?.Assets, history.ElementAtOrDefault(1)?.Assets);
    }

    private static string[] AssetDiff(AgentInputAsset[]? current, AgentInputAsset[]? previous)
    {
        if (current is null || previous is null) return [];
        var now = current.ToDictionary(x => x.AssetRef, StringComparer.Ordinal);
        var before = previous.ToDictionary(x => x.AssetRef, StringComparer.Ordinal);
        return now.Keys.Union(before.Keys, StringComparer.Ordinal).Select(key =>
        {
            var a = before.GetValueOrDefault(key)?.Sha256;
            var b = now.GetValueOrDefault(key)?.Sha256;
            return a == b ? null : a == null ? $"新增 {key}" : b == null ? $"移除 {key}" :
                $"{key}\n摘要 {a} → {b}";
        }).OfType<string>().ToArray();
    }

    private static string Duration(TimeSpan elapsed) => $"{elapsed.TotalSeconds:F1} 秒";

    internal static string StatusLabel(string state) => state switch
    {
        "pending" => "等待执行", "skipped_disabled" => "已停用", "skipped_before_start" => "起点之前", "skipped" => "已跳过", "running" => "执行中", "succeeded" => "已完成",
        "failed" => "失败", "cancelled" => "已取消", "interrupted" => "中断", "not_run" => "未执行", "stopping" => "正在停止",
        _ => state
    };

    private void Guard(Action action)
    {
        try { action(); }
        catch (PlanException ex) { Status = $"{ex.Message}（{ex.Code}）"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { Status = ex.Message; }
    }
}

public sealed record PlanOverviewRow(string Uid, string Day, string AccountLabel, string ConfigName, string RunState)
{
    public bool CanMoveEarlier { get; init; }
    public bool CanMoveLater { get; init; }
}
public sealed record PlanRunStepRow(string DisplayName, string State, string? Detail, string Duration);

public sealed partial class PlanStepRow : ObservableObject
{
    private readonly AgentPlanStep _step;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _displayName;

    public string Kind => _step.DriverType == PlanService.Group ? "配置组" : "内置任务";
    public string EntryRef => _step.EntryRef;
    public string ParameterSource => Value.ParameterSource;
    public AgentPlanStep Value
    {
        get
        {
            var json = _settingsChanged ? Config?.Serialize() : _step.OfflineSettingsJson;
            var source = _settingsChanged
                ? PlanService.DescribeStepParameterSource(_step.DriverType, _step.EntryRef, null, json)
                : _step.ParameterSource;
            return _step with
            {
                Enabled = Enabled,
                DisplayName = DisplayName,
                OfflineSettingsJson = json,
                ParameterSource = source
            };
        }
    }

    public PlanStepRow(AgentPlanStep step, View.AutoFightViewModel? strategies = null, OfflineBoardSettings? initial = null)
    {
        _step = step;
        _enabled = step.Enabled;
        _displayName = step.DisplayName;
        AutoFightViewModel = strategies;
        if (strategies is null || step.DriverType != PlanService.Builtin || !OfflineBoardSettings.HasEditor(step.EntryRef)) return;
        Config = step.OfflineSettingsJson is { } saved ? OfflineBoardSettings.Parse(saved) : initial ?? new();
        if (step.EntryRef == "auto_boss" && Config.OneDragon.AutoBossStrategyName is { } strategy)
            Config.OneDragon.AutoBossStrategyName = OneDragonFlowConfig.NormalizeBossStrategyRef(strategy);
        Config.OneDragon.PropertyChanged += SettingsChanged;
        Config.AutoDomainConfig.PropertyChanged += SettingsChanged;
        Config.AutoArtifactSalvageConfig.PropertyChanged += SettingsChanged;
    }
}
