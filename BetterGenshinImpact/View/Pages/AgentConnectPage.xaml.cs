using System.Windows.Controls;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Pages;

public partial class AgentConnectPage : Page
{
    private AgentConnectPageViewModel ViewModel { get; }

    public AgentConnectPage(AgentConnectPageViewModel viewModel)
    {
        DataContext = ViewModel = viewModel;
        InitializeComponent();
    }
}
