using System.ComponentModel;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Automaton.UI.Views;

/// <summary>
/// Calendar screen: agenda/month list on the left, details pane on the right. The code-behind only
/// does what XAML cannot: activate/deactivate the view model with the visual tree, switch to a
/// single-pane layout on narrow windows, focus the editor, and close panes on Escape.
/// </summary>
public partial class CalendarView : UserControl
{
    private const double NarrowWidth = 1000;
    private CalendarViewModel? _vm;

    public CalendarView()
    {
        AvaloniaXamlLoader.Load(this);
        AttachedToVisualTree += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => Unbind();
        DataContextChanged += (_, _) => Bind();
        SizeChanged += (_, _) => LayoutPanes();
        KeyDown += OnKeyDown;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _vm == null)
        {
            return;
        }

        if (_vm.ShowTaskEditor)
        {
            _vm.CloseEditorCommand.Execute(null);
        }
        else if (_vm.ShowNextEditor)
        {
            _vm.CloseNextEditorCommand.Execute(null);
        }
        else
        {
            _vm.CloseDetailsCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void Bind()
    {
        Unbind();
        _vm = DataContext as CalendarViewModel;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.Activate();
        }

        LayoutPanes();
    }

    private void Unbind()
    {
        if (_vm == null)
        {
            return;
        }

        _vm.PropertyChanged -= OnViewModelChanged;
        _vm.Deactivate();
        _vm = null;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CalendarViewModel.HasSelection))
        {
            LayoutPanes();
        }

        if (e.PropertyName == nameof(CalendarViewModel.ShowTaskEditor) && _vm?.ShowTaskEditor == true)
        {
            Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("TitleField")?.Focus());
        }
    }

    private void LayoutPanes()
    {
        var grid = this.FindControl<Grid>("WorkspaceGrid");
        var agenda = this.FindControl<Grid>("AgendaPane");
        var details = this.FindControl<Border>("DetailsPane");
        if (grid == null || agenda == null || details == null)
        {
            AutomatonDebug.LogWarning("CalendarView.LayoutPanes: pane controls not found");
            return;
        }

        var narrow = Bounds.Width < NarrowWidth;
        var selected = _vm?.HasSelection == true;
        grid.ColumnDefinitions = new ColumnDefinitions(!narrow && selected ? "*,420" : "*");
        Grid.SetColumn(details, !narrow && selected ? 1 : 0);
        agenda.IsVisible = !narrow || !selected;
    }
}
