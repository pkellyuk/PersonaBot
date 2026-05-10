using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

public partial class QuestionDialogOptionViewModel : ObservableObject
{
    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string? _markdown;

    [ObservableProperty]
    private bool _isSelected;
}
