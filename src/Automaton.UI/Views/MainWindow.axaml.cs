using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _attachedViewModel;
    private EventHandler? _scrollRequestHandler;
    private ObservableCollection<ChatMessage>? _attachedMessages;
    private ObservableCollection<MenuItemModel>? _attachedMenuItems;
    private readonly Dictionary<MenuItemModel, PathIcon> _spinnerIcons = new();
    private readonly Dictionary<MenuItemModel, DispatcherTimer> _spinnerTimers = new();
    private readonly Dictionary<MenuItemModel, double> _spinnerAngles = new();
    private DispatcherTimer? _animationTimer;
    private SettingsService? _settingsService;
    private double _lastSidebarWidth = 220;
    private double? _pendingWindowX;
    private double? _pendingWindowY;
    private bool _isAdjustingNavigationScroll;
    private DispatcherTimer? _androidNavScrollTimer;
    private double _androidNavScrollDelta;
    private MenuItemModel? _contextMenuTargetItem;
    private ConversationSearchDialog? _conversationSearchDialog;
    private NavigationTreeFilter? _navigationFilter;

    /// <summary>
    /// Static self-reference for XAML bindings
    /// </summary>
    public static readonly MainWindow? StaticSelfReference = null;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += (_, _) => _navigationFilter?.Dispose();

        ConfigurePlatformNavigation();
        ConfigureNavigationScrollLock();
        
        // Set up context menu for tree view
        if (NavigationTree?.ContextMenu != null)
        {
            NavigationTree.ContextMenu.Opening += OnContextMenuOpening;
        }

        if (NavigationTree != null)
        {
            NavigationTree.AddHandler(InputElement.PointerPressedEvent, OnNavigationTreePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        // Tunnelling so the shortcut still fires while the chat input box has focus, which is
        // where the caret usually is.
        AddHandler(InputElement.KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// Window-level shortcuts. Ctrl+Shift+F opens the conversation search dialog.
    /// </summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e == null)
        {
            return;
        }

        if (e.Key != Key.F)
        {
            return;
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        AutomatonDebug.Log("MainWindow.OnWindowKeyDown: Ctrl+Shift+F pressed, opening conversation search");
        e.Handled = true;
        OpenConversationSearch();
    }

    /// <summary>
    /// Shows the conversation search dialog, reusing the existing window if it is already open.
    /// Non-modal so history can be read alongside the live chat.
    /// </summary>
    private void OpenConversationSearch()
    {
        AutomatonDebug.Log("MainWindow.OpenConversationSearch: Entry");

        try
        {
            if (_conversationSearchDialog != null && _conversationSearchDialog.IsVisible)
            {
                _conversationSearchDialog.Activate();
                _conversationSearchDialog.Focus();
                AutomatonDebug.Log("MainWindow.OpenConversationSearch: Exiting - focused existing dialog");
                return;
            }

            var selection = GetFocusedSelectionText();

            // The mesh lets the dialog search the other devices too, when its switch is on.
            var remoteSessions = (DataContext as MainWindowViewModel)?.RemoteSessions;
            _conversationSearchDialog = new ConversationSearchDialog(new ConversationSearchViewModel(remoteSessions));
            _conversationSearchDialog.Closed += (_, _) => _conversationSearchDialog = null;
            if (_conversationSearchDialog.ViewModel != null)
            {
                _conversationSearchDialog.ViewModel.UseInChatRequested += OnSearchUseInChatRequested;
                _conversationSearchDialog.ViewModel.OpenChatRequested += OnSearchOpenChatRequested;
            }

            _conversationSearchDialog.Show(this);
            _conversationSearchDialog.PrimeQuery(selection);

            AutomatonDebug.Log($"MainWindow.OpenConversationSearch: Exiting - opened dialog, primedWith='{selection ?? "null"}'");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindow.OpenConversationSearch] Failed to open conversation search: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens the conversation the search dialog's reader double-clicked, and brings this window
    /// forward to show it. The dialog stays open behind it, so the next result is a click away;
    /// when the conversation cannot be opened, the dialog says why and keeps the front.
    /// </summary>
    private void OnSearchOpenChatRequested(object? sender, ConversationHitGroupViewModel result)
    {
        AutomatonDebug.Log($"MainWindow.OnSearchOpenChatRequested: Entry - session={result?.SessionId}, device={result?.DeviceName ?? "this"}");
        if (result == null)
        {
            return;
        }

        if (DataContext is not MainWindowViewModel viewModel)
        {
            AutomatonDebug.LogWarning("MainWindow.OnSearchOpenChatRequested: Exit - no main view model");
            return;
        }

        string? problem;
        try
        {
            problem = viewModel.OpenSearchResult(result);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnSearchOpenChatRequested: {ex.Message}");
            problem = $"Could not open it: {ex.Message}";
        }

        if (problem != null)
        {
            (sender as ConversationSearchViewModel)?.ReportOpenResult(problem);
            AutomatonDebug.Log($"MainWindow.OnSearchOpenChatRequested: Exit - not opened: {problem}");
            return;
        }

        Activate();
        AutomatonDebug.Log("MainWindow.OnSearchOpenChatRequested: Exit - opened and brought forward");
    }

    /// <summary>
    /// Appends what the search dialog picked to the chat input, after whatever is already
    /// typed. The dialog stays open so more can be added.
    /// </summary>
    private void OnSearchUseInChatRequested(object? sender, string text)
    {
        AutomatonDebug.Log($"MainWindow.OnSearchUseInChatRequested: Entry - chars={text?.Length ?? 0}");
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (DataContext is not MainWindowViewModel viewModel)
        {
            AutomatonDebug.LogWarning("MainWindow.OnSearchUseInChatRequested: Exit - no main view model");
            return;
        }

        var existing = viewModel.InputText ?? string.Empty;
        viewModel.InputText = string.IsNullOrWhiteSpace(existing)
            ? text
            : existing.TrimEnd() + Environment.NewLine + Environment.NewLine + text;
        AutomatonDebug.Log($"MainWindow.OnSearchUseInChatRequested: Exit - input now {viewModel.InputText.Length} chars");
    }

    /// <summary>
    /// Returns the selected text of the focused text box so the shortcut can search whatever
    /// the user had highlighted. Returns null when nothing useful is selected.
    /// </summary>
    private string? GetFocusedSelectionText()
    {
        if (FocusManager?.GetFocusedElement() is not TextBox textBox)
        {
            return null;
        }

        var text = textBox.SelectedText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();

        // A whole paragraph pasted in as a query would just fail to match anything useful.
        if (text.Length > 120)
        {
            return null;
        }

        return text;
    }

    private void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        // Update the context menu items based on the selected item
        if (NavigationTree?.ContextMenu == null || _attachedViewModel == null)
        {
            // Returning here leaves every item exactly as XAML declared it: nothing is
            // hidden, nothing is filled in, and the menu looks normal while doing nothing.
            AutomatonDebug.LogWarning(
                $"MainWindow.OnContextMenuOpening: nothing to configure - contextMenu={(NavigationTree?.ContextMenu == null ? "null" : "present")}, viewModel={(_attachedViewModel == null ? "null" : "attached")}");
            return;
        }

        // Prefer the item under the right-click; selection can lag behind context-menu opening.
        var selectedItem = _contextMenuTargetItem ?? _attachedViewModel.SelectedMenuItem;
        if (selectedItem != null && !ReferenceEquals(_attachedViewModel.SelectedMenuItem, selectedItem))
        {
            NavigationTree.SelectedItem = selectedItem;
            _attachedViewModel.SelectedMenuItem = selectedItem;
        }

        // Determine if this is a thread node or device node
        var isThreadNode = selectedItem?.ViewType == "ProjectThread" && selectedItem?.Thread != null;
        var isDeviceNode = selectedItem?.ViewType == "DeviceDetails" && selectedItem?.Device != null;
        var isRemoteThreadNode = selectedItem?.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(selectedItem?.RemoteThreadId);

        // A project node had no menu at all until "Send to" gave it one.
        var isProjectNode = selectedItem?.ViewType == "Projects" && selectedItem?.Project != null;

        // Cancel the context menu if not a thread, project or device node
        if (!isThreadNode && !isDeviceNode && !isRemoteThreadNode && !isProjectNode)
        {
            e.Cancel = true;
            return;
        }

        if (selectedItem != null)
        {
            // Thread node menu items
            var renameItem = FindContextMenuItem("RenameMenuItem");
            if (renameItem != null)
            {
                renameItem.IsVisible = isThreadNode || isRemoteThreadNode;
                renameItem.CommandParameter = selectedItem;
            }
            var cloneItem = FindContextMenuItem("CloneMenuItem");
            if (cloneItem != null)
            {
                cloneItem.IsVisible = isThreadNode;
                cloneItem.CommandParameter = selectedItem;
            }
            var archiveItem = FindContextMenuItem("ArchiveMenuItem");
            if (archiveItem != null)
            {
                archiveItem.IsVisible = MainWindowViewModel.CanArchive(selectedItem);
                archiveItem.CommandParameter = selectedItem;
            }
            var inviteGuestItem = FindContextMenuItem("InviteGuestMenuItem");
            if (inviteGuestItem != null)
            {
                // Only this machine's own chats: a guest's turn must run where its
                // no-tools rule is enforced (GUESTS.md).
                inviteGuestItem.IsVisible = MainWindowViewModel.CanInviteGuest(selectedItem);
                inviteGuestItem.CommandParameter = selectedItem;
            }
            var openFolderItem = FindContextMenuItem("OpenFolderMenuItem");
            if (openFolderItem != null)
            {
                openFolderItem.IsVisible = isThreadNode && selectedItem.HasFolderContext;
                openFolderItem.CommandParameter = selectedItem;
            }
            var deleteItem = FindContextMenuItem("DeleteMenuItem");
            if (deleteItem != null)
            {
                deleteItem.IsVisible = isThreadNode || isRemoteThreadNode;
                deleteItem.CommandParameter = selectedItem;
            }

            // Device node menu items
            var viewScreenItem = FindContextMenuItem("ViewScreenMenuItem");
            if (viewScreenItem != null)
            {
                // Unchanged except on the node type that had no menu before this.
                viewScreenItem.IsVisible = !isProjectNode;
                viewScreenItem.IsEnabled = true;
                viewScreenItem.CommandParameter = selectedItem;
            }

            try
            {
                PopulateSendToMenu(selectedItem, isProjectNode || isThreadNode);
            }
            catch (Exception ex)
            {
                // Thrown out of a menu-opening handler this would be swallowed by the
                // framework, leaving two menu items that look fine and do nothing.
                AutomatonDebug.LogError($"MainWindow.OnContextMenuOpening: building the send menus failed - {ex.GetType().Name}: {ex.Message}");
            }

            var killDeviceItem = FindContextMenuItem("KillDeviceMenuItem");
            if (killDeviceItem != null)
            {
                // Kill is only honest for a host we own the process id of. For a phone or
                // another machine there is nothing here that could kill it.
                killDeviceItem.IsVisible = _attachedViewModel?.IsSupervisedHost(selectedItem.Device?.DeviceId) == true;
                killDeviceItem.CommandParameter = selectedItem;
            }
        }
    }

    /// <summary>
    /// Fills "Send to" with the devices this project could go to. Rebuilt each time the
    /// menu opens rather than bound once, because which machines are reachable changes
    /// while the app is running, and a stale list offers a machine that has gone.
    /// </summary>
    /// <param name="canSend">
    /// True for a project node and for a thread inside one. A thread carries its project,
    /// so it knows the same folder, and wanting to push that project across with a chat
    /// selected is as natural as doing it from the project itself.
    /// </param>
    private void PopulateSendToMenu(MenuItemModel selectedItem, bool canSend)
    {
        // "Send to" takes the whole project; "Send files to" opens a picker first. Same
        // device list under both, built the same way.
        FillDeviceSubmenu(
            "SendToMenuItem",
            canSend,
            (viewModel, deviceId, deviceName) => viewModel.SendProjectToDeviceAsync(selectedItem, deviceId, deviceName));

        FillDeviceSubmenu(
            "SendFilesToMenuItem",
            canSend,
            (viewModel, deviceId, deviceName) => viewModel.SendFilesToDeviceAsync(selectedItem, deviceId, deviceName));
    }

    /// <summary>
    /// A context-menu item by name.
    ///
    /// <c>Find</c> resolves through a name scope, and a ContextMenu declared inside a
    /// TreeView does not reliably share the window's — which is why the send submenu kept
    /// its placeholder: the item was never located, so it was never filled in and never
    /// hidden either. Scanning the menu's own items depends on no name scope at all.
    /// </summary>
    private MenuItem? FindContextMenuItem(string name)
    {
        var menu = NavigationTree?.ContextMenu;
        if (menu == null)
        {
            return null;
        }

        return menu.Find<MenuItem>(name)
               ?? menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == name);
    }

    private void FillDeviceSubmenu(string menuItemName, bool isVisible, Func<MainWindowViewModel, string, string, Task> send)
    {
        var parent = FindContextMenuItem(menuItemName);
        if (parent == null)
        {
            // Said out loud: a menu item that cannot be found is never populated and never
            // hidden either, so it sits there looking enabled and does nothing at all.
            AutomatonDebug.LogWarning($"MainWindow.FillDeviceSubmenu: {menuItemName} not found in the context menu");
            return;
        }

        parent.IsVisible = isVisible;
        if (!isVisible)
        {
            return;
        }

        // Cleared before any decision below, so the XAML placeholder is never what is left
        // on screen: every path from here replaces it, including the ones that failed.
        // "Looking for devices" still showing means this method did not run at all.
        parent.Items.Clear();

        if (_attachedViewModel == null)
        {
            AutomatonDebug.LogWarning($"MainWindow.FillDeviceSubmenu: {menuItemName} has no view model attached");
            parent.Items.Add(new MenuItem { Header = "Unavailable - no view model", IsEnabled = false });
            return;
        }

        var targets = _attachedViewModel.SendToTargets();
        AutomatonDebug.Log($"MainWindow.FillDeviceSubmenu: {menuItemName} offering {targets.Count} device(s)");

        if (targets.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "No other devices connected", IsEnabled = false });
            return;
        }

        foreach (var device in targets)
        {
            var deviceId = device.DeviceId;
            var deviceName = string.IsNullOrWhiteSpace(device.DeviceName) ? deviceId : device.DeviceName;
            var item = new MenuItem { Header = deviceName };

            item.Click += async (_, _) =>
            {
                AutomatonDebug.Log($"MainWindow.FillDeviceSubmenu: {menuItemName} clicked for {deviceName} ({deviceId})");

                var viewModel = _attachedViewModel;
                if (viewModel == null)
                {
                    AutomatonDebug.LogWarning("MainWindow.FillDeviceSubmenu: no view model attached, nothing sent");
                    return;
                }

                try
                {
                    await send(viewModel, deviceId, deviceName);
                }
                catch (Exception ex)
                {
                    // A click handler that throws would otherwise fail silently and look
                    // exactly like a menu that does nothing.
                    AutomatonDebug.LogError($"MainWindow.FillDeviceSubmenu: send to {deviceName} failed - {ex.GetType().Name}: {ex.Message}");
                    viewModel.StatusText = $"Could not send to {deviceName}: {ex.Message}";
                }
            };

            parent.Items.Add(item);
        }
    }

    private async void OnCopyConversationJsonClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log("MainWindow.OnCopyConversationJsonClick: Entry");

        var vm = _attachedViewModel;
        if (vm == null)
        {
            AutomatonDebug.Log("MainWindow.OnCopyConversationJsonClick: Exiting - no view model attached");
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            AutomatonDebug.Log("MainWindow.OnCopyConversationJsonClick: Exiting - clipboard unavailable");
            return;
        }

        try
        {
            var json = await vm.GetCurrentConversationJsonAsync();
            if (string.IsNullOrEmpty(json))
            {
                vm.StatusText = "No conversation to copy";
                AutomatonDebug.Log("MainWindow.OnCopyConversationJsonClick: Exiting - no JSON available");
                return;
            }

            await ClipboardExtensions.SetTextAsync(clipboard, json);
            vm.StatusText = $"Copied conversation JSON ({json.Length:N0} chars)";
            AutomatonDebug.Log($"MainWindow.OnCopyConversationJsonClick: Exiting - copied {json.Length} chars");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnCopyConversationJsonClick: Failed - {ex.Message}");
            vm.StatusText = "Copy failed";
        }
    }

    private void OnRenameMenuItemClick(object? sender, RoutedEventArgs e)
    {
        // Get the selected menu item
        var selectedItem = _attachedViewModel?.SelectedMenuItem;
        if (selectedItem == null)
        {
            return;
        }

        // Handle remote threads
        if (selectedItem.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(selectedItem.RemoteThreadId))
        {
            _attachedViewModel!.ThreadRenameViewModel = new RenameThreadDialogViewModel
            {
                MenuItem = selectedItem,
                ThreadName = selectedItem.Label
            };
            _attachedViewModel.ShowThreadRenameDialog = true;
            return;
        }

        // Handle local threads
        if (selectedItem.Thread == null || selectedItem.Project == null)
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

    private async void OnRenameConfirmClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        var dialogViewModel = viewModel?.ThreadRenameViewModel;
        
        if (viewModel == null || dialogViewModel == null)
        {
            return;
        }

        // Close the inline dialog
        viewModel.ShowThreadRenameDialog = false;

        // Execute the rename command
        if (!string.IsNullOrWhiteSpace(dialogViewModel.ThreadName))
        {
            if (viewModel.RenameThreadCommand is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand<RenameThreadDialogViewModel> command)
            {
                await command.ExecuteAsync(dialogViewModel);
            }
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
        if (selectedItem == null)
        {
            return;
        }

        // Handle remote threads
        if (selectedItem.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(selectedItem.RemoteThreadId))
        {
            _attachedViewModel!.ThreadDeleteThreadName = selectedItem.Label;
            _attachedViewModel.ShowThreadDeleteConfirm = true;
            return;
        }

        // Handle local threads
        if (selectedItem.Thread == null || selectedItem.Project == null)
        {
            return;
        }

        var threadName = selectedItem.Thread.Name;

        // Show inline confirmation dialog
        _attachedViewModel!.ThreadDeleteThreadName = threadName;
        _attachedViewModel.ShowThreadDeleteConfirm = true;
    }

    private async void OnCloneMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _contextMenuTargetItem
            ?? _attachedViewModel?.SelectedMenuItem;

        if (selectedItem == null)
        {
            return;
        }

        // Defensive: Clone is only valid for local thread nodes.
        if (selectedItem.ViewType != "ProjectThread" || selectedItem.Thread == null || selectedItem.Project == null)
        {
            return;
        }

        if (_attachedViewModel?.CloneThreadCommand is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand<MenuItemModel> command)
        {
            await command.ExecuteAsync(selectedItem);
        }
    }

    private async void OnArchiveMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _contextMenuTargetItem
            ?? _attachedViewModel?.SelectedMenuItem;
        AutomatonDebug.Log($"MainWindow.OnArchiveMenuItemClick: Entry - label={selectedItem?.Label}");

        var viewModel = _attachedViewModel;
        if (viewModel == null || !MainWindowViewModel.CanArchive(selectedItem))
        {
            AutomatonDebug.Log("MainWindow.OnArchiveMenuItemClick: Exit - nothing archivable selected");
            return;
        }

        // ArchiveChatAsync reports its own failures in the status bar; this guards the
        // async void from anything it did not expect.
        try
        {
            await viewModel.ArchiveChatAsync(selectedItem!);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnArchiveMenuItemClick: failed - {ex.GetType().Name}: {ex.Message}");
            viewModel.StatusText = $"Could not archive: {ex.Message}";
        }

        AutomatonDebug.Log("MainWindow.OnArchiveMenuItemClick: Exit");
    }

    private async void OnArchivedChatsButtonClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log("MainWindow.OnArchivedChatsButtonClick: Entry");

        var viewModel = _attachedViewModel;
        if (viewModel == null)
        {
            AutomatonDebug.Log("MainWindow.OnArchivedChatsButtonClick: Exit - no view model attached");
            return;
        }

        try
        {
            await viewModel.OpenArchivedChatsAsync();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnArchivedChatsButtonClick: failed - {ex.GetType().Name}: {ex.Message}");
            viewModel.ArchivedChatsStatus = $"Could not list archived chats: {ex.Message}";
        }

        AutomatonDebug.Log("MainWindow.OnArchivedChatsButtonClick: Exit");
    }

    private async void OnArchivedChatsRefreshClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log("MainWindow.OnArchivedChatsRefreshClick: Entry");

        var viewModel = _attachedViewModel;
        if (viewModel == null)
        {
            return;
        }

        try
        {
            await viewModel.RefreshArchivedChatsAsync();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnArchivedChatsRefreshClick: failed - {ex.GetType().Name}: {ex.Message}");
            viewModel.ArchivedChatsStatus = $"Could not list archived chats: {ex.Message}";
        }

        AutomatonDebug.Log("MainWindow.OnArchivedChatsRefreshClick: Exit");
    }

    private void OnArchivedChatsCloseClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.CloseArchivedChats();
    }

    private async void OnRestoreArchivedChatClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        if (viewModel == null || sender is not Button { DataContext: ArchivedChatItem item })
        {
            AutomatonDebug.Log("MainWindow.OnRestoreArchivedChatClick: Exit - no item");
            return;
        }

        AutomatonDebug.Log($"MainWindow.OnRestoreArchivedChatClick: Entry - name={item.Name}, device={item.DeviceName}");
        try
        {
            await viewModel.RestoreArchivedChatAsync(item);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindow.OnRestoreArchivedChatClick: failed - {ex.GetType().Name}: {ex.Message}");
            viewModel.ArchivedChatsStatus = $"Could not restore '{item.Name}': {ex.Message}";
        }

        AutomatonDebug.Log("MainWindow.OnRestoreArchivedChatClick: Exit");
    }

    private void OnInviteGuestMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = _contextMenuTargetItem ?? _attachedViewModel?.SelectedMenuItem;
        AutomatonDebug.Log($"MainWindow.OnInviteGuestMenuItemClick: '{selectedItem?.Label}'");
        _attachedViewModel?.OpenGuestInviteDialog(selectedItem);
    }

    private async void OnCopyGuestLinkClick(object? sender, RoutedEventArgs e)
    {
        var dialog = _attachedViewModel?.GuestInviteDialog;
        if (dialog is null || string.IsNullOrEmpty(dialog.Link))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            AutomatonDebug.LogWarning("MainWindow.OnCopyGuestLinkClick: no clipboard");
            dialog.CopyLabel = "Copy failed";
            return;
        }

        try
        {
            await ClipboardExtensions.SetTextAsync(clipboard, dialog.Link);
            dialog.CopyLabel = "Copied";
            AutomatonDebug.Log("MainWindow.OnCopyGuestLinkClick: guest link copied");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindow.OnCopyGuestLinkClick: {ex.Message}");
            dialog.CopyLabel = "Copy failed";
        }
    }

    private void OnOpenFolderMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _contextMenuTargetItem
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
            ?? _contextMenuTargetItem
            ?? _attachedViewModel?.SelectedMenuItem;
        AutomatonDebug.Log($"[MainWindow] OnViewScreenMenuItemClick: sender={(sender as MenuItem)?.Header}, hasSelectedItem={selectedItem != null}, hasDevice={selectedItem?.Device != null}");
        if (selectedItem?.Device == null)
        {
            AutomatonDebug.LogError("[MainWindow] OnViewScreenMenuItemClick: selected device was null");
            return;
        }

        var device = selectedItem.Device;

        if (_attachedViewModel != null)
        {
            await _attachedViewModel.RequestScreenViewAsync(device);
        }
    }

    private void OnKillDeviceMenuItemClick(object? sender, RoutedEventArgs e)
    {
        var selectedItem = (sender as MenuItem)?.CommandParameter as MenuItemModel
            ?? _contextMenuTargetItem
            ?? _attachedViewModel?.SelectedMenuItem;

        var deviceId = selectedItem?.Device?.DeviceId;
        AutomatonDebug.Log($"[MainWindow] OnKillDeviceMenuItemClick: deviceId={deviceId ?? "(null)"}");

        if (_attachedViewModel == null || string.IsNullOrWhiteSpace(deviceId))
        {
            AutomatonDebug.LogWarning("[MainWindow] OnKillDeviceMenuItemClick: no view model or device");
            return;
        }

        var killed = _attachedViewModel.KillHeadlessDevice(deviceId);
        AutomatonDebug.LogWarning($"[MainWindow] OnKillDeviceMenuItemClick: killed={killed} deviceId={deviceId}");
    }

    private async void OnDeviceDetailsViewScreenClick(object? sender, RoutedEventArgs e)
    {
        var device = _attachedViewModel?.SelectedMenuItem?.Device;
        AutomatonDebug.Log($"[MainWindow] OnDeviceDetailsViewScreenClick: hasViewModel={_attachedViewModel != null}, hasDevice={device != null}, deviceId={device?.DeviceId ?? "(null)"}");
        if (_attachedViewModel == null || device == null)
        {
            return;
        }

        await _attachedViewModel.RequestScreenViewAsync(device);
    }

    private async void OnDeviceDetailsStopScreenClick(object? sender, RoutedEventArgs e)
    {
        AutomatonDebug.Log($"[MainWindow] OnDeviceDetailsStopScreenClick: hasViewModel={_attachedViewModel != null}");
        if (_attachedViewModel == null)
        {
            return;
        }

        await _attachedViewModel.StopScreenViewAsync();
    }

    private void OnNavigationTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (NavigationTree == null || _attachedViewModel == null)
        {
            return;
        }

        var point = e.GetCurrentPoint(NavigationTree);
        if (!point.Properties.IsRightButtonPressed)
        {
            return;
        }

        if (e.Source is not Visual visual)
        {
            return;
        }

        var treeViewItem = visual.FindAncestorOfType<TreeViewItem>();
        if (treeViewItem?.DataContext is MenuItemModel menuItem)
        {
            _contextMenuTargetItem = menuItem;
            NavigationTree.SelectedItem = menuItem;
            _attachedViewModel.SelectedMenuItem = menuItem;
        }
        else
        {
            _contextMenuTargetItem = null;
        }
    }

    private async void OnDeleteConfirmClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = _attachedViewModel;
        var selectedItem = viewModel?.SelectedMenuItem;
        
        if (viewModel == null || selectedItem == null)
        {
            return;
        }

        // Check if this is a remote thread or local thread
        var isRemoteThread = selectedItem.ViewType == "RemoteConversation" && !string.IsNullOrEmpty(selectedItem.RemoteThreadId);
        var isLocalThread = selectedItem.Thread != null && selectedItem.Project != null;
        
        if (!isRemoteThread && !isLocalThread)
        {
            return;
        }

        // Close the inline dialog
        viewModel.ShowThreadDeleteConfirm = false;

        // Execute the delete command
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

    private void OnWebUiPairingApproveClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.ApproveWebUiPairing();
    }

    private void OnWebUiPairingDenyClick(object? sender, RoutedEventArgs e)
    {
        _attachedViewModel?.DenyWebUiPairing();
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

    private void OnDesktopBurgerClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel == null || MainContentGrid == null || MainContentGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        var sidebarColumn = MainContentGrid.ColumnDefinitions[0];
        var totalWidth = Bounds.Width;
        var maxWidth = Math.Max(220, totalWidth - 4);
        var currentWidth = _attachedViewModel.SidebarWidth;

        if (currentWidth <= 0)
        {
            var restoredWidth = Math.Max(_lastSidebarWidth, 220);
            _attachedViewModel.SidebarWidth = restoredWidth;
            _attachedViewModel.IsPaneOpen = true;
            sidebarColumn.Width = new GridLength(restoredWidth);
            return;
        }

        if (currentWidth < maxWidth - 1)
        {
            _lastSidebarWidth = Math.Max(currentWidth, 220);
            _attachedViewModel.SidebarWidth = maxWidth;
            _attachedViewModel.IsPaneOpen = true;
            sidebarColumn.Width = new GridLength(maxWidth);
            return;
        }

        _attachedViewModel.SidebarWidth = 0;
        _attachedViewModel.IsPaneOpen = false;
        sidebarColumn.Width = new GridLength(0);
    }

    private void ConfigurePlatformNavigation()
    {
        if (!IsAndroidPlatform())
        {
            if (AndroidNavigationScrollRail != null)
            {
                AndroidNavigationScrollRail.IsVisible = false;
            }
            return;
        }

        NavigationTree?.Classes.Add("android-nav");

        if (AndroidNavigationScrollRail != null)
        {
            AndroidNavigationScrollRail.IsVisible = true;
        }

        if (NavigationTree != null)
        {
            NavigationTree.AddHandler(InputElement.DoubleTappedEvent, OnAndroidNavigationDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private static bool IsAndroidPlatform()
    {
#if ANDROID
        return true;
#else
        return OperatingSystem.IsAndroid();
#endif
    }

    private void ConfigureNavigationScrollLock()
    {
        if (NavigationScrollViewer == null)
        {
            return;
        }

        NavigationScrollViewer.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        NavigationScrollViewer.ScrollChanged += OnNavigationScrollChanged;
    }

    private void OnNavigationScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (NavigationScrollViewer == null || _isAdjustingNavigationScroll)
        {
            return;
        }

        if (Math.Abs(NavigationScrollViewer.Offset.X) < 0.5)
        {
            return;
        }

        try
        {
            _isAdjustingNavigationScroll = true;
            NavigationScrollViewer.Offset = new Vector(0, NavigationScrollViewer.Offset.Y);
        }
        finally
        {
            _isAdjustingNavigationScroll = false;
        }
    }

    private void OnAndroidNavigationDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!IsAndroidPlatform() || _attachedViewModel == null || _attachedViewModel.SelectedMenuItem == null)
        {
            return;
        }

        CloseSidebar();
        e.Handled = true;
    }

    private void CloseSidebar()
    {
        if (_attachedViewModel == null || MainContentGrid == null || MainContentGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        _attachedViewModel.SidebarWidth = 0;
        _attachedViewModel.IsPaneOpen = false;
        MainContentGrid.ColumnDefinitions[0].Width = new GridLength(0);
    }

    private void OnAndroidScrollUpClick(object? sender, RoutedEventArgs e)
    {
        ScrollAndroidNavigation(-120);
    }

    private void OnAndroidScrollDownClick(object? sender, RoutedEventArgs e)
    {
        ScrollAndroidNavigation(120);
    }

    private void OnAndroidScrollUpPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        StartAndroidNavAutoScroll(-36);
        e.Handled = true;
    }

    private void OnAndroidScrollDownPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        StartAndroidNavAutoScroll(36);
        e.Handled = true;
    }

    private void OnAndroidScrollButtonPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        StopAndroidNavAutoScroll();
        e.Handled = true;
    }

    private void OnSidebarSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        StopAndroidNavAutoScroll();
        SaveWindowState();
        e.Handled = true;
    }

    private void StartAndroidNavAutoScroll(double delta)
    {
        if (!IsAndroidPlatform())
        {
            return;
        }

        _androidNavScrollDelta = delta;
        _androidNavScrollTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };

        _androidNavScrollTimer.Tick -= OnAndroidNavScrollTimerTick;
        _androidNavScrollTimer.Tick += OnAndroidNavScrollTimerTick;

        if (!_androidNavScrollTimer.IsEnabled)
        {
            _androidNavScrollTimer.Start();
        }
    }

    private void StopAndroidNavAutoScroll()
    {
        _androidNavScrollTimer?.Stop();
    }

    private void OnAndroidNavScrollTimerTick(object? sender, EventArgs e)
    {
        ScrollAndroidNavigation(_androidNavScrollDelta);
    }

    private void ScrollAndroidNavigation(double deltaY)
    {
        if (NavigationScrollViewer == null)
        {
            return;
        }

        var currentOffset = NavigationScrollViewer.Offset;
        var maxOffsetY = Math.Max(0, NavigationScrollViewer.Extent.Height - NavigationScrollViewer.Viewport.Height);
        var targetOffsetY = Math.Clamp(currentOffset.Y + deltaY, 0, maxOffsetY);
        NavigationScrollViewer.Offset = new Vector(0, targetOffsetY);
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

    private async void OnAppErrorCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedViewModel == null)
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        var text = string.Join(
            Environment.NewLine + Environment.NewLine,
            new[]
            {
                _attachedViewModel.AppErrorDialogTitle,
                _attachedViewModel.AppErrorDialogMessage,
                _attachedViewModel.AppErrorDialogDetails
            }.Where(part => !string.IsNullOrWhiteSpace(part)));

        if (!string.IsNullOrWhiteSpace(text))
        {
            await ClipboardExtensions.SetTextAsync(clipboard, text);
        }
    }

    /// <summary>
    /// Sets the settings service for window state persistence
    /// </summary>
    public void SetSettingsService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>
    /// Restores window size and position from settings
    /// </summary>
    public void RestoreWindowState(AppSettings settings)
    {
        if (settings.LastExpandedSidebarWidth > 0)
        {
            _lastSidebarWidth = settings.LastExpandedSidebarWidth;
        }

        // Restore window size
        if (settings.WindowWidth > 0)
        {
            Width = settings.WindowWidth;
        }
        if (settings.WindowHeight > 0)
        {
            Height = settings.WindowHeight;
        }

        // Restore sidebar width from settings
        if (_attachedViewModel != null)
        {
            if (settings.IsPaneOpen)
            {
                var sidebarWidth = settings.SidebarWidth > 0 ? settings.SidebarWidth : _lastSidebarWidth;
                _attachedViewModel.SidebarWidth = sidebarWidth;
                _attachedViewModel.IsPaneOpen = true;
            }
            else
            {
                _attachedViewModel.SidebarWidth = 0;
                _attachedViewModel.IsPaneOpen = false;
            }

            ApplySidebarWidthToLayout(_attachedViewModel.IsPaneOpen ? _attachedViewModel.SidebarWidth : 0);
        }

        // Defer window position restoration until the window is opened and screens are available
        _pendingWindowX = settings.WindowX;
        _pendingWindowY = settings.WindowY;
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveWindowState();
    }

    private void SaveWindowState()
    {
        if (_settingsService == null)
        {
            return;
        }

        try
        {
            SyncSidebarWidthFromLayout();

            var settings = _settingsService.LoadSettings();

            if (WindowState == Avalonia.Controls.WindowState.Normal)
            {
                if (IsUsableDimension(Bounds.Width))
                {
                    settings.WindowWidth = Bounds.Width;
                }

                if (IsUsableDimension(Bounds.Height))
                {
                    settings.WindowHeight = Bounds.Height;
                }

                settings.WindowX = Position.X;
                settings.WindowY = Position.Y;
            }

            if (_attachedViewModel != null)
            {
                settings.IsPaneOpen = _attachedViewModel.IsPaneOpen;
                settings.SidebarWidth = _attachedViewModel.IsPaneOpen
                    ? Math.Max(0, _attachedViewModel.SidebarWidth)
                    : 0;

                if (_lastSidebarWidth > 60)
                {
                    settings.LastExpandedSidebarWidth = _lastSidebarWidth;
                }
                else if (settings.SidebarWidth > 60)
                {
                    settings.LastExpandedSidebarWidth = settings.SidebarWidth;
                }

                settings.SelectedViewType = _attachedViewModel.SelectedMenuItem?.ViewType;
                settings.SelectedProjectId = _attachedViewModel.SelectedMenuItem?.Project?.Id;
                settings.SelectedThreadId = _attachedViewModel.SelectedMenuItem?.Thread?.Id;
                settings.SelectedMenuItemKey = _attachedViewModel.GetSelectedMenuItemKey();
                _attachedViewModel.SaveExpandedStates(settings);
            }

            _settingsService.SaveSettings(settings);
            AutomatonDebug.Log($"[MainWindow] Saved window state: {settings.WindowWidth}x{settings.WindowHeight} at {settings.WindowX},{settings.WindowY}; sidebar={settings.SidebarWidth}, open={settings.IsPaneOpen}, last={settings.LastExpandedSidebarWidth}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindow] Failed to save window state: {ex.Message}");
        }
    }

    private static bool IsUsableDimension(double value)
    {
        return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    /// <summary>
    /// Tries to apply a saved window position, validating that the window is at least
    /// partially visible on an available screen. Returns true if the position was applied.
    /// </summary>
    private bool TryValidateAndApplyPosition(double x, double y)
    {
        var screen = Screens?.Primary;
        if (screen == null)
        {
            return false;
        }

        var workingArea = screen.WorkingArea;

        // Check if the window would be at least partially visible
        if (x >= workingArea.X - Width + 100 &&
            x <= workingArea.X + workingArea.Width - 100 &&
            y >= workingArea.Y - Height + 100 &&
            y <= workingArea.Y + workingArea.Height - 100)
        {
            Position = new PixelPoint((int)x, (int)y);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Centers the window on the primary screen working area.
    /// </summary>
    private void CenterOnPrimaryScreen()
    {
        var screen = Screens?.Primary;
        if (screen == null)
        {
            return;
        }

        var workingArea = screen.WorkingArea;
        Position = new PixelPoint(
            (int)(workingArea.X + (workingArea.Width - Width) / 2),
            (int)(workingArea.Y + (workingArea.Height - Height) / 2));
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _navigationFilter?.Dispose();
        _navigationFilter = null;
        if (_attachedViewModel != null)
        {
            _attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            DetachFromMessages();
            DetachFromMenuItems();
            if (_scrollRequestHandler != null)
            {
                _attachedViewModel.RequestScrollToBottom -= _scrollRequestHandler;
                _scrollRequestHandler = null;
            }

            _attachedViewModel = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _attachedViewModel = vm;
            _navigationFilter = new NavigationTreeFilter(vm.MenuItems) { Text = NavigationFilterText.Text ?? string.Empty };
            vm.PropertyChanged += OnViewModelPropertyChanged;
            AttachToMessages(vm.Messages);
            AttachToMenuItems(vm.MenuItems);
            _scrollRequestHandler = OnRequestScrollToBottom;
            vm.RequestScrollToBottom += _scrollRequestHandler;
            ApplySidebarWidthToLayout(vm.IsPaneOpen ? vm.SidebarWidth : 0);
            SyncTreeSelection();
        }
    }

    private void OnNavigationFilterTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_navigationFilter != null)
        {
            _navigationFilter.Text = NavigationFilterText.Text ?? string.Empty;
        }
    }

    private void OnClearNavigationFilterClick(object? sender, RoutedEventArgs e) => NavigationFilterText.Text = string.Empty;

    private void OnNavigationFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            NavigationFilterText.Text = string.Empty;
            e.Handled = true;
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_attachedViewModel != null)
        {
            ApplySidebarWidthToLayout(_attachedViewModel.IsPaneOpen ? _attachedViewModel.SidebarWidth : 0);
        }
        SyncTreeSelection();

        // Restore window position now that screens are available
        if (_pendingWindowX.HasValue && _pendingWindowY.HasValue)
        {
            var x = _pendingWindowX.Value;
            var y = _pendingWindowY.Value;
            _pendingWindowX = null;
            _pendingWindowY = null;

            if (TryValidateAndApplyPosition(x, y))
            {
                return;
            }
        }

        // No saved position (or saved position is off-screen) — center on primary screen
        CenterOnPrimaryScreen();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.SidebarWidth) && vm.SidebarWidth > 60)
        {
            var maxWidth = Bounds.Width > 0 ? Bounds.Width - 4 : double.MaxValue;
            if (vm.SidebarWidth < maxWidth - 1)
            {
                _lastSidebarWidth = vm.SidebarWidth;
            }
        }

        if (e.PropertyName == nameof(MainWindowViewModel.SidebarWidth) ||
            e.PropertyName == nameof(MainWindowViewModel.IsPaneOpen))
        {
            ApplySidebarWidthToLayout(vm.IsPaneOpen ? vm.SidebarWidth : 0);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.Messages))
        {
            DetachFromMessages();
            AttachToMessages(vm.Messages);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsProcessing))
        {
            // Update spinner for the active chat session when processing state changes
            UpdateActiveSessionSpinner(vm);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.MenuItems))
        {
            // Re-attach to MenuItems when the property changes
            DetachFromMenuItems();
            AttachToMenuItems(vm.MenuItems);
            SyncTreeSelection();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.SelectedMenuItem))
        {
            SyncTreeSelection();
            RefreshProcessingAnimations();
        }
    }

    private void UpdateActiveSessionSpinner(MainWindowViewModel vm)
    {
        if (vm.SelectedMenuItem == null)
            return;

        // Find the menu item that corresponds to the current session
        var activeMenuItem = FindMenuItemForCurrentSession(vm);
        if (activeMenuItem != null)
        {
            activeMenuItem.IsProcessing = vm.IsProcessing;
            
            // Start or stop spinner animation based on processing state
            if (vm.IsProcessing)
            {
                StartSpinnerAnimation(activeMenuItem);
            }
            else
            {
                StopSpinnerAnimation(activeMenuItem);
            }
        }
    }

    private MenuItemModel? FindMenuItemForCurrentSession(MainWindowViewModel vm)
    {
        if (vm.SelectedMenuItem == null)
            return null;

        // Check if the selected menu item is an actual conversation session.
        var viewType = vm.SelectedMenuItem.EffectiveViewType;
        if (viewType is "ProjectThread" or "RemoteConversation")
        {
            return vm.SelectedMenuItem;
        }

        return null;
    }

    private void SubscribeToMenuItemProcessingChanges(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems.ToList())
        {
            // Subscribe to the IsProcessing property on this menu item
            menuItem.PropertyChanged += OnMenuItemProcessingPropertyChanged;
            
            // Recursively subscribe to children
            if (menuItem.Children.Count > 0)
            {
                SubscribeToMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }
    }

    private void OnMenuItemProcessingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MenuItemModel menuItem)
            return;

        if (e.PropertyName == nameof(MenuItemModel.IsProcessing))
        {
            // Start or stop spinner animation based on processing state
            if (menuItem.IsProcessing)
            {
                StartSpinnerAnimation(menuItem);
            }
            else
            {
                StopSpinnerAnimation(menuItem);
            }
        }
    }

    private void StartSpinnerAnimation(MenuItemModel menuItem)
    {
        // Find the spinner PathIcon in the visual tree for this menu item
        var spinnerIcon = FindSpinnerIconForMenuItem(menuItem);
        if (spinnerIcon == null)
        {
            StopSpinnerAnimation(menuItem, resetVisual: false);
            return;
        }

        if (_spinnerIcons.TryGetValue(menuItem, out var existingIcon) &&
            !ReferenceEquals(existingIcon, spinnerIcon))
        {
            StopSpinnerAnimation(menuItem, resetVisual: false);
        }

        // Store the spinner icon reference
        _spinnerIcons[menuItem] = spinnerIcon;

        // Initialize the rotation transform
        if (spinnerIcon.RenderTransform is not RotateTransform)
        {
            spinnerIcon.RenderTransform = new RotateTransform();
        }
        spinnerIcon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        if (_spinnerTimers.ContainsKey(menuItem))
            return;

        // Create a timer to update the rotation
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16) // ~60 FPS
        };
        
        timer.Tick += (s, e) =>
        {
            if (!menuItem.IsProcessing)
            {
                StopSpinnerAnimation(menuItem);
                return;
            }

            var icon = FindSpinnerIconForMenuItem(menuItem);
            if (icon == null)
            {
                _spinnerIcons.Remove(menuItem);
                return;
            }

            if (!_spinnerIcons.TryGetValue(menuItem, out var trackedIcon) ||
                !ReferenceEquals(trackedIcon, icon))
            {
                _spinnerIcons[menuItem] = icon;
                if (icon.RenderTransform is not RotateTransform)
                {
                    icon.RenderTransform = new RotateTransform();
                }

                icon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            }

            if (icon.RenderTransform is RotateTransform transform)
            {
                var angle = (_spinnerAngles.TryGetValue(menuItem, out var currentAngle) ? currentAngle : 0) + 6;
                angle %= 360; // Rotate 6 degrees per frame (360/60 = 6 for smooth rotation)
                _spinnerAngles[menuItem] = angle;
                transform.Angle = angle;
            }
        };
        
        _spinnerTimers[menuItem] = timer;
        timer.Start();
    }

    private void StopSpinnerAnimation(MenuItemModel menuItem)
    {
        StopSpinnerAnimation(menuItem, resetVisual: true);
    }

    private void StopSpinnerAnimation(MenuItemModel menuItem, bool resetVisual)
    {
        if (_spinnerTimers.TryGetValue(menuItem, out var timer))
        {
            timer.Stop();
            _spinnerTimers.Remove(menuItem);
        }

        _spinnerIcons.Remove(menuItem);
        _spinnerAngles.Remove(menuItem);

        if (!resetVisual)
        {
            return;
        }

        // Reset the rotation
        var spinnerIcon = FindSpinnerIconForMenuItem(menuItem);
        if (spinnerIcon?.RenderTransform is RotateTransform transform)
        {
            transform.Angle = 0;
        }
    }

    private PathIcon? FindSpinnerIconForMenuItem(MenuItemModel menuItem)
    {
        // Find TreeViewItems that contain this MenuItemModel in their DataContext
        var treeViewItems = this.GetVisualDescendants()
            .OfType<TreeViewItem>();

        foreach (var treeViewItem in treeViewItems)
        {
            if (treeViewItem.DataContext == menuItem)
            {
                // Find the spinner PathIcon within this TreeViewItem
                var spinnerIcon = treeViewItem.GetVisualDescendants()
                    .OfType<PathIcon>()
                    .FirstOrDefault(pi => pi.Name == "SpinnerIcon");

                if (spinnerIcon != null)
                    return spinnerIcon;
            }
        }

        return null;
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Scrolling is now handled in ChatView
        if (e.NewItems != null)
        {
            foreach (var item in e.NewItems.OfType<ChatMessage>())
            {
                item.PropertyChanged += OnChatMessagePropertyChanged;
            }
        }

        if (e.OldItems != null)
        {
            foreach (var item in e.OldItems.OfType<ChatMessage>())
            {
                item.PropertyChanged -= OnChatMessagePropertyChanged;
            }
        }
    }

    private void OnChatMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Message property changes are handled in ChatView
        if (e.PropertyName != nameof(ChatMessage.Content))
            return;

        // Can add additional logic here if needed
    }

    private void OnRequestScrollToBottom(object? sender, EventArgs e)
    {
        var chatView = this.GetVisualDescendants()
            .OfType<ChatView>()
            .FirstOrDefault(view => view.IsVisible);
        chatView?.ScrollToBottom();
    }

    private void AttachToMessages(System.Collections.Generic.IEnumerable<ChatMessage> messages)
    {
        if (_attachedViewModel != null && _attachedMessages == null && messages is ObservableCollection<ChatMessage> observableMessages)
        {
            _attachedMessages = observableMessages;
            _attachedMessages.CollectionChanged += OnMessagesCollectionChanged;
        }

        foreach (var message in messages)
        {
            message.PropertyChanged += OnChatMessagePropertyChanged;
        }
    }

    private void DetachFromMessages()
    {
        if (_attachedMessages != null)
        {
            _attachedMessages.CollectionChanged -= OnMessagesCollectionChanged;
        }

        if (_attachedMessages == null)
        {
            return;
        }

        foreach (var message in _attachedMessages)
        {
            message.PropertyChanged -= OnChatMessagePropertyChanged;
        }

        _attachedMessages = null;
    }

    private void AttachToMenuItems(ObservableCollection<MenuItemModel> menuItems)
    {
        _attachedMenuItems = menuItems;
        _attachedMenuItems.CollectionChanged += OnMenuItemsCollectionChanged;
        
        // Subscribe to all existing menu items and their children
        SubscribeToMenuItemProcessingChanges(menuItems);
        RefreshProcessingAnimations();
    }

    private void DetachFromMenuItems()
    {
        if (_attachedMenuItems != null)
        {
            _attachedMenuItems.CollectionChanged -= OnMenuItemsCollectionChanged;
            
            // Unsubscribe from all menu items
            UnsubscribeFromMenuItemProcessingChanges(_attachedMenuItems);
            
            _attachedMenuItems = null;
        }
    }

    private void OnMenuItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (MenuItemModel menuItem in e.NewItems.Cast<MenuItemModel>().ToList())
            {
                // Subscribe to the new menu item and its children
                menuItem.PropertyChanged += OnMenuItemProcessingPropertyChanged;
                SubscribeToMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }

        if (e.OldItems != null)
        {
            foreach (MenuItemModel menuItem in e.OldItems.Cast<MenuItemModel>().ToList())
            {
                // Unsubscribe from the removed menu item and its children
                menuItem.PropertyChanged -= OnMenuItemProcessingPropertyChanged;
                UnsubscribeFromMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }

        SyncTreeSelection();
        RefreshProcessingAnimations();
    }

    private void UnsubscribeFromMenuItemProcessingChanges(IEnumerable<MenuItemModel> menuItems)
    {
        foreach (var menuItem in menuItems.ToList())
        {
            menuItem.PropertyChanged -= OnMenuItemProcessingPropertyChanged;
            
            // Stop any running animation for this menu item
            StopSpinnerAnimation(menuItem);
            
            // Recursively unsubscribe from children
            if (menuItem.Children.Count > 0)
            {
                UnsubscribeFromMenuItemProcessingChanges(menuItem.Children.ToList());
            }
        }
    }

    private void SyncTreeSelection()
    {
        if (_attachedViewModel?.SelectedMenuItem == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (NavigationTree.SelectedItem != _attachedViewModel.SelectedMenuItem)
            {
                NavigationTree.SelectedItem = _attachedViewModel.SelectedMenuItem;
            }
        }, DispatcherPriority.Loaded);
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

    private void SyncSidebarWidthFromLayout()
    {
        if (_attachedViewModel == null || MainContentGrid == null || MainContentGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        var sidebarColumn = MainContentGrid.ColumnDefinitions[0];
        var width = sidebarColumn.ActualWidth;
        if (double.IsNaN(width) || width < 0)
        {
            return;
        }

        _attachedViewModel.SidebarWidth = width;
        _attachedViewModel.IsPaneOpen = width > 0;

        var maxWidth = Bounds.Width > 0 ? Bounds.Width - 4 : double.MaxValue;
        if (width > 60 && width < maxWidth - 1)
        {
            _lastSidebarWidth = width;
        }

        Console.WriteLine($"[MainWindow] Synced sidebar from layout: width={width}, last={_lastSidebarWidth}, open={_attachedViewModel.IsPaneOpen}");
    }

    private void ApplySidebarWidthToLayout(double width)
    {
        if (MainContentGrid == null || MainContentGrid.ColumnDefinitions.Count == 0)
        {
            return;
        }

        MainContentGrid.ColumnDefinitions[0].Width = new GridLength(Math.Max(0, width));
    }

    // Copy functionality handlers - removed for now as they're not needed for sidebar navigation

}
