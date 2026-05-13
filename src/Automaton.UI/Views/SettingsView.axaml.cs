using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class SettingsView : UserControl
{
    private bool _enableDirtyTracking;

    public static readonly AvaloniaProperty<bool> UseCompactLayoutProperty =
        AvaloniaProperty.Register<SettingsView, bool>(nameof(UseCompactLayout));

    public static readonly AvaloniaProperty<bool> HideFontOptionsProperty =
        AvaloniaProperty.Register<SettingsView, bool>(nameof(HideFontOptions));

    public SettingsView()
    {
        InitializeComponent();

        AttachedToVisualTree += OnAttachedToVisualTree;

        AddHandler(TextBox.TextChangedEvent, OnAnySettingEdited, RoutingStrategies.Bubble);
        AddHandler(Avalonia.Controls.Primitives.ToggleButton.IsCheckedChangedEvent, OnAnySettingEdited, RoutingStrategies.Bubble);
        AddHandler(ComboBox.SelectionChangedEvent, OnAnySettingEdited, RoutingStrategies.Bubble);
    }

    public bool UseCompactLayout
    {
        get => (bool?)GetValue(UseCompactLayoutProperty) ?? false;
        set => SetValue(UseCompactLayoutProperty, value);
    }

    public bool HideFontOptions
    {
        get => (bool?)GetValue(HideFontOptionsProperty) ?? false;
        set => SetValue(HideFontOptionsProperty, value);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        Dispatcher.UIThread.Post(() => _enableDirtyTracking = true, DispatcherPriority.Background);
    }

    private void OnAnySettingEdited(object? sender, RoutedEventArgs e)
    {
        if (!_enableDirtyTracking || DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        if (e.Source is Avalonia.Visual sourceVisual &&
            sourceVisual.FindAncestorOfType<SettingsView>() != this)
        {
            return;
        }

        viewModel.MarkUnsavedChanges();
    }
}
