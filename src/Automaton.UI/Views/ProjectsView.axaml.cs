using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Automaton.UI.Models;
using Automaton.UI.ViewModels;
using System;

namespace Automaton.UI.Views;

/// <summary>
/// Projects view - displays list of project folders and their chat threads
/// </summary>
public partial class ProjectsView : UserControl
{
    private bool _storageProviderSet = false;

    public ProjectsView()
    {
        InitializeComponent();

        // Set the window reference on the ViewModel so it can show folder dialogs
        // Use DataContextChanged to ensure we catch when the DataContext is set
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    /// <summary>
    /// Handles tap on the project header to toggle expansion on mobile/Android
    /// where the Expander control's built-in mouse click handling doesn't work with touch.
    /// </summary>
    private void OnProjectHeaderTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control control)
        {
            var project = control.DataContext as Project;
            if (project != null)
            {
                project.IsExpanded = !project.IsExpanded;
                e.Handled = true;
            }
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        Console.WriteLine("[ProjectsView] DataContextChanged");
        TrySetStorageProvider();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Console.WriteLine("[ProjectsView] OnLoaded");
        TrySetStorageProvider();
    }

    private void TrySetStorageProvider()
    {
        // Only set once
        if (_storageProviderSet)
        {
            return;
        }

        if (DataContext is not ProjectsViewModel viewModel)
        {
            Console.WriteLine($"[ProjectsView] DataContext is not ProjectsViewModel, it's: {DataContext?.GetType().Name ?? "null"}");
            return;
        }

        Console.WriteLine("[ProjectsView] DataContext is ProjectsViewModel, trying to set storage provider");

        var topLevel = TopLevel.GetTopLevel(this);
        Console.WriteLine($"[ProjectsView] TopLevel is null: {topLevel == null}");

        if (topLevel != null)
        {
            Console.WriteLine($"[ProjectsView] TopLevel type: {topLevel.GetType().Name}");

            if (topLevel is Window window)
            {
                viewModel.SetWindow(window);
                Console.WriteLine("[ProjectsView] Set Window on ProjectsViewModel");
                _storageProviderSet = true;
            }
            else
            {
                // For mobile platforms, TopLevel might not be a Window but still has StorageProvider
                viewModel.SetControl(this);
                Console.WriteLine("[ProjectsView] Set Control on ProjectsViewModel");
                _storageProviderSet = true;
            }
        }
        else
        {
            Console.WriteLine("[ProjectsView] TopLevel is null");
            // Still set the control so GetStorageProvider can try TopLevel.GetTopLevel later
            viewModel.SetControl(this);
            Console.WriteLine("[ProjectsView] Set Control anyway (TopLevel was null)");
            _storageProviderSet = true;
        }
    }
}
