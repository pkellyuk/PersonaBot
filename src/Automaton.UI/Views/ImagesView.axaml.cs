using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Automaton.UI.Views;

/// <summary>The Images page. Behaviour lives in <see cref="ViewModels.ImagesViewModel"/>.</summary>
public partial class ImagesView : UserControl
{
    public ImagesView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
