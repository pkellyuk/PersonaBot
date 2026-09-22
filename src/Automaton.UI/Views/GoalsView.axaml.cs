using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Automaton.Core.Services;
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

    // The card the armed press was on, so a move over another card cannot start a drag.
    private Border? _dragSource;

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
                // Don't trigger if clicking on a button. The drag state is cleared too: the
                // card still receives the moves that follow, and a drag started from an
                // earlier press's stale event - or none - crashed the app inside Avalonia.
                var source = e.Source as Control;
                while (source != null)
                {
                    if (source is Button)
                    {
                        ClearDragState("press was on a button");
                        return;
                    }
                    source = source.Parent as Control;
                }

                // Track drag start and store event args for drag
                _dragStartPoint = e.GetPosition(border);
                _storedPointerArgs = e;
                _dragSource = border;
                _draggedGoal = border.DataContext;
                _isDragging = false;
                AutomatonDebug.Log($"GoalsView.OnGoalCardPointerPressed: drag armed for goal {goal.Id}");

                // Open the edit dialog via ViewModel (embedded, mobile-friendly)
                _viewModel?.EditGoalCommand.Execute(goal);
            }
        }
    }

    private async void OnGoalCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
            return;

        // Only a drag armed by a press on this same card. A press on a button inside it, or
        // on another card, leaves nothing armed here.
        var pressed = _storedPointerArgs;
        if (pressed == null || !ReferenceEquals(_dragSource, border) || _isDragging)
            return;

        var currentPoint = e.GetPosition(border);
        var delta = currentPoint - _dragStartPoint;

        // Start drag if moved enough pixels
        if (Math.Abs(delta.X) <= 5 && Math.Abs(delta.Y) <= 5)
            return;

        _isDragging = true;
        AutomatonDebug.Log($"GoalsView.OnGoalCardPointerMoved: starting drag for goal {(_draggedGoal as ProjectGoal)?.Id}");

        // Start drag operation using Avalonia 12 DataTransfer API
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, "GoalCard");
        var data = new DataTransfer();
        data.Add(item);

        try
        {
            var effect = await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Move);
            AutomatonDebug.Log($"GoalsView.OnGoalCardPointerMoved: drag finished - effect={effect}");
        }
        catch (Exception ex)
        {
            // An async void handler: anything escaping here ends the app.
            AutomatonDebug.LogError($"GoalsView.OnGoalCardPointerMoved: drag failed - {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // The press that armed it is spent; the next drag needs a press of its own.
            _storedPointerArgs = null;
            _dragSource = null;
            _isDragging = false;
        }
    }

    private void ClearDragState(string reason)
    {
        if (_storedPointerArgs == null && _dragSource == null && _draggedGoal == null)
        {
            return;
        }

        _storedPointerArgs = null;
        _dragSource = null;
        _draggedGoal = null;
        _isDragging = false;
        AutomatonDebug.Log($"GoalsView.ClearDragState: {reason}");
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
