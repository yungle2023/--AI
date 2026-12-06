using System.Linq;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.Service.Agent;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Pages;

public partial class TargetBoardPage : Page
{
    private readonly TargetBoardViewModel _viewModel;

    public TargetBoardPage(TargetBoardViewModel viewModel)
    {
        DataContext = _viewModel = viewModel;
        InitializeComponent();
    }

    private void AddEntries_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.RefreshEntries();
        TaskChoices.ItemsSource = _viewModel.Entries.Select(entry => new EntryOption(entry)).ToArray();
        AddTaskPopup.IsOpen = true;
    }

    private void ConfirmEntries_Click(object sender, RoutedEventArgs e)
    {
        if (TaskChoices.ItemsSource is not EntryOption[] options) return;
        var selected = options.Where(option => option.IsChecked).Select(option => option.Entry).ToArray();
        if (selected.Length == 0) return;
        _viewModel.AddEntries(selected);
        AddTaskPopup.IsOpen = false;
    }

    private void CancelEntries_Click(object sender, RoutedEventArgs e) => AddTaskPopup.IsOpen = false;

    private sealed class EntryOption(AgentPlanEntry entry)
    {
        public AgentPlanEntry Entry { get; } = entry;
        public bool IsChecked { get; set; }
        public string Label => Entry.DriverType == PlanService.Group ? $"{Entry.DisplayName}（脚本配置组）" : Entry.DisplayName;
    }
}