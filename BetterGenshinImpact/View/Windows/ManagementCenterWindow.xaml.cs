using System.Windows;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Windows;

namespace BetterGenshinImpact.View.Windows;

public partial class ManagementCenterWindow
{
    public ManagementCenterWindow(ManagementCenterViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (viewModel.RefreshCommand.CanExecute(null)) viewModel.RefreshCommand.Execute(null);
        };
    }
}

/// <summary>关窗不取消已提交的任务；重新打开时仍可查看和停止本窗口发起的运行。</summary>
public sealed class ManagementCenterLauncher(PlanService plans, AgentRunService? runs = null, ConfigService? config = null)
{
    private ManagementCenterWindow? _window;
    private ManagementCenterViewModel? _session;

    public void Open()
    {
        if (_window is null)
        {
            _session ??= new ManagementCenterViewModel(plans)
            {
                Config = config,
                Operations = runs != null && config != null ? new ManagementOperations(plans, runs, config.CaptureFrozenConfig) : null
            };
            var window = new ManagementCenterWindow(_session);
            window.Closed += (_, _) =>
            {
                _window = null;
                if (!_session.Running) _session = null;
            };
            _window = window;
            window.Show();
            return;
        }
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        if (_window.DataContext is ManagementCenterViewModel vm && vm.RefreshCommand.CanExecute(null))
            vm.RefreshCommand.Execute(null);
    }
}
