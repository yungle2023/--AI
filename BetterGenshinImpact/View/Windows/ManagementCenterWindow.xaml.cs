using System.Windows;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Windows;

namespace BetterGenshinImpact.View.Windows;

public partial class ManagementCenterWindow
{
    public ManagementCenterWindow(ManagementCenterViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => viewModel.RefreshCommand.Execute(null);
    }
}

/// <summary>只在主界面线程打开。关窗后释放该窗口和它的只读快照。</summary>
public sealed class ManagementCenterLauncher(PlanService plans)
{
    private ManagementCenterWindow? _window;

    public void Open()
    {
        if (_window is null)
        {
            var window = new ManagementCenterWindow(new ManagementCenterViewModel(plans));
            window.Closed += (_, _) => _window = null;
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
