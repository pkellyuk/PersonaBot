using Avalonia.Controls;

namespace Automaton.UI.Views;

public partial class ToolCallDetailWindow : Window
{
    public ToolCallDetailWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnClosed(e);
    }
}
