using Avalonia.Controls;
using Avalonia.Interactivity;
using Button = Avalonia.Controls.Button;

namespace Automaton.UI.Views;

public partial class GoalDetailDialog : UserControl
{
    public static readonly RoutedEvent CloseRequestedEvent =
        RoutedEvent.Register<RoutedEventArgs>("CloseRequested", RoutingStrategies.Bubble, typeof(GoalDetailDialog));

    public event EventHandler? CloseRequested
    {
        add => AddHandler(CloseRequestedEvent, value!);
        remove => RemoveHandler(CloseRequestedEvent, value!);
    }

    public GoalDetailDialog()
    {
        InitializeComponent();

        if (this.FindControl<Button>("CloseButton") is Button closeButton)
        {
            closeButton.Click += OnCloseClick;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(CloseRequestedEvent));
    }
}