using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.ViewModel.Pages;

public partial class AgentConnectPageViewModel : ViewModel
{
    private readonly IConfigService _configService;
    private readonly AgentClientConfigService _clientConfigService;
    private readonly InstanceService _instanceService;
    private readonly ISnackbarService _snackbarService;

    public AllConfig Config { get; }
    public AgentSettingsLogViewModel SettingsLog { get; }

    [ObservableProperty] private string _permissionStatus = "";
    [ObservableProperty] private string _startupAuthorizationStatus = "";
    [ObservableProperty] private bool _canEnableStartupAuthorization;
    [ObservableProperty] private bool _canRevokeStartupAuthorization;
    private readonly AgentRunService _runs;
    private readonly System.Windows.Threading.DispatcherTimer _permissionTimer = new()
        { Interval = TimeSpan.FromSeconds(1) };

    private void RefreshPermissions()
    {
        var access = Config.AgentAccessConfig;
        PermissionStatus = !access.Enabled
            ? $"AI 接入已关闭，当前有 {(_runs.HasActiveRun ? 1 : 0)} 项活动运行，可在本机看板停止。"
            : !access.AllowExecute ? "当前任务继续，AI 仍可查询和停止。" : "";
    }

    [ObservableProperty]
    private ObservableCollection<AgentClientProfile> _clientProfiles = [];

    [ObservableProperty]
    private AgentClientProfile? _selectedClientProfile;

    [ObservableProperty]
    private string _installRootPath = string.Empty;

    [ObservableProperty]
    private string _bridgeExecutablePath = string.Empty;

    [ObservableProperty]
    private string _skillsDirectoryPath = string.Empty;

    [ObservableProperty]
    private string _pipeName = string.Empty;

    [ObservableProperty]
    private string _bridgeFileStatusText = string.Empty;

    [ObservableProperty]
    private string _clientTargetStatusText = string.Empty;

    [ObservableProperty]
    private string _generatedConfigSnippet = string.Empty;

    [ObservableProperty]
    private bool _canWriteSelectedClient;

    [ObservableProperty]
    private bool _isTestingConnection;

    [ObservableProperty]
    private string _selfTestSummary = "验证随包桥接、主程序和技能入口。客户端需另开新会话验收。";

    [ObservableProperty]
    private string _selfTestDetail = string.Empty;

    public AgentConnectPageViewModel(
        IConfigService configService,
        AgentClientConfigService clientConfigService,
        InstanceService instanceService,
        ISnackbarService snackbarService,
        AgentRunService runs)
    {
        _configService = configService;
        _clientConfigService = clientConfigService;
        _instanceService = instanceService;
        _snackbarService = snackbarService;
        Config = _configService.Get();
        _runs = runs;
        SettingsLog = new AgentSettingsLogViewModel(
            () => Path.Combine(Global.StartUpPath, "User"),
            () => _configService as ConfigService,
            message => _snackbarService.Show("AI 设置修改记录", message, ControlAppearance.Secondary, null, TimeSpan.FromSeconds(4)));
        _permissionTimer.Tick += (_, _) => RefreshPermissions();
        RefreshMetadata();
        SettingsLog.Reload();
    }

    public override void OnNavigatedTo()
    {
        RefreshMetadata();
        RefreshPermissions();
        SettingsLog.Reload();
        _permissionTimer.Start();
        _ = RefreshStartupAuthorizationAsync();
    }

    public override void OnNavigatedFrom() => _permissionTimer.Stop();

