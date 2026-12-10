using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.View.Windows;
using BetterGenshinImpact.ViewModel.Pages.View;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class TargetBoardViewModel
{
    private AutoFightViewModel? _stepStrategies;
    private bool _settingSelection;
    private bool _loadingRows;

    public bool OfflinePreview => _runs is null;
    public bool IsLive => !OfflinePreview;
    public string PageTitle => Editing ? "每日编排" : "目标看板";

    private void InitializeStepEditor()
    {
        _stepStrategies = new AutoFightViewModel(ConfigService.Config ?? new AllConfig());
    }

    internal void OpenOfflinePreview()
    {
        OnNavigatedTo();
        Open(Overview.FirstOrDefault());
    }

    partial void OnEditingChanged(bool value) => OnPropertyChanged(nameof(PageTitle));

    partial void OnSelectedUidChanged(string? value) => SwitchAccountOrDate();
    partial void OnSelectedDateChanged(DateTime? value) => SwitchAccountOrDate();

    private void SetSelection(string uid, DateTime date)
    {
        _settingSelection = true;
        try
        {
            SelectedUid = uid;
            SelectedDate = date;
        }
        finally { _settingSelection = false; }
    }

    private void SwitchAccountOrDate()
    {
        if (_settingSelection || !Editing || _planId is null || SelectedUid is null) return;

        var loaded = _planId.Split('/');
        var loadedDay = DateTime.ParseExact(loaded[1], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (SelectedDate is null)
        {
            SetSelection(loaded[0], loadedDay);
            return;
        }
        if (SelectedUid == loaded[0] && SelectedDate.Value.Date == loadedDay.Date) return;

        var requestedUid = SelectedUid;
        var requestedDay = SelectedDate.Value;

        if (OfflinePreview)
        {
            // Keep the offline Yes/No/Cancel save prompt.
            SetSelection(loaded[0], loadedDay);
            if (Dirty)
            {
                var answer = ThemedMessageBox.Show("保存当前安排的改动后切换？", "切换账号或日期",
                    MessageBoxButton.YesNoCancel, ThemedMessageBox.MessageBoxIcon.Question);
                if (answer == MessageBoxResult.Cancel) return;
                if (answer == MessageBoxResult.Yes)
                {
                    Save();
                    if (Dirty) return;
                }
            }

            SetSelection(requestedUid, requestedDay);
            Guard(Load);
            if (_planId == $"{requestedUid}/{Day}") Status = "";
            else SetSelection(loaded[0], loadedDay);
            return;
        }

        // Live board (4A-R4): discard draft or roll selection back; then Load.
        SetSelection(loaded[0], loadedDay);
        if (!DiscardDraft()) return;
        SetSelection(requestedUid, requestedDay);
        Guard(Load);
        if (_planId == $"{requestedUid}/{_plans.Day(Day)}") Status = "";
        else SetSelection(loaded[0], loadedDay);
    }

}

public sealed partial class PlanStepRow
{
    private bool _settingsChanged;
    public OfflineBoardSettings? Config { get; }
    public OneDragonFlowConfig? SelectedConfig => Config?.OneDragon;
    public AutoFightViewModel? AutoFightViewModel { get; }
    public ICommand? StrategyDropDownOpenedCommand => AutoFightViewModel?.StrategyDropDownOpenedCommand;
    public bool HasSettingsPanel => _step.DriverType == PlanService.Builtin && OfflineBoardSettings.HasEditor(EntryRef);
    public bool HasEditor => Config is not null;
    public string Section => HasSettingsPanel ? EntryRef : "none";
    public bool HasNoEditor => !HasSettingsPanel;
    public string StepId => _step.StepId;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _isNextStep;
    public string PreviewDescription => _step.DriverType == PlanService.Group ? "执行参数由该配置组提供。" : "此步骤没有可编辑的设置。";
    public string SettingsSummary => Config?.Summary(EntryRef) ?? Kind;

    [RelayCommand]
    private void ResetAutoBossCompletedRunCount()
    {
        if (SelectedConfig is not null)
            SelectedConfig.AutoBossCompletedRunCount = 0;
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        _settingsChanged = true;
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ParameterSource));
        OnPropertyChanged(nameof(SettingsSummary));
    }
}
