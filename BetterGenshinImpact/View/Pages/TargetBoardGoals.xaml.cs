using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace BetterGenshinImpact.View.Pages;

public partial class TargetBoardGoals : UserControl
{
    public TargetBoardGoals() => InitializeComponent();

    private void GoalEditorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement editor)
            editor.Dispatcher.BeginInvoke(() =>
            {
                if (editor.IsVisible) editor.BringIntoView();
            }, DispatcherPriority.Loaded);
    }
}
