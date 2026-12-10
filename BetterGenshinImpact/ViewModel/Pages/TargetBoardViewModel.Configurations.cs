using System.Linq;
using System.Windows;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class TargetBoardViewModel
{
    private bool _settingConfiguration;
    private string? _configurationBaselineId;
    private string? _nextStepId;
    /// <summary>相对「保存配置 / 另存为配置」的未保存编辑；仅用于「应用」确认。</summary>
    private bool _unsavedConfigEdits;

    [ObservableProperty] private OfflineBoardConfiguration[] _configurations = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameConfigurationCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteConfigurationCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveConfigurationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyConfigurationCommand))]
    private OfflineBoardConfiguration? _selectedConfiguration;
    private string? _appliedConfigurationId;

    private void OpenOfflineConfigurations(AgentAccountPlan? plan)
    {
        _settingConfiguration = true;
        try
        {
            Configurations = _plans.GetOfflineConfigurations(SelectedUid!, plan?.Steps ?? []);
            SelectedConfiguration = plan?.OfflineConfigurationId is { } id
                ? Configurations.FirstOrDefault(item => item.Id == id)
                : Configurations.FirstOrDefault(item => item.Steps.SequenceEqual(plan?.Steps ?? []));
            _appliedConfigurationId = SelectedConfiguration?.Id;
            _configurationBaselineId = _appliedConfigurationId;
            _unsavedConfigEdits = false;
        }
        finally { _settingConfiguration = false; }

        SetStart(PlanService.ValidOfflineStart(plan?.Steps ?? [], plan?.OfflineNextStepId));
    }

    private void RefreshConfigurations(string? selectedId)
    {
        _settingConfiguration = true;
        try
        {
            Configurations = _plans.GetOfflineConfigurations(SelectedUid!, []);
            SelectedConfiguration = Configurations.FirstOrDefault(item => item.Id == selectedId);
        }
        finally { _settingConfiguration = false; }
    }

    // 左侧选中只用于浏览；套到当前计划请走 ApplyConfiguration。

    private bool ConfirmDiscardConfigEdits() =>
        !_unsavedConfigEdits || ThemedMessageBox.Show("放弃未保存的计划编辑？", "目标看板",
            MessageBoxButton.OKCancel) == MessageBoxResult.OK;

    [RelayCommand(CanExecute = nameof(HasConfiguration))]
    private void ApplyConfiguration() => Guard(() =>
    {
        if (SelectedConfiguration is not { } current || !EnsureCurrentSelection()) return;
        if (_appliedConfigurationId == current.Id &&
            Steps.Select(row => row.Value).SequenceEqual(current.Steps))
        {
            Status = $"当前计划已是「{current.Name}」。";
            return;
        }
        if (!ConfirmDiscardConfigEdits()) return;

        ReplaceRows(current.Steps);
        SetStart(null);
        _appliedConfigurationId = current.Id;
        _unsavedConfigEdits = false;
        MarkDirty();
        Status = $"已应用「{current.Name}」。保存计划后即成为该日期的安排。";
    });

    [RelayCommand]
    private void NewConfiguration() => Guard(() =>
    {
        if (SelectedUid is null || !EnsureCurrentSelection()) return;
        var name = PromptDialog.Prompt("为当前整套任务和设置取名。", "另存为配置");
        if (string.IsNullOrWhiteSpace(name)) return;
        var created = _plans.SaveOfflineConfiguration(SelectedUid, null, name, CaptureConfigurationSteps());
        RefreshConfigurations(created.Id);
        _appliedConfigurationId = created.Id;
        _unsavedConfigEdits = false;
        MarkDirty();
        Status = $"已另存为配置「{created.Name}」。";
    });

    private bool HasConfiguration() => SelectedConfiguration is not null;

    [RelayCommand(CanExecute = nameof(HasConfiguration))]
    private void SaveConfiguration() => Guard(() =>
    {
        if (SelectedConfiguration is not { } current || SelectedUid is null || !EnsureCurrentSelection()) return;
        var result = _plans.SaveOfflineConfiguration(SelectedUid, current.Id, current.Name, CaptureConfigurationSteps());
        RefreshConfigurations(result.Id);
        _appliedConfigurationId = result.Id;
        _unsavedConfigEdits = false;
        MarkDirty();
        Status = $"已更新「{result.Name}」的任务顺序、启停和设置。";
    });

    private AgentPlanStep[] CaptureConfigurationSteps()
    {
        var steps = Steps.Select(row =>
        {
            var value = row.Value;
            var json = row.Config?.Serialize() ?? value.OfflineSettingsJson;
            return value with
            {
                OfflineSettingsJson = json,
                ParameterSource = PlanService.DescribeStepParameterSource(value.DriverType, value.EntryRef, _plan?.TemplateName, json)
            };
        }).ToArray();
        if (steps.Any(step => string.IsNullOrWhiteSpace(step.DisplayName)))
            throw new PlanException("invalid_step", "任务名称不能为空。");
        return steps;
    }

    [RelayCommand(CanExecute = nameof(HasConfiguration))]
    private void RenameConfiguration() => Guard(() =>
    {
        if (SelectedConfiguration is not { } current || SelectedUid is null) return;
        var name = PromptDialog.Prompt("请输入新的配置名称。", "重命名配置", current.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == current.Name) return;
        var updated = _plans.SaveOfflineConfiguration(SelectedUid, current.Id, name, null);
        RefreshConfigurations(updated.Id);
        Status = $"已重命名为「{updated.Name}」。";
    });

    [RelayCommand(CanExecute = nameof(HasConfiguration))]
    private void DeleteConfiguration() => Guard(() =>
    {
        if (SelectedConfiguration is not { } current || SelectedUid is null) return;
        if (ThemedMessageBox.Show($"删除可复用配置「{current.Name}」？当前日期的任务安排会保留。",
                "删除配置", MessageBoxButton.YesNo, ThemedMessageBox.MessageBoxIcon.Question) != MessageBoxResult.Yes) return;
        _plans.DeleteOfflineConfiguration(SelectedUid, current.Id);
        if (_appliedConfigurationId == current.Id) _appliedConfigurationId = null;
        RefreshConfigurations(null);
        MarkDirty();
        Status = $"已删除可复用配置「{current.Name}」。";
    });

    private void SetStart(string? stepId)
    {
        _nextStepId = stepId;
        foreach (var row in Steps)
            row.IsNextStep = row.StepId == stepId;
    }

    [RelayCommand]
    private void MarkStart(PlanStepRow? row)
    {
        if (row is null || !Steps.Contains(row)) return;
        if (!row.Enabled)
        {
            Status = "请先启用任务，再将它设为起点。";
            return;
        }
        SetStart(row.StepId);
        MarkConfigEdited();
        Status = $"已标记从「{row.DisplayName}」执行。";
    }

    [RelayCommand]
    private void ClearStart()
    {
        if (_nextStepId is null) return;
        SetStart(null);
        MarkConfigEdited();
        Status = "已清除起点标记。";
    }

    [RelayCommand]
    private void PreviewExecution()
    {
        if (!OfflinePreview || !EnsureCurrentSelection()) return;
        var steps = PlanService.OfflineExecutionPreview(Steps.Select(row => row.Value).ToArray(), _nextStepId);
        var message = steps.Length == 0 ? "当前没有可演练的启用任务。" :
            string.Join("\n", steps.Select((step, index) => $"{index + 1}. {step.DisplayName}"));
        ThemedMessageBox.Show(message, "离线执行顺序");
    }

    private void MarkConfigEdited()
    {
        _unsavedConfigEdits = true;
        MarkDirty();
    }
}
