using System;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Windows;

public sealed record RemovedAccount(string Uid, string? Note)
{
    public string Label => $"{Note}  ·  UID {Uid}";
}

public sealed partial class ManagementCenterViewModel
{
    private ManagementOverview? _snapshot;
    internal ManagementOperations? Operations { get; init; }
    internal ConfigService? Config { get; init; }
    public InventoryBrowser Bag { get; } = new();
    public CharacterBrowser Library { get; } = new(plans);
    private SettingsChangeLog? _settingsLog;
    public SettingsChangeLog SettingsLog => _settingsLog ??= new(plans, () => Config, msg => Status = msg);
    public bool ShowingCharacters => Page == "characters";
    public bool ShowingTraining => Page == "training";
    public bool ShowingSettingsLog => Page == "settingsLog";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageTitle), nameof(ShowingAccounts), nameof(ShowingBag), nameof(ShowingOverview), nameof(ShowingCharacters), nameof(ShowingTraining), nameof(ShowingSettingsLog))]
    private string _page = "overview";
    public bool ShowingAccounts => Page == "accounts";
    public bool ShowingBag => Page == "bag";
    public bool ShowingOverview => Page == "overview";
    public bool HasSelection => Selected != null;
    public bool CanOperate => CanEdit && HasSelection;
    public string PageTitle => Page switch
    {
        "characters" => T("角色档案"),
        "training" => T("当前养成"),
        "bag" => T("背包库存"),
        "accounts" => T("账号管理"),
        "settingsLog" => T("AI 修改记录"),
        _ => T("账号总览")
    };

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRefresh), nameof(CanEdit)),
     NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _loading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRefresh), nameof(CanEdit)),
     NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(StopCommand))]
    private bool _running;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRefresh), nameof(CanEdit), nameof(CanBrowse)),
     NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _editing;
    public bool CanBrowse => !Editing;
    public bool CanRefresh => !Loading && !Editing && !Running;
    public bool CanEdit => CanRefresh && _snapshot != null;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _profileLabel = "";
    [ObservableProperty] private string _aliasText = "";
    [ObservableProperty] private string _batchLabel = "";
    [ObservableProperty] private RemovedAccount[] _removed = [];
    [ObservableProperty] private bool _adding;
    [ObservableProperty] private bool _confirmRemove;
    [ObservableProperty] private string _inputUid = "";
    [ObservableProperty] private string _inputNote = "";
    [ObservableProperty] private string _inputLogin = "";
    [ObservableProperty] private string _inputAliases = "";
    [ObservableProperty] private bool _inputBatch;

    partial void OnSelectedChanged(OverviewCard? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanOperate));
        ConfirmRemove = false;
        BindSelected();
    }

    partial void OnLoadingChanged(bool value) => OnPropertyChanged(nameof(CanOperate));
    partial void OnEditingChanged(bool value) => OnPropertyChanged(nameof(CanOperate));
    partial void OnRunningChanged(bool value) => OnPropertyChanged(nameof(CanOperate));

    private CenterAccount? Profile => _snapshot?.Roster.Entries.FirstOrDefault(x => x.Uid == Selected?.Uid && !x.Removed);

    private void BindSelected()
    {
        Bag.Bind(_snapshot?.Accounts.FirstOrDefault(x => x.Uid == Selected?.Uid));
        if (ShowingCharacters || ShowingTraining || Library.AccountId != Selected?.Uid)
            Library.Bind(ShowingCharacters || ShowingTraining ? Selected?.Uid : null);
        var entry = Profile;
        ProfileLabel = string.IsNullOrWhiteSpace(entry?.LoginLabel) ? T("未设置，自动切换不可用") : T("已设置，编辑时可查看");
        AliasText = entry?.Aliases.Length > 0 ? $"{entry.Aliases.Length} {T("个")}" : T("无");
        BatchLabel = entry?.IncludeInBatch == true ? T("已选入多号计划") : T("未选入多号计划");
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        if (Editing) return;
        Page = page;
        if (ShowingCharacters || ShowingTraining) Library.Bind(Selected?.Uid);
        if (ShowingSettingsLog) SettingsLog.Reload();
        ConfirmRemove = false;
    }

    [RelayCommand]
    private void Edit(string mode)
    {
        if (!CanEdit) return;
        var entry = mode == "new" ? null : Profile;
        if (mode != "new" && entry == null) return;
        Adding = entry == null;
        InputUid = entry?.Uid ?? "";
        InputNote = entry?.Note ?? "";
        InputLogin = entry?.LoginLabel ?? "";
        InputAliases = string.Join(Environment.NewLine, entry?.Aliases ?? []);
        InputBatch = entry?.IncludeInBatch == true;
        ConfirmRemove = false;
        Editing = true;
        Notice = "";
    }

    [RelayCommand]
    private void CancelEdit()
    {
        Editing = false;
        ConfirmRemove = false;
        Notice = "";
    }

    [RelayCommand]
    private async Task SaveAccountAsync()
    {
        if (!Editing || Loading || Running || _snapshot == null) return;
        var uid = Adding ? InputUid.Trim() : Selected!.Uid;
        var entry = new CenterAccount(uid, InputNote, InputLogin,
            InputAliases.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            IncludeInBatch: InputBatch);
        await ChangeAsync(version => _registry.Save(version, entry, Adding), uid, T("管理中心账号已保存。"));
    }

    [RelayCommand]
    private async Task ChangeAccountAsync(string action)
    {
        if (!CanEdit || Selected == null) return;
        var uid = Selected.Uid;
        switch (action)
        {
            case "ask": ConfirmRemove = true; return;
            case "remove" when ConfirmRemove:
                await ChangeAsync(v => _registry.SetRemoved(v, uid, true), null, T("已移除，库存与历史仍保留。"));
                break;
            case "up":
            case "down":
                await ChangeAsync(v => _registry.Move(v, uid, action == "up" ? -1 : 1), uid, T("账号顺序已更新。"));
                break;
        }
    }

    [RelayCommand]
    private async Task RestoreAsync(string uid)
    {
        if (!CanEdit) return;
        await ChangeAsync(v => _registry.SetRemoved(v, uid, false), uid, T("已恢复账号，未自动加入多号计划。"));
    }

    private async Task ChangeAsync(Action<string> change, string? preferUid, string message)
    {
        try
        {
            if (Operations?.Busy == true) throw new InvalidOperationException(T("任务运行期间无法修改账号。"));
            change(_snapshot!.Roster.Version);
            Editing = false;
            ConfirmRemove = false;
            await LoadAsync(preferUid);
            Notice = _snapshot != null ? message : T("已保存，但重新读取失败，请刷新。");
        }
        catch (Exception ex) { Notice = ex.Message; }
    }

    [RelayCommand]
    private async Task RunAsync(string action)
    {
        if (!CanEdit || Selected == null || _snapshot == null) return;
        if (Operations == null) { Notice = T("当前为离线预览，无法执行游戏操作。"); return; }
        var target = Selected;
        try
        {
            ConfirmRemove = false;
            Running = true;
            Operations.Start(action, target.Uid, _snapshot.Roster.Version);
            while (true)
            {
                var run = Operations.Current ?? throw new InvalidOperationException(T("找不到本次运行记录。"));
                var label = action == "verify" ? T("当前游戏") : target.MaskedUid;
                Notice = $"{label}  ·  {run.TaskName}  ·  {RunLabel(run.State)}  {run.Message}";
                if (AgentRunStates.IsTerminal(run.State))
                {
                    if (run.State == AgentRunStates.Succeeded && action is "scan" or "switchScan" && run.ObservedUid is { } observed)
                        Notice += $"  ·  {T("实测 UID")} {observed}";
                    if (action is "scan" or "switchScan") await LoadAsync();
                    break;
                }
                await Task.Delay(600);
            }
        }
        catch (Exception ex) { Notice = ex.Message; }
        finally { Running = false; }
    }

    [RelayCommand(CanExecute = nameof(Running))]
    private async Task StopAsync()
    {
        try { if (Operations != null) await Operations.StopAsync(); }
        catch (Exception ex) { Notice = ex.Message; }
    }

    private static string RunLabel(string state) => T(state switch
    {
        "pending" => "等待执行", "starting" => "正在启动", "running" => "执行中", "succeeded" => "已完成",
        "failed" => "失败", "cancelled" => "已取消", "interrupted" => "中断", "stopping" => "正在停止",
        "skipped" => "已跳过", "not_run" => "未执行", _ => state
    });
}