    private async Task RefreshStartupAuthorizationAsync()
    {
        try
        {
            var inspection = await Task.Run(() => AgentStartupAuthorization.Inspect(Global.StartUpPath));
            CanEnableStartupAuthorization = inspection.CanEnable;
            CanRevokeStartupAuthorization = inspection.CanRevoke;
            StartupAuthorizationStatus = inspection.StatusMessage;
        }
        catch (Exception ex)
        {
            CanEnableStartupAuthorization = false;
            CanRevokeStartupAuthorization = false;
            StartupAuthorizationStatus = $"读取启动授权失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task EnableStartupAuthorizationAsync()
    {
        if (!CanEnableStartupAuthorization) return;
        if (await ThemedMessageBox.QuestionAsync("允许当前 Windows 用户通过 AI 桥接或专用快捷方式以管理员权限启动当前安装的 BetterGI.Modular？（将收紧本安装目录及程序文件的写权限。）",
                "开启免 UAC 启动", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxResult.No)
            != System.Windows.MessageBoxResult.Yes)
            return;

        await ChangeStartupAuthorizationAsync(() => AgentStartupAuthorization.Enable(Global.StartUpPath));
    }

    [RelayCommand]
    private async Task RevokeStartupAuthorizationAsync()
    {
        if (!CanRevokeStartupAuthorization) return;
        await ChangeStartupAuthorizationAsync(() => AgentStartupAuthorization.Disable(Global.StartUpPath));
    }

    private async Task ChangeStartupAuthorizationAsync(Action change)
    {
        CanEnableStartupAuthorization = CanRevokeStartupAuthorization = false;
        try
        {
            await Task.Run(change);
        }
        catch (Exception ex)
        {
            await ThemedMessageBox.ErrorAsync(ex.Message);
        }
        finally
        {
            await RefreshStartupAuthorizationAsync();
        }
    }

    partial void OnSelectedClientProfileChanged(AgentClientProfile? value)
    {
        if (value is null)
        {
            GeneratedConfigSnippet = string.Empty;
            ClientTargetStatusText = string.Empty;
            CanWriteSelectedClient = false;
            return;
        }

        if (!string.Equals(Config.AgentAccessConfig.SelectedClientId, value.Id, StringComparison.Ordinal))
        {
            Config.AgentAccessConfig.SelectedClientId = value.Id;
        }

        GeneratedConfigSnippet = _clientConfigService.GenerateSnippet(value.Id);
        CanWriteSelectedClient = value.CanWriteDirectly;

        if (!value.CanWriteDirectly)
        {
            ClientTargetStatusText = "手动接入 · " + value.Description;
        }
        else
        {
            var detectLabel = value.IsClientDetected ? "已找到配置目录" : "写入时将创建配置目录";
            var bindLabel = value.IsConfiguredForCurrentInstall ? "命令指向当前安装" : "未确认命令指向当前安装";
            ClientTargetStatusText = $"{value.Description}\n{detectLabel} · {bindLabel}\n目标文件：{value.ConfigFilePath}";
        }
    }

    [RelayCommand]
    private void RefreshMetadata()
    {
        InstallRootPath = _clientConfigService.GetInstallRoot();
        BridgeExecutablePath = _clientConfigService.GetBridgeExecutablePath();
        SkillsDirectoryPath = _clientConfigService.GetSkillsDirectoryPath();
        PipeName = _instanceService.Context.RootPipeName;

        var bridgeExists = File.Exists(BridgeExecutablePath);
        var skillExists = File.Exists(_clientConfigService.GetDispatchSkillFilePath());
        BridgeFileStatusText = bridgeExists && skillExists
            ? $"随包桥接与技能均已就绪（渠道：{BetterGiChannel.ChannelId}，进程 PID：{_instanceService.Context.ProcessId}）"
            : $"随包组件缺失：桥接={(bridgeExists ? "已存在" : "缺失")}，技能={(skillExists ? "已存在" : "缺失")}";

        var profiles = _clientConfigService.GetProfiles();
        var desiredId = SelectedClientProfile?.Id ?? Config.AgentAccessConfig.SelectedClientId;

        ClientProfiles = new ObservableCollection<AgentClientProfile>(profiles);
        SelectedClientProfile = ClientProfiles.FirstOrDefault(p =>
                                    string.Equals(p.Id, desiredId, StringComparison.OrdinalIgnoreCase))
                                ?? ClientProfiles.FirstOrDefault();
    }

    [RelayCommand]
    private void CopyConfigSnippet()
    {
        if (string.IsNullOrWhiteSpace(GeneratedConfigSnippet))
        {
            return;
        }

        Clipboard.SetDataObject(GeneratedConfigSnippet);
        _snackbarService.Show(
            "已复制配置片段",
            "按页面提示完成注册，再刷新客户端并用新会话验收。",
            ControlAppearance.Success,
            null,
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ApplyConfigToClientAsync()
    {
        if (SelectedClientProfile is null || !SelectedClientProfile.CanWriteDirectly)
        {
            return;
        }

        var result = _clientConfigService.WriteClientConfig(SelectedClientProfile.Id);
        RefreshMetadata();

        if (result.Success)
        {
            _snackbarService.Show(
                "客户端配置已写入",
                result.Message,
                ControlAppearance.Success,
                null,
                TimeSpan.FromSeconds(4));
        }
        else
        {
            await ThemedMessageBox.ErrorAsync(result.Message);
        }
    }

    [RelayCommand]
    private async Task RunSelfTestAsync()
    {
        if (IsTestingConnection)
        {
            return;
        }

        try
        {
            IsTestingConnection = true;
            SelfTestSummary = "正在拉起 BetterGI.McpBridge.exe 执行本机 MCP 握手与管道探测…";

            var result = await _clientConfigService.RunSelfTestAsync();
            SelfTestSummary = result.Summary;
            SelfTestDetail = result.DetailText;

            _snackbarService.Show(
                result.Success ? "本机桥接自检通过" : "本机桥接自检未通过",
                result.Summary,
                result.Success ? ControlAppearance.Success : ControlAppearance.Caution,
                null,
                TimeSpan.FromSeconds(4));
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    [RelayCommand]
    private void CopyDispatchPrompt()
    {
        Clipboard.SetDataObject(_clientConfigService.BuildConnectionPrompt());
        _snackbarService.Show("已复制新版接手指令", "请粘贴到已连接本机 MCP 的新会话中。",
            ControlAppearance.Info, null, TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private void CopyBridgePath()
    {
        Clipboard.SetDataObject(BridgeExecutablePath);
        _snackbarService.Show("已复制命令路径", BridgeExecutablePath, ControlAppearance.Info, null, TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task ExportSkillAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "bettergi-dispatch.zip",
            Filter = "ZIP (*.zip)|*.zip",
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            using var data = new MemoryStream();
            AgentClientConfigService.ExportSkill(data);
            File.WriteAllBytes(dialog.FileName, data.ToArray());
            _snackbarService.Show("技能入口已导出", "请按所选客户端的说明导入，再用新会话验收。",
                ControlAppearance.Success, null, TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            await ThemedMessageBox.ErrorAsync($"导出技能入口失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CopySkillPath()
    {
        var skillPath = _clientConfigService.GetDispatchSkillFilePath();
        Clipboard.SetDataObject(skillPath);
        _snackbarService.Show(
            "已复制随包技能路径",
            skillPath,
            ControlAppearance.Info,
            null,
            TimeSpan.FromSeconds(3));
    }

    [RelayCommand]
    private async Task OpenAutomationFolderAsync()
    {
        var automationDir = Path.Combine(InstallRootPath, BetterGiChannel.AutomationFolderName);
        if (!Directory.Exists(automationDir))
        {
            await ThemedMessageBox.WarningAsync($"目录尚未创建：{automationDir}");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = automationDir,
            UseShellExecute = true
        });
    }
}
