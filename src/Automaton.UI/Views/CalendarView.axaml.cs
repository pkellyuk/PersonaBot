using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;

namespace Automaton.UI.Views;

public partial class CalendarView : UserControl
{
    private const double CompactWidth = 720;
    private bool _isCompact;

    public CalendarView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var compact = Bounds.Width > 0 && Bounds.Width < CompactWidth;
        if (compact == _isCompact)
        {
            UpdateEditorViewport();
            return;
        }

        _isCompact = compact;
        ApplyResponsiveLayout(compact);
        UpdateEditorViewport();
    }

    private void ApplyResponsiveLayout(bool compact)
    {
        if (compact)
        {
            MainContentGrid.ColumnDefinitions = new ColumnDefinitions("*");
            MainContentGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
            MainContentGrid.Margin = new Thickness(10);

            LeftPanelGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto");
            Grid.SetColumn(LeftPanelGrid, 0);
            Grid.SetRow(LeftPanelGrid, 1);

            Grid.SetColumn(SelectedDateTasksPanel, 0);
            Grid.SetRow(SelectedDateTasksPanel, 2);
            SelectedDateTasksPanel.Margin = new Thickness(0, 10, 0, 0);

            UpcomingSummaryBorder.MaxHeight = 180;

            EditorCard.Width = double.NaN;
            EditorCard.MaxWidth = double.PositiveInfinity;
            EditorCard.HorizontalAlignment = HorizontalAlignment.Stretch;
            EditorCard.VerticalAlignment = VerticalAlignment.Top;
            EditorCard.Padding = new Thickness(16);

            EditorDateTimeGrid.ColumnDefinitions = new ColumnDefinitions("*");
            EditorDateTimeGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto");
            EditorDateTimeGrid.ColumnSpacing = 0;

            Grid.SetRow(EditorDateLabel, 0);
            Grid.SetColumn(EditorDateLabel, 0);
            Grid.SetRow(EditorDatePickerBorder, 1);
            Grid.SetColumn(EditorDatePickerBorder, 0);
            Grid.SetRow(EditorTimeLabel, 2);
            Grid.SetColumn(EditorTimeLabel, 0);
            Grid.SetRow(EditorTimePickerBorder, 3);
            Grid.SetColumn(EditorTimePickerBorder, 0);
            Grid.SetRow(EditorRecurringCheckBox, 4);
            Grid.SetColumn(EditorRecurringCheckBox, 0);
            Grid.SetColumnSpan(EditorRecurringCheckBox, 1);
            Grid.SetRow(EditorRepeatPanel, 5);
            Grid.SetColumn(EditorRepeatPanel, 0);
            Grid.SetRow(EditorEndPanel, 6);
            Grid.SetColumn(EditorEndPanel, 0);
        }
        else
        {
            MainContentGrid.ColumnDefinitions = new ColumnDefinitions("320,*");
            MainContentGrid.RowDefinitions = new RowDefinitions("Auto,*");
            MainContentGrid.Margin = new Thickness(15);

            LeftPanelGrid.RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto");
            Grid.SetColumn(LeftPanelGrid, 0);
            Grid.SetRow(LeftPanelGrid, 1);

            Grid.SetColumn(SelectedDateTasksPanel, 1);
            Grid.SetRow(SelectedDateTasksPanel, 1);
            SelectedDateTasksPanel.Margin = new Thickness(10, 0, 0, 0);

            UpcomingSummaryBorder.MaxHeight = double.PositiveInfinity;

            EditorCard.Width = 620;
            EditorCard.MaxWidth = 720;
            EditorCard.HorizontalAlignment = HorizontalAlignment.Center;
            EditorCard.VerticalAlignment = VerticalAlignment.Center;
            EditorCard.Padding = new Thickness(24);

            EditorDateTimeGrid.ColumnDefinitions = new ColumnDefinitions("2*,*");
            EditorDateTimeGrid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto");
            EditorDateTimeGrid.ColumnSpacing = 16;

            Grid.SetRow(EditorDateLabel, 0);
            Grid.SetColumn(EditorDateLabel, 0);
            Grid.SetRow(EditorTimeLabel, 0);
            Grid.SetColumn(EditorTimeLabel, 1);
            Grid.SetRow(EditorDatePickerBorder, 1);
            Grid.SetColumn(EditorDatePickerBorder, 0);
            Grid.SetRow(EditorTimePickerBorder, 1);
            Grid.SetColumn(EditorTimePickerBorder, 1);
            Grid.SetRow(EditorRecurringCheckBox, 2);
            Grid.SetColumn(EditorRecurringCheckBox, 0);
            Grid.SetColumnSpan(EditorRecurringCheckBox, 2);
            Grid.SetRow(EditorRepeatPanel, 3);
            Grid.SetColumn(EditorRepeatPanel, 0);
            Grid.SetRow(EditorEndPanel, 3);
            Grid.SetColumn(EditorEndPanel, 1);
        }
    }

    private void UpdateEditorViewport()
    {
        if (Bounds.Height <= 0)
        {
            return;
        }

        EditorScrollViewer.MaxHeight = Math.Max(280, Bounds.Height - 24);
    }
}
