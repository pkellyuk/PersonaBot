using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Automaton.UI.Views;

/// <summary>
/// Host for the Models section. All behaviour lives in
/// <see cref="ViewModels.ModelStudioViewModel"/>; this is the view and nothing else.
/// </summary>
public partial class ModelStudioView : UserControl
{
    public ModelStudioView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
