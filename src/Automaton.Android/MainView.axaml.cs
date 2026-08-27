using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.ViewModels;
using Automaton.UI.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Automaton.Android;

public partial class MainView : UserControl
{
    private MainWindowViewModel? _attachedViewModel;
    private EventHandler? _scrollRequestHandler;
    private ChatView? _chatView;
    private ObservableCollection<MenuItemModel>? _attachedMenuItems;
    private readonly Dictionary<MenuItemModel, PathIcon> _spinnerIcons = new();
    private readonly Dictionary<MenuItemModel, DispatcherTimer> _spinnerTimers = new();
    private MenuItemModel? _lastTappedMenuItem;
    private DateTime _lastTappedAtUtc;
    private bool _providerShareDialogOpen;

    public MainView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;

        if (NavigationTree != null)
        {
            NavigationTree.AddHandler(InputElement.TappedEvent, OnNavigationTreeTapped, RoutingStrategies.Bubble, handledEventsToo: true);
            NavigationTree.AddHandler(PointerPressedEvent, OnNavigationTreePointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            NavigationTree.AddHandler(PointerReleasedEvent, OnNavigationTreePointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        }
        
        // Set up context menu for tree view
        if (NavigationTree?.ContextMenu != null)
        {
            NavigationTree.ContextMenu.Opening += OnContextMenuOpening;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedViewModel != null)
        {
            if (_scrollRequestHandler != null)
            {
                _attachedViewModel.RequestScrollToBottom -= _scrollRequestHandler;
                _scrollRequestHandler = null;
            }
            _attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            DetachFromMenuItems();
            _attachedViewModel = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _attachedViewModel = vm;
            _scrollRequestHandler = OnRequestScrollToBottom;
            vm.RequestScrollToBottom += _scrollRequestHandler;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            AttachToMenuItems(vm.MenuItems);
            UpdatePaneWidth();
            
            // Set the window reference on ProjectsViewModel for folder picker support on Android
            // On mobile, we use TopLevel.GetTopLevel() to get the window-like context
            if (vm.ProjectsViewModel != null)
            {
                Console.WriteLine("[MainView] ProjectsViewModel found, checking TopLevel");
                var topLevel = TopLevel.GetTopLevel(this);
                Console.WriteLine($"[MainView] TopLevel is null: {topLevel == null}");
                if (topLevel != null)
                {
                    Console.WriteLine($"[MainView] TopLevel type: {topLevel.GetType().Name}");
                }
                
                if (topLevel is Window window)
                {
                    vm.ProjectsViewModel.SetWindow(window);
                    Console.WriteLine("[MainView] Set window on ProjectsViewModel for folder picker");
                }
                else if (topLevel != null)
                {
                    // For Android, TopLevel might not be a Window but it should support StorageProvider
                    // Use SetControl to allow the ViewModel to get StorageProvider via TopLevel.GetTopLevel()
                    try
                    {
                        vm.ProjectsViewModel.SetControl(this);
                        Console.WriteLine("[MainView] Set control on ProjectsViewModel for folder picker");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[MainView] Could not set control on ProjectsViewModel: {ex.Message}");
                    }
                }
            }
            else
            {
                Console.WriteLine("[MainView] ProjectsViewModel is null");
            }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsPaneOpen))
        {
            UpdatePaneWidth();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedMenuItem))
        {
            var selectedItem = _attachedViewModel?.SelectedMenuItem;
            AutomatonDebug.Log($"[MainView] SelectedMenuItem changed: label={selectedItem?.Label ?? "(null)"}, viewType={selectedItem?.ViewType ?? "(null)"}, effectiveViewType={selectedItem?.EffectiveViewType ?? "(null)"}, hasDevice={selectedItem?.Device != null}");
            SyncTreeSelection();
            RefreshProcessingAnimations();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsProcessing))
        {
            UpdateActiveSessionSpinner();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.MenuItems) && _attachedViewModel != null)
        {
            DetachFromMenuItems();
            AttachToMenuItems(_attachedViewModel.MenuItems);
            SyncTreeSelection();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.ShowProviderShareNotification) &&
                 _attachedViewModel?.ShowProviderShareNotification == true)
        {
            ShowNativeProviderShareDialog();
        }
    }

    private void AttachToMenuItems(ObservableCollection<MenuItemModel> menuItems)
    {
        _attachedMenuItems = menuItems;
        _attachedMenuItems.CollectionChanged += OnMenuItemsCollectionChanged;
        SubscribeToMenuItemProcessingChanges(menuItems);
        RefreshProcessingAnimations();
    }

    private void DetachFromMenuItems()
    {
        if (_attachedMenuItems == null)
        {
            return;
        }

        _attachedMenuItems.CollectionChanged -= OnMenuItemsCollectionChanged;
        UnsubscribeFromMenuItemProcessingChanges(_attachedMenuItems);
        _attachedMenuItems = null;
    }

    private void OnMenuItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (var menuItem in e.NewItems.Cast<MenuItemModel>().ToList())
            {
                menuItem.PropertyChanged += OnMenuItemProcessingPropertyChanged;
                SubscribeToMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }

        if (e.OldItems != null)
        {
            foreach (var menuItem in e.OldItems.Cast<MenuItemModel>().ToList())
            {
                menuItem.PropertyChanged -= OnMenuItemProcessingPropertyChanged;
                UnsubscribeFromMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }

        SyncTreeSelection();
        RefreshProcessingAnimations();
    }

    private void SubscribeToMenuItemProcessingChanges(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems.ToList())
        {
            menuItem.PropertyChanged += OnMenuItemProcessingPropertyChanged;

            if (menuItem.Children.Count > 0)
            {
                SubscribeToMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }
    }

    private void UnsubscribeFromMenuItemProcessingChanges(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems.ToList())
        {
            menuItem.PropertyChanged -= OnMenuItemProcessingPropertyChanged;
            StopSpinnerAnimation(menuItem);

            if (menuItem.Children.Count > 0)
            {
                UnsubscribeFromMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }
    }

    private void OnMenuItemProcessingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MenuItemModel menuItem ||
            e.PropertyName != nameof(MenuItemModel.IsProcessing))
        {
            return;
        }

        if (menuItem.IsProcessing)
        {
            StartSpinnerAnimation(menuItem);
        }
        else
        {
            StopSpinnerAnimation(menuItem);
        }
    }

    private void UpdateActiveSessionSpinner()
    {
        var viewModel = _attachedViewModel;
        var activeMenuItem = viewModel?.SelectedMenuItem;
        if (viewModel == null ||
            activeMenuItem == null ||
            activeMenuItem.EffectiveViewType is not ("ProjectThread" or "RemoteConversation"))
        {
            return;
        }

        activeMenuItem.IsProcessing = viewModel.IsProcessing;
        if (viewModel.IsProcessing)
        {
            StartSpinnerAnimation(activeMenuItem);
        }
        else
        {
            StopSpinnerAnimation(activeMenuItem);
        }
    }

    private void RefreshProcessingAnimations()
    {
        if (_attachedMenuItems == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var menuItem in EnumerateMenuItems(_attachedMenuItems))
            {
                if (menuItem.IsProcessing)
                {
                    StartSpinnerAnimation(menuItem);
                }
                else
                {
                    StopSpinnerAnimation(menuItem);
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private static IEnumerable<MenuItemModel> EnumerateMenuItems(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems)
        {
            yield return menuItem;

            foreach (var child in EnumerateMenuItems(menuItem.Children))
            {
                yield return child;
            }
        }
    }

    private void StartSpinnerAnimation(MenuItemModel menuItem)
    {
        var spinnerIcon = FindSpinnerIconForMenuItem(menuItem);
        if (spinnerIcon == null)
        {
            return;
        }

        _spinnerIcons[menuItem] = spinnerIcon;
        if (spinnerIcon.RenderTransform is not RotateTransform)
        {
            spinnerIcon.RenderTransform = new RotateTransform();
        }
        spinnerIcon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        if (_spinnerTimers.ContainsKey(menuItem))
        {
            return;
        }

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };

        double angle = 0;
        timer.Tick += (_, _) =>
        {
            if (_spinnerIcons.TryGetValue(menuItem, out var icon) &&
                icon.RenderTransform is RotateTransform transform)
            {
                angle = (angle + 6) % 360;
                transform.Angle = angle;
            }
        };

        _spinnerTimers[menuItem] = timer;
        timer.Start();
    }

    private void StopSpinnerAnimation(MenuItemModel menuItem)
    {
        if (!_spinnerTimers.TryGetValue(menuItem, out var timer))
        {
            return;
        }

        timer.Stop();
        _spinnerTimers.Remove(menuItem);
        _spinnerIcons.Remove(menuItem);

        var spinnerIcon = FindSpinnerIconForMenuItem(menuItem);
        if (spinnerIcon?.RenderTransform is RotateTransform transform)
        {
            transform.Angle = 0;
        }
    }

    private PathIcon? FindSpinnerIconForMenuItem(MenuItemModel menuItem)
    {
        foreach (var treeViewItem in this.GetVisualDescendants().OfType<TreeViewItem>())
        {
            if (treeViewItem.DataContext != menuItem)
            {
                continue;
            }

            var spinnerIcon = treeViewItem.GetVisualDescendants()
                .OfType<PathIcon>()
                .FirstOrDefault(icon => icon.Name == "SpinnerIcon");

            if (spinnerIcon != null)
            {
                return spinnerIcon;
            }
        }

        return null;
    }

    private void ShowNativeProviderShareDialog()
    {
        if (_providerShareDialogOpen)
        {
            return;
        }

        var viewModel = _attachedViewModel;
        var message = viewModel?.ProviderShareNotificationViewModel?.Message;
        if (viewModel == null || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var activity = MainActivity.CurrentActivity;
        if (activity == null)
        {
            AutomatonDebug.LogWarning("[MainView] Cannot show provider share dialog: MainActivity is not available.");
            return;
        }

        _providerShareDialogOpen = true;
        activity.RunOnUiThread(() =>
        {
            try
            {
                var dialog = new global::Android.App.AlertDialog.Builder(activity)
                    .SetTitle("Provider Share")
                    .SetMessage(message)
                    .SetPositiveButton("OK", (_, _) =>
                    {
                        _providerShareDialogOpen = false;
                        Dispatcher.UIThread.Post(viewModel.CloseProviderShareNotification);
                    })
                    .Create();

                dialog.DismissEvent += (_, _) =>
                {
                    _providerShareDialogOpen = false;
                    Dispatcher.UIThread.Post(viewModel.CloseProviderShareNotification);
                };

                dialog.Show();
            }
            catch (Exception ex)
            {
                _providerShareDialogOpen = false;
                AutomatonDebug.LogError($"[MainView] Failed to show provider share dialog: {ex.Message}");
            }
        });
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdatePaneWidth();
    }

    private void UpdatePaneWidth()
    {
        if (RootSplitView == null)
        {
            return;
        }

        var width = Bounds.Width;
        if (width <= 0)
        {
            return;
        }

        RootSplitView.OpenPaneLength = width;
    }

    private void OnRequestScrollToBottom(object? sender, EventArgs e)
    {
        // Scroll the stored ChatView reference to bottom
        _chatView?.ScrollToBottom();
    }

    private void OnChatViewLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ChatView chatView)
        {
            _chatView = chatView;
        }
    }
    
    private void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        // Update the context menu items based on the selected item
        if (NavigationTree?.ContextMenu == null || _attachedViewModel == null)
        {
            return;
        }

        // Use the currently selected menu item
        var selectedItem = _attachedViewModel.SelectedMenuItem;

        // Determine if this is a thread node or device node
        // ProjectThread = local chats, RemoteConversation = remote chats
        var isThreadNode = (selectedItem?.ViewType == "ProjectThread" && selectedItem?.Thread != null)
            || (selectedItem?.ViewType == "RemoteConversation" && selectedItem?.RemoteThreadId != null);
        var isDeviceNode = selectedItem?.ViewType == "DeviceDetails" && selectedItem?.Device != null;

        // Cancel the context menu if not a thread or device node
        if (!isThreadNode && !isDeviceNode)
        {
            e.Cancel = true;
            return;
        }

        if (selectedItem != null)
        {
            // Thread node menu items
            var renameItem = NavigationTree.ContextMenu.Find<MenuItem>("RenameMenuItem");
            if (renameItem != null)
            {
                renameItem.IsVisible = isThreadNode;
                renameItem.CommandParameter = selectedItem;
            }
            var cloneItem = NavigationTree.ContextMenu.Find<MenuItem>("CloneMenuItem");
            if (cloneItem != null)
            {
                cloneItem.IsVisible = isThreadNode;
                cloneItem.CommandParameter = selectedItem;
            }
            var openFolderItem = NavigationTree.ContextMenu.Find<MenuItem>("OpenFolderMenuItem");
            if (openFolderItem != null)
            {
                openFolderItem.IsVisible = isThreadNode && selectedItem.HasFolderContext;
                openFolderItem.CommandParameter = selectedItem;
            }
            var deleteItem = NavigationTree.ContextMenu.Find<MenuItem>("DeleteMenuItem");
            if (deleteItem != null)
            {
                deleteItem.IsVisible = isThreadNode;
                deleteItem.CommandParameter = selectedItem;
            }

            // Device node menu items
            var viewScreenItem = NavigationTree.ContextMenu.Find<MenuItem>("ViewScreenMenuItem");
            if (viewScreenItem != null)
            {
                viewScreenItem.IsVisible = true;
                viewScreenItem.IsEnabled = true;
                viewScreenItem.CommandParameter = selectedItem;
            }
        }
    }

    private void OnRenameMenuItemClick(object? sender, RoutedEventArgs e)
    {
        // Get the selected menu item
        var selectedItem = _attachedViewModel?.SelectedMenuItem;
        if (selectedItem?.Thread == null || selectedItem.Project == null)
        {
            return;
        }

        // Create the dialog ViewModel and show inline dialog
        _attachedViewModel!.ThreadRenameViewModel = new RenameThreadDialogViewModel
        {
            MenuItem = selectedItem,
            ThreadName = selectedItem.Thread.Name
        };
        _attachedViewModel.ShowThreadRenameDialog = true;
    }

    private async void OnCloneMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = _attachedViewModel?.SelectedMenuItem;
        if (selectedItem?.Thread == null)
        {
            return;
        }

        if (_attachedViewModel?.CloneThreadCommand is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand<MenuItemModel> command)
        {
            await command.ExecuteAsync(selectedItem);
        }
    }

    private async void OnRenameConfirmClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        var dialogViewModel = viewModel?.ThreadRenameViewModel;

        if (viewModel == null || dialogViewModel == null)
        {
            return;
        }

        viewModel.ShowThreadRenameDialog = false;

        if (!string.IsNullOrWhiteSpace(dialogViewModel.ThreadName) &&
            viewModel.RenameThreadCommand is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand<RenameThreadDialogViewModel> command)
        {
            await command.ExecuteAsync(dialogViewModel);
        }

        viewModel.ThreadRenameViewModel = null;
    }

    private void OnRenameCancelClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        if (viewModel != null)
        {
            viewModel.ShowThreadRenameDialog = false;
            viewModel.ThreadRenameViewModel = null;
        }
    }

    private void OnDeleteMenuItemClick(object? sender, RoutedEventArgs e)
    {
        // Get the selected menu item
        var selectedItem = _attachedViewModel?.SelectedMenuItem;
        if (selectedItem?.Thread == null || selectedItem.Project == null)
        {
            return;
        }

        var threadName = selectedItem.Thread.Name;

        // Show inline confirmation dialog
        _attachedViewModel!.ThreadDeleteThreadName = threadName;
        _attachedViewModel.ShowThreadDeleteConfirm = true;
    }

    private void OnOpenFolderMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _attachedViewModel?.SelectedMenuItem;

        var folderPath = selectedItem?.FolderPath;
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = folderPath,
            UseShellExecute = true
        });
    }

    private async void OnViewScreenMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _attachedViewModel?.SelectedMenuItem;
        AutomatonDebug.Log($"[MainView] OnViewScreenMenuItemClick: hasSelectedItem={selectedItem != null}, hasDevice={selectedItem?.Device != null}");
        if (selectedItem?.Device == null)
        {
            AutomatonDebug.LogError("[MainView] OnViewScreenMenuItemClick: selected device was null");
            return;
        }

        var device = selectedItem.Device;

        if (_attachedViewModel != null)
        {
            await _attachedViewModel.RequestScreenViewAsync(device);
        }
    }

    private async void OnDeviceDetailsViewScreenClick(object? sender, RoutedEventArgs e)
    {
        var device = _attachedViewModel?.SelectedMenuItem?.Device;
        AutomatonDebug.Log($"[MainView] OnDeviceDetailsViewScreenClick: hasViewModel={_attachedViewModel != null}, hasDevice={device != null}, deviceId={device?.DeviceId ?? "(null)"}");
        if (_attachedViewModel == null || device == null)
        {
            return;
        }

        await _attachedViewModel.RequestScreenViewAsync(device);
    }

    private async void OnDeviceDetailsStopScreenClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log($"[MainView] OnDeviceDetailsStopScreenClick: hasViewModel={_attachedViewModel != null}");
        if (_attachedViewModel == null)
        {
            return;
        }

        await _attachedViewModel.StopScreenViewAsync();
    }

    private async void OnDeleteConfirmClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        var selectedItem = viewModel?.SelectedMenuItem;

        if (viewModel == null || selectedItem?.Thread == null || selectedItem.Project == null)
        {
            return;
        }

        viewModel.ShowThreadDeleteConfirm = false;

        if (viewModel.DeleteThreadCommand is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand<MenuItemModel> command)
        {
            await command.ExecuteAsync(selectedItem);
        }

        viewModel.ThreadDeleteThreadName = string.Empty;
    }

    private void OnClearChatConfirmClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.ResolveClearChatConfirmation(confirmed: true);
    }

    private void OnClearChatCancelClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.ResolveClearChatConfirmation(confirmed: false);
    }

    private void OnDeleteCancelClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        if (viewModel != null)
        {
            viewModel.ShowThreadDeleteConfirm = false;
            viewModel.ThreadDeleteThreadName = string.Empty;
        }
    }

    private void OnPermissionAllowClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.ApprovePendingPermission();
    }

    private void OnPermissionDenyClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.DenyPendingPermission();
    }

    private void OnPermissionAllowAllClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.ApprovePendingPermissionAndEnableFullMode();
    }

    private void OnAppErrorDismissClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.DismissAppErrorDialog();
    }

    private void OnTogglePaneClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel != null)
        {
            _attachedViewModel.IsPaneOpen = !_attachedViewModel.IsPaneOpen;
        }
    }

    private void OnQuestionOptionClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel == null || sender is not Button button || button.DataContext is not QuestionDialogOptionViewModel option)
        {
            return;
        }

        _attachedViewModel.SelectPendingQuestionOption(option);
    }

    private void OnQuestionSubmitClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.SubmitPendingQuestion();
    }

    private void OnNavigationTreeTapped(object? sender, TappedEventArgs e)
    {
        if (_attachedViewModel == null || ! _attachedViewModel.IsPaneOpen)
        {
            return;
        }

        var source = e.Source as Visual;
        var treeItem = source?.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault();
        if (treeItem?.DataContext is not MenuItemModel tappedMenuItem)
        {
            return;
        }

        if (!ReferenceEquals(NavigationTree?.SelectedItem, tappedMenuItem))
        {
            NavigationTree!.SelectedItem = tappedMenuItem;
        }

        if (!ReferenceEquals(_attachedViewModel.SelectedMenuItem, tappedMenuItem))
        {
            AutomatonDebug.Log($"[MainView] OnNavigationTreeTapped: selecting label={tappedMenuItem.Label}, viewType={tappedMenuItem.ViewType}, effectiveViewType={tappedMenuItem.EffectiveViewType}, childCount={tappedMenuItem.Children.Count}");
            _attachedViewModel.SelectedMenuItem = tappedMenuItem;
        }

        var shouldCloseAfterSelection = tappedMenuItem.Device != null || tappedMenuItem.Children.Count == 0;
        if (tappedMenuItem.Children.Count > 0 && !treeItem.IsExpanded)
        {
            AutomatonDebug.Log($"[MainView] OnNavigationTreeTapped: expanding label={tappedMenuItem.Label}");
            tappedMenuItem.IsExpanded = true;
            treeItem.IsExpanded = true;
            _lastTappedMenuItem = tappedMenuItem;
            _lastTappedAtUtc = DateTime.UtcNow;
            e.Handled = true;
            return;
        }

        var now = DateTime.UtcNow;
        var isSecondTap = ReferenceEquals(tappedMenuItem, _lastTappedMenuItem)
            && (now - _lastTappedAtUtc) <= TimeSpan.FromMilliseconds(650);

        _lastTappedMenuItem = tappedMenuItem;
        _lastTappedAtUtc = now;

        if (shouldCloseAfterSelection)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_attachedViewModel != null && ReferenceEquals(_attachedViewModel.SelectedMenuItem, tappedMenuItem))
                {
                    AutomatonDebug.Log($"[MainView] OnNavigationTreeTapped: closing pane after selection for {tappedMenuItem.Label}");
                    _attachedViewModel.IsPaneOpen = false;
                }
            }, DispatcherPriority.Background);

            e.Handled = true;
            return;
        }

        if (!isSecondTap)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_attachedViewModel?.SelectedMenuItem == tappedMenuItem && _attachedViewModel.IsPaneOpen)
            {
                _attachedViewModel.IsPaneOpen = false;
            }
        }, DispatcherPriority.Background);

        e.Handled = true;
    }

    private MenuItemModel? _pointerPressMenuItem;
    private Point _pointerPressPosition;
    private DispatcherTimer? _longPressTimer;

    private void OnNavigationTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_attachedViewModel == null || !_attachedViewModel.IsPaneOpen)
            return;

        var source = e.Source as Visual;
        var treeItem = source?.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault();
        if (treeItem?.DataContext is not MenuItemModel menuItem)
            return;

        _pointerPressMenuItem = menuItem;
        _pointerPressPosition = e.GetPosition(this);

        // Cancel any existing timer
        _longPressTimer?.Stop();

        // Start long press timer (1000ms for context menu)
        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _longPressTimer.Tick += (s, args) =>
        {
            _longPressTimer?.Stop();
            ShowContextMenuForItem(menuItem, _pointerPressPosition);
        };
        _longPressTimer.Start();
    }

    private void OnNavigationTreePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _longPressTimer?.Stop();
        _pointerPressMenuItem = null;
    }

    private void ShowContextMenuForItem(MenuItemModel menuItem, Point position)
    {
        if (NavigationTree?.ContextMenu == null || _attachedViewModel == null)
            return;

        // Select the item first
        if (!ReferenceEquals(NavigationTree.SelectedItem, menuItem))
        {
            NavigationTree.SelectedItem = menuItem;
        }
        if (!ReferenceEquals(_attachedViewModel.SelectedMenuItem, menuItem))
        {
            _attachedViewModel.SelectedMenuItem = menuItem;
        }

        // Show context menu at the press position
        NavigationTree.ContextMenu.Open(NavigationTree);
    }

    private void SyncTreeSelection()
    {
        if (_attachedViewModel?.SelectedMenuItem == null || NavigationTree == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(NavigationTree.SelectedItem, _attachedViewModel.SelectedMenuItem))
            {
                NavigationTree.SelectedItem = _attachedViewModel.SelectedMenuItem;
            }
        }, DispatcherPriority.Loaded);
    }

    // Tool Calls overlay event handlers
    private void OnCloseToolCallsClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseToolCallsOverlay();
    }

    private void OnToolCallItemClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel == null || sender is not Button button)
            return;

        if (button.DataContext is ToolActivityEntry entry && _attachedViewModel.ToolCallsOverlayViewModel is { } popupVm)
        {
            _attachedViewModel.OpenToolCallDetailOverlay(entry, popupVm);
        }
    }

    private void OnCloseToolCallDetailClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseToolCallsOverlay();
        _attachedViewModel?.CloseToolCallDetailOverlay();
    }

    private void OnToolCallDetailBackClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseToolCallDetailOverlay();
    }

    // Net Queue overlay event handlers
    private void OnCloseNetQueueClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseNetQueueOverlay();
    }

    private void OnNetQueueItemClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel == null || sender is not Button button)
            return;

        if (button.DataContext is RemoteSessionQueueSnapshotItem item)
        {
            _attachedViewModel.OpenNetQueueDetailOverlay(item);
        }
    }

    private void OnCloseNetQueueDetailClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseNetQueueOverlay();
        _attachedViewModel?.CloseNetQueueDetailOverlay();
    }

    private void OnNetQueueDetailBackClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseNetQueueDetailOverlay();
    }
}
