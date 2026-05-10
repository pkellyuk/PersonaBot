using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class GoalEditorDialog : UserControl
{
    public GoalEditorDialog()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        // Navigate up to find the GoalsViewModel
        var parent = this.Parent;
        while (parent != null)
        {
            if (parent.DataContext is GoalsViewModel vm)
            {
                vm.CancelGoalEditCommand.Execute(null);
                return;
            }
            parent = parent.Parent;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        // Navigate up to find the GoalsViewModel
        var parent = this.Parent;
        while (parent != null)
        {
            if (parent.DataContext is GoalsViewModel vm)
            {
                vm.SaveGoalCommand.Execute(null);
                return;
            }
            parent = parent.Parent;
        }
    }
}
