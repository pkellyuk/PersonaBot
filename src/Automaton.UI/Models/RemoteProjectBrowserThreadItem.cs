using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

public partial class RemoteProjectBrowserThreadItem : ObservableObject
{
    [ObservableProperty]
    private string _id = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _lastModifiedAt = string.Empty;

    [ObservableProperty]
    private bool _automationEnabled;
}
