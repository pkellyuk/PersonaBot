using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PersonaBot;

/// <summary>
/// Where the virtual machines' files are kept (<see cref="Settings.VmDirectory"/>): chosen in the setup
/// wizard, shown in the VM window, and changed there by moving every machine to the new folder.
/// </summary>
public sealed partial class PersonaBotView
{
    private TextBox? _wizardVmFolder;

    /// <summary>
    /// The wizard's folder field. It can be changed only before any machine exists here; after that the VM
    /// window moves the machines instead.
    /// </summary>
    private Control WizardVmFolderSection(bool editable)
    {
        Trace.WriteLine($"PersonaBotView.WizardVmFolderSection enter: editable {editable}");
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Label(Loc.Text("Where the virtual machines are kept")));
        if (!editable)
        {
            panel.Children.Add(new TextBlock { Text = Settings.VmDirectory, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = Loc.Text("Machines are already kept here. To move them, use Change folder in the VM window."), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray });
            _wizardVmFolder = null;
            Trace.WriteLine($"PersonaBotView.WizardVmFolderSection exit: read-only, machines already in {Settings.VmDirectory}");
            return panel;
        }
        var free = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray };
        _wizardVmFolder = new TextBox { Text = _wizardVmFolder?.Text ?? Settings.VmDirectory };
        void ShowFree() => free.Text = FolderNote(_wizardVmFolder.Text);
        _wizardVmFolder.TextChanged += (_, _) => ShowFree();
        panel.Children.Add(FolderPickerRow(_wizardVmFolder));
        panel.Children.Add(free);
        ShowFree();
        Trace.WriteLine($"PersonaBotView.WizardVmFolderSection exit: editable, starting at {_wizardVmFolder.Text}");
        return panel;
    }

    /// <summary>"120 GB free on D:\ · each machine needs about 5–10 GB"; or why the path isn't usable.</summary>
    private static string FolderNote(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return Loc.Text("Use a full path, such as D:\\PersonaBot VMs.");
        var free = MachineFiles.FreeBytes(path);
        return Loc.Format("{0} · each machine's disk grows to the size set below (10 GB by default), plus snapshots.", (free is { } bytes ? Loc.Format("{0} free on {1}", MachineFiles.Gb(bytes), Path.GetPathRoot(path)) : Loc.Text("Free space unknown")));
    }

    /// <summary>A path box with a Browse… button that opens the system folder picker.</summary>
    private Control FolderPickerRow(TextBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        var row = new DockPanel();
        var browse = Button(Loc.Text("Browse…"), async () => await BrowseForFolderAsync(box));
        
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(box);
        return row;
    }

    private async Task BrowseForFolderAsync(TextBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        Trace.WriteLine($"PersonaBotView.BrowseForFolderAsync enter: from {box.Text}");
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is not { CanPickFolder: true })
        {
            Trace.WriteLine("PersonaBotView.BrowseForFolderAsync: no folder picker here");
            return;
        }
        var start = Directory.Exists(box.Text) ? await storage.TryGetFolderFromPathAsync(box.Text!) : null;
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.Text("Where to keep PersonaBot's virtual machines"), AllowMultiple = false, SuggestedStartLocation = start });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path)
        {
            Trace.WriteLine("PersonaBotView.BrowseForFolderAsync: nothing picked");
            return;
        }
        // Picking a drive or a busy folder would mix the machines with other files: suggest a folder inside it.
        var chosen = Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any() ? Path.Combine(path, "PersonaBot VMs") : path;
        Trace.WriteLine($"PersonaBotView.BrowseForFolderAsync: picked {path}, using {chosen}");
        box.Text = chosen;
    }

    /// <summary>
    /// Applies the wizard's folder before the settings are saved, so the chosen machine is created there.
    /// Throws ArgumentException when the folder can't be used.
    /// </summary>
    private void ApplyWizardVmFolder()
    {
        if (_wizardVmFolder == null || !_platform.CanChooseVmFolder)
        {
            Trace.WriteLine($"PersonaBotView.ApplyWizardVmFolder: nothing to apply (field shown={_wizardVmFolder != null}, can choose={_platform.CanChooseVmFolder})");
            return;
        }
        var text = _wizardVmFolder.Text?.Trim() ?? "";
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Settings.VmDirectory));
        Trace.WriteLine($"PersonaBotView.ApplyWizardVmFolder enter: '{text}' (current {current})");
        if (text.Length > 0 && Path.IsPathFullyQualified(text) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)), current, StringComparison.OrdinalIgnoreCase))
        {
            Trace.WriteLine("PersonaBotView.ApplyWizardVmFolder exit: unchanged");
            return;
        }
        if (MachineFiles.Problem(current, text) is { } problem)
        {
            Trace.TraceWarning($"PersonaBotView.ApplyWizardVmFolder: '{text}' can't be used, {problem}");
            throw new ArgumentException(Loc.Format("Virtual machine folder: {0}", problem));
        }
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"PersonaBotView.ApplyWizardVmFolder: {full} can't be created, {ex.Message}");
            throw new ArgumentException(Loc.Format("Virtual machine folder: {0} can't be created ({1}).", full, ex.Message), ex);
        }
        _settings.VmFolder = string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Settings.DefaultVmDirectory)), StringComparison.OrdinalIgnoreCase) ? null : full;
        Trace.WriteLine($"PersonaBotView.ApplyWizardVmFolder exit: {_settings.VmFolder ?? "default"}");
    }

    /// <summary>The VM window's Files section: where the machines are, the space they use, and Change folder.</summary>
    private Control? VmFolderSection()
    {
        if (!_platform.CanChooseVmFolder || _machines == null)
        {
            Trace.WriteLine($"PersonaBotView.VmFolderSection: not shown (can choose={_platform.CanChooseVmFolder}, store={_machines != null})");
            return null;
        }
        var folder = Settings.VmDirectory;
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new SelectableTextBlock { Text = folder, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("{0} used · {1}", MachineFiles.Gb(MachineFiles.SizeOf(folder)), (MachineFiles.FreeBytes(folder) is { } free ? Loc.Format("{0} free on {1}", MachineFiles.Gb(free), Path.GetPathRoot(folder)) : Loc.TextFor("after other text", "free space unknown"))),
            FontSize = 12, Foreground = Brush("#A9B5CC")
        });
        var buttons = new WrapPanel();
        var open = Button(Loc.Text("Open folder"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.VmFolderSection: Open folder clicked, {folder}");
            Directory.CreateDirectory(folder);
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher == null) Trace.TraceWarning("PersonaBotView.VmFolderSection: no launcher, folder not opened");
            if (launcher != null) await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
        });
        buttons.Children.Add(Spaced(open));
        var change = Button(Loc.Text("Change folder…"), ShowChangeVmFolder);
        var busy = _vm != null || _booting || _vmChanging || _installing || _closing || HasOtherRunningMachines?.Invoke() == true;
        change.IsEnabled = !busy;
        if (busy) ToolTip.SetTip(change, Loc.Text("Stop the machine (■) first: its files are in use while it runs."));
        buttons.Children.Add(Spaced(change));
        panel.Children.Add(buttons);
        Trace.WriteLine($"PersonaBotView.VmFolderSection: {folder}, change allowed={!busy} (vm={_vm != null}, booting={_booting}, changing={_vmChanging}, installing={_installing}, closing={_closing})");
        return panel;
    }

    /// <summary>Asks for the new folder, then moves every machine there with progress.</summary>
    private void ShowChangeVmFolder()
    {
        Trace.WriteLine("PersonaBotView.ShowChangeVmFolder enter");
        if (_machines == null)
        {
            Trace.WriteLine("PersonaBotView.ShowChangeVmFolder exit: no machine store");
            return;
        }
        var from = Settings.VmDirectory;
        var form = new StackPanel { Spacing = 10 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Format("All machines ({0}) move from {1} to the folder you choose. On the same drive this is quick; to another drive the files are copied, which can take several minutes.", MachineFiles.Gb(MachineFiles.SizeOf(from)), from),
            TextWrapping = TextWrapping.Wrap
        });
        var box = new TextBox { Text = Path.Combine(Path.GetDirectoryName(from) ?? from, "PersonaBot VMs") };
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC") };
        void Check()
        {
            var problem = MachineFiles.Problem(from, box.Text ?? "");
            note.Text = problem ?? FolderNote(box.Text);
            note.Foreground = problem == null ? Brush("#A9B5CC") : Brush("#FBBF24");
        }
        box.TextChanged += (_, _) => Check();
        form.Children.Add(FolderPickerRow(box));
        form.Children.Add(note);
        Check();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var move = Button(Loc.Text("Move the machines"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowChangeVmFolder: Move the machines clicked, to '{box.Text}'");
            if (MachineFiles.Problem(from, box.Text ?? "") is { } problem)
            {
                Trace.WriteLine($"PersonaBotView.ShowChangeVmFolder: folder refused, {problem}");
                note.Text = problem; note.Foreground = Brush("#FBBF24");
                return;
            }
            CloseModal();
            await MoveVmFolderAsync(box.Text!.Trim());
        });
        UiKit.Kind(move, ButtonKind.Primary);
        buttons.Children.Add(move);
        buttons.Children.Add(Button(Loc.Text("Cancel"), CloseModal));
        form.Children.Add(buttons);
        ShowModal(Loc.Text("Move the virtual machines"), form);
        Trace.WriteLine($"PersonaBotView.ShowChangeVmFolder exit: dialog shown, from {from}");
    }

    private async Task MoveVmFolderAsync(string to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        if (_machines == null || _vm != null || _booting || _vmChanging || _installing || HasOtherRunningMachines?.Invoke() == true)
        {
            Trace.WriteLine($"PersonaBotView.MoveVmFolderAsync: refused, machines busy (store={_machines != null}, vm={_vm != null}, booting={_booting}, changing={_vmChanging}, installing={_installing})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.MoveVmFolderAsync enter: to {to}");
        _vmChanging = true;
        UpdateVmButtons();
        var progressText = new TextBlock { Text = Loc.Text("Starting…"), TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = Loc.Text("Moving the virtual machines"), FontSize = 16, FontWeight = FontWeight.SemiBold });
        content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 8, Foreground = Brush("#4F8CFF") });
        content.Children.Add(progressText);
        ShowInVmWindow(Loc.Text("VM · Moving"), content);
        void Report(string text) => Avalonia.Threading.Dispatcher.UIThread.Post(() => progressText.Text = text);
        var result = new StackPanel { Spacing = 12 };
        try
        {
            await Task.Run(() => MachineFiles.MoveAsync(to, _machines, _settings, Report, _lifetime.Token));
            Trace.WriteLine($"PersonaBotView.MoveVmFolderAsync: moved, machines now in {Settings.VmDirectory}");
            result.Children.Add(new TextBlock { Text = Loc.Text("The machines have moved."), FontSize = 16, FontWeight = FontWeight.SemiBold });
            result.Children.Add(new TextBlock { Text = Loc.Format("They are now kept in {0}. {1}", Settings.VmDirectory, progressText.Text), TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC") });
            SetStatus(Loc.Format("The virtual machines are now in {0}. Press ▶ to start yours.", Settings.VmDirectory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException || (ex is OperationCanceledException && !_lifetime.IsCancellationRequested))
        {
            Trace.WriteLine($"PersonaBotView.MoveVmFolderAsync failed: {ex}");
            result.Children.Add(new TextBlock { Text = Loc.Text("The machines couldn't be moved"), FontSize = 16, FontWeight = FontWeight.SemiBold });
            result.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#F87171") });
            result.Children.Add(new TextBlock { Text = Loc.Format("They are still in {0} and work as before.", Settings.VmDirectory), TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC") });
        }
        finally
        {
            _vmChanging = false;
            UpdateVmButtons();
        }
        if (_machine != null) _machine = _machines.All.FirstOrDefault(m => m.Id == _machine.Id) ?? _machine;
        result.Children.Add(Button(Loc.Text("Back to machines"), ShowVmWindow));
        ShowInVmWindow(Loc.Text("VM · Files"), result);
        Trace.WriteLine("PersonaBotView.MoveVmFolderAsync exit");
    }
}
