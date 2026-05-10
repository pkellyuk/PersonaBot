using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Automaton.UI.ViewModels;
using Button = Avalonia.Controls.Button;

namespace Automaton.UI.Views;

public partial class GoalsView : UserControl
{
    private Point _dragStartPoint;
    private bool _isDragging;
    private GoalsViewModel? _viewModel;
    private PointerPressedEventArgs? _storedPointerArgs;

    // Static field to pass data during drag-drop (Avalonia 12 DataTransfer doesn't support custom objects directly)
    private static object? _draggedGoal;

    public GoalsView()
    {
        InitializeComponent();

        // Subscribe to events after DataContext is set
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        // Subscribe to new ViewModel
        if (DataContext is GoalsViewModel vm)
        {
            _viewModel = vm;
        }
    }

    private void OnGoalCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border border && border.DataContext is ProjectGoal goal)
        {
            // Handle right-click to show context menu
            if (e.GetCurrentPoint(border).Properties.IsRightButtonPressed)
            {
                // Open context menu on right-click
                if (border.ContextMenu is ContextMenu contextMenu)
                {
                    contextMenu.Open(border);
                    e.Handled = true;
                }
                return;
            }

            // Check if it's a left click and not on a button
            if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
            {
                // Don't trigger if clicking on a button
                var source = e.Source as Control;
                while (source != null)
                {
                    if (source is Button)
                        return;
                    source = source.Parent as Control;
                }

                // Track drag start and store event args for drag
                _dragStartPoint = e.GetPosition(border);
                _storedPointerArgs = e;
                _draggedGoal = border.DataContext;
                _isDragging = false;

                // Open the edit dialog via ViewModel (embedded, mobile-friendly)
                _viewModel?.EditGoalCommand.Execute(goal);
            }
        }
    }

    private void OnGoalCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
            return;

        var currentPoint = e.GetPosition(border);
        var delta = currentPoint - _dragStartPoint;

        // Start drag if moved enough pixels
        if (!_isDragging && (Math.Abs(delta.X) > 5 || Math.Abs(delta.Y) > 5))
        {
            _isDragging = true;

            // Start drag operation using Avalonia 12 DataTransfer API
            var item = new DataTransferItem();
            item.Set(DataFormat.Text, "GoalCard");
            var data = new DataTransfer();
            data.Add(item);

            DragDrop.DoDragDropAsync(_storedPointerArgs!, data, DragDropEffects.Move);
        }
    }

    private void OnColumnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnColumnDragEnter(object? sender, DragEventArgs e)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            scrollViewer.Background = new SolidColorBrush(Color.Parse("#2d3748"));
        }
    }

    private void OnColumnDragLeave(object? sender, DragEventArgs e)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            scrollViewer.Background = Avalonia.Media.Brushes.Transparent;
        }
    }

    private async void OnColumnDrop(object? sender, DragEventArgs e)
    {
        // Reset background
        if (sender is ScrollViewer scrollViewer)
        {
            scrollViewer.Background = Avalonia.Media.Brushes.Transparent;
        }

        // Get the column name from the ScrollViewer name
        var columnName = sender is ScrollViewer sv ? GetColumnName(sv) : "Backlog";

        // Get the dropped data - Avalonia 12 uses DataTransfer
        var dataTransfer = e.DataTransfer;
        if (dataTransfer != null && dataTransfer.Contains(DataFormat.Text) && _draggedGoal is ProjectGoal goal && DataContext is GoalsViewModel viewModel)
        {
            // Determine source column from goal status
            var sourceColumn = goal.Status.ToString();
            await viewModel.MoveGoalToColumnAsync(goal, sourceColumn, columnName);
        }

        _draggedGoal = null;
        e.Handled = true;
    }

    private static string GetColumnName(ScrollViewer scrollViewer)
    {
        return scrollViewer.Name switch
        {
            "BacklogColumnDropZone" => "Backlog",
            "ActiveColumnDropZone" => "Active",
            "BlockedColumnDropZone" => "Blocked",
            "CompletedColumnDropZone" => "Completed",
            _ => "Backlog"
        };
    }
}
