using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The VM window (DISTROS.md §5): the machines PersonaBot can run, which one starts by default, switching
/// between them, each one's screen size, adding a machine, and the running machine's snapshots. It floats
/// like the Calendar.
/// </summary>
public sealed partial class PersonaBotView
{
    private MachineStore? _machines;
    private Machine? _machine;
    private string? _nextMachineId;
    private FloatingWindow? _vmWindow;

    /// <summary>The machine to boot: one chosen by a switch, else the default. Preview mode has no database, so it uses the original install.</summary>
    private Machine MachineToBoot()
    {
        if (_preview)
        {
            var original = _platform.OriginalMachine;
            Trace.WriteLine($"PersonaBotView.MachineToBoot: preview, booting the original install ({original.Name})");
            return new Machine { Id = Machine.OriginalId, Name = original.Name, Distribution = original.Distribution, Architecture = original.Architecture, Folder = Settings.VmDirectory };
        }
        _machines ??= new MachineStore(_platform.OriginalMachine);
        var id = _nextMachineId ?? _machines.DefaultId;
        Trace.WriteLine($"PersonaBotView.MachineToBoot enter: {(_nextMachineId != null ? "switch to" : "default")} {id}");
        _nextMachineId = null;
        var machine = _machines.Get(id);
        Trace.WriteLine($"PersonaBotView.MachineToBoot: {machine.Id} ({machine.Name}) at {machine.Resolution}");
        return machine;
    }

    private void ShowVmWindow()
    {
        Trace.WriteLine("PersonaBotView.ShowVmWindow enter");
        var content = new StackPanel { Spacing = 14 };
        content.Children.Add(Heading(Loc.Text("Machines")));
        content.Children.Add(MachinesSection());
        if (VmFolderSection() is { } files)
        {
            content.Children.Add(Heading(Loc.Text("Files")));
            content.Children.Add(files);
        }
        if (SpeedSection() is { } speed)
        {
            content.Children.Add(Heading(Loc.Text("Speed")));
            content.Children.Add(speed);
        }
        content.Children.Add(Heading(Loc.Format("Snapshots{0}", (_machine != null ? " · " + _machine.Name : ""))));
        content.Children.Add(BuildSnapshotSection());
        ShowInVmWindow(Loc.Text("VM"), content);
        Trace.WriteLine("PersonaBotView.ShowVmWindow exit");
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) };

    /// <summary>Shows the VM window's content, floating (a dialog on a phone).</summary>
    private void ShowInVmWindow(string title, Control content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_platform.PreferCompactLayout || _floatLayer.Parent == null)
        {
            Trace.WriteLine($"PersonaBotView.ShowInVmWindow: '{title}' as a dialog (compact={_platform.PreferCompactLayout}, float layer attached={_floatLayer.Parent != null})");
            ShowModal(title, content, 900);
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowInVmWindow enter: '{title}', window exists={_vmWindow != null}");
        _vmWindow ??= new FloatingWindow(_floatLayer, title, _settings.VmWindowWidth, _settings.VmWindowHeight, _settings.VmWindowX, _settings.VmWindowY, () =>
        {
            (_settings.VmWindowWidth, _settings.VmWindowHeight, _settings.VmWindowX, _settings.VmWindowY) = (_vmWindow!.Width, _vmWindow.Height, _vmWindow.X, _vmWindow.Y);
            SaveChatPreferences();
        });
        _vmWindow.Title = title;
        _vmWindow.Show(content);
        Trace.WriteLine("PersonaBotView.ShowInVmWindow exit: floating window shown");
    }

    private Control MachinesSection()
    {
        var list = new StackPanel { Spacing = 8 };
        if (_machines == null)
        {
            Trace.WriteLine($"PersonaBotView.MachinesSection: no machine store yet (preview={_preview})");
            list.Children.Add(new TextBlock { Text = _preview ? Loc.Text("Preview mode runs the original install only.") : Loc.Text("The machines list appears once PersonaBot has started."), Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap });
            return list;
        }
        var defaultId = _machines.DefaultId;
        Trace.WriteLine($"PersonaBotView.MachinesSection: {_machines.All.Count} machines, default {defaultId}, running {_machine?.Id ?? "none"}");
        foreach (var machine in _machines.All) list.Children.Add(MachineRow(machine, machine.Id == defaultId));
        var add = Button(Loc.Text("Add a machine…"), ShowAddMachine, ButtonKind.Primary, UiIcons.Plus);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(add);
        return list;
    }

    /// <summary>
    /// For a Debian or Ubuntu machine: which user its desktop runs as, and, when that isn't the person's own account,
    /// a button to switch to it (from the machine's next start, with a fresh home: the old user's files stay where they
    /// are). Null on machines without the person's account (Tiny Core, Android) or before they've made one.
    /// </summary>
    private Control? DesktopUserSwitch(Machine machine, bool running)
    {
        if (_platform.ProfileFor(machine).AccountStyle != GuestAccountStyle.Debian || PersonAccounts.Load() is not { } account) return null;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        var mine = machine.DesktopUser == account.LinuxUser;
        line.Children.Add(new TextBlock
        {
            Text = mine ? Loc.Format("Desktop runs as you ({0})", account.LinuxUser) : Loc.Format("Desktop runs as {0} (installed before your account)", machine.DesktopUser),
            FontSize = 12, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center
        });
        if (mine) return line;
        var change = Button(Loc.Format("Use my account ({0})", account.LinuxUser), () =>
        {
            Trace.WriteLine($"PersonaBotView.DesktopUserSwitch: {machine.Id} {machine.DesktopUser} -> {account.LinuxUser} (running={running})");
            try
            {
                _machines!.SetDesktopUser(machine.Id, account.LinuxUser);
            }
            catch (ArgumentException ex)
            {
                SetStatus(Loc.Format("Couldn't switch the desktop's user: {0}", ex.Message));
                return;
            }
            SetStatus(running
                ? Loc.Format("{0}'s desktop will run as {1} from its next start: restart it (↻) to switch now. {2}'s files stay in /home/{3}.", machine.Name, account.LinuxUser, machine.DesktopUser, machine.DesktopUser)
                : Loc.Format("{0}'s desktop will run as {1} when it starts.", machine.Name, account.LinuxUser));
            ShowVmWindow();
        }, ButtonKind.Secondary);
        ToolTip.SetTip(change, Loc.Format("Log the desktop in as your own account ({0}) instead of {1}, from this machine's next start. It starts with a fresh home and browser (sign in to " +
            "sites again); {2}'s files stay where they are.", account.LinuxUser, machine.DesktopUser, machine.DesktopUser));
        line.Children.Add(change);
        return line;
    }

    private Control MachineRow(Machine machine, bool isDefault)
    {
        var tabOpen = IsMachineTabOpen?.Invoke(machine.Id) == true;
        var running = (_vm != null && _machine?.Id == machine.Id) || IsMachineRunning?.Invoke(machine.Id) == true;
        var details = new StackPanel { Spacing = 3 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock { Text = machine.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (isDefault) title.Children.Add(Badge("DEFAULT", "#4F8CFF"));
        title.Children.Add(Badge(running ? "RUNNING" : _machine?.Id == machine.Id && (_booting || _vmChanging) ? "STARTING" : "OFF", running ? "#34D399" : "#76839D"));
        details.Children.Add(title);
        var entry = MachineCatalog.Find(machine.Distribution, machine.Architecture);
        var disk = MachineStore.DiskBytes(machine);
        details.Children.Add(new TextBlock
        {
            Text = Loc.Format("{0} · {1} · {2} · disk {3}", machine.ArchitectureName, entry?.PackageManager ?? "?", SpeedHint(machine.Architecture), FormatBytes(disk)),
            FontSize = 12, Foreground = Brush("#A9B5CC")
        });
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (_machine?.Id == machine.Id && _vm?.GraphicsStatus is { } graphics)
            details.Children.Add(new TextBlock { Text = graphics, FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap });
        var cannot = _platform.CannotRun(machine);
        var installed = _platform.IsInstalled(machine);
        if (_platform.SupportsHealthCheck)
        {
            actions.Children.Add(Spaced(HealthCheckButton(machine)));
            if (HealthReportButton(machine) is { } report) actions.Children.Add(Spaced(report));
        }
        Trace.WriteLine($"PersonaBotView.MachineRow: {machine.Id} default={isDefault} running={running} tabOpen={tabOpen} installed={installed} booting={_booting} changing={_vmChanging} cannot={cannot ?? "none"}");
        if (!installed && cannot == null)
        {
            var install = Button(_installing ? Loc.Text("Installing…") : Loc.Text("Install"), async () => await PrepareMachineAsync(machine), ButtonKind.Primary);
            install.IsEnabled = !_installing;
            actions.Children.Add(Spaced(install));
        }
        if (!running || _machine?.Id != machine.Id)
        {
            var start = Button(_machineTabs ? (tabOpen ? Loc.Text("Show tab") : Loc.Text("Open in tab")) : _vm != null ? Loc.Text("Switch to this") : Loc.Text("Start"), async () => await SwitchMachineAsync(machine), ButtonKind.Primary);
            start.IsEnabled = cannot == null && !_booting && !_closing && !_vmChanging;
            if (cannot != null) ToolTip.SetTip(start, cannot);
            actions.Children.Add(Spaced(start));
        }
        if (!isDefault)
        {
            actions.Children.Add(Spaced(Button(Loc.Text("Set as default"), () =>
            {
                Trace.WriteLine($"PersonaBotView.MachineRow: Set as default clicked for {machine.Id}");
                _machines!.SetDefault(machine.Id);
                ShowVmWindow();
            })));
        }
        if (_platform.SupportsResolutions)
        {
            var sizes = new ComboBox { ItemsSource = GuestResolution.Offered.Select(r => r.ToString()).ToList(), MinWidth = 130, VerticalAlignment = VerticalAlignment.Center };
            sizes.SelectedIndex = GuestResolution.Offered.ToList().FindIndex(r => r.Width == machine.ScreenWidth && r.Height == machine.ScreenHeight);
            ToolTip.SetTip(sizes, running ? Loc.Text("Screen size: applies when this machine next starts (use ↻ to restart it now)") : Loc.Text("Screen size"));
            sizes.SelectionChanged += (_, _) =>
            {
                if (sizes.SelectedIndex < 0) return;
                var chosen = GuestResolution.Offered[sizes.SelectedIndex];
                if (chosen.Width == machine.ScreenWidth && chosen.Height == machine.ScreenHeight) return;
                Trace.WriteLine($"PersonaBotView.MachineRow: {machine.Id} screen size chosen {chosen} (running={running})");
                _machines!.SetResolution(machine.Id, chosen);
                machine.ScreenWidth = chosen.Width; machine.ScreenHeight = chosen.Height;
                SetStatus(running ? Loc.Format("{0} will use {1} after a restart (↻).", machine.Name, chosen) : Loc.Format("{0} will start at {1}.", machine.Name, chosen));
            };
            actions.Children.Add(Spaced(sizes));
        }
        // Its desktop's user: the person's own account, or (installed before they made one) the built-in one, with a switch.
        if (DesktopUserSwitch(machine, running) is { } desktopUser) details.Children.Add(desktopUser);
        if (_machines!.All.Count > 1)
        {
            var remove = Button(Loc.Text("Remove…"), () => ConfirmRemoveMachine(machine), ButtonKind.Danger);
            remove.IsEnabled = !running && !tabOpen;
            if (running || tabOpen) ToolTip.SetTip(remove, Loc.Text("Close this machine’s tab before removing it."));
            actions.Children.Add(Spaced(remove));
        }
        details.Children.Add(actions);
        if (cannot == null) details.Children.Add(ResourceControls(machine));
        if (cannot != null && !running)
            details.Children.Add(new TextBlock { Text = cannot, FontSize = 11, Foreground = Brush("#FBBF24"), TextWrapping = TextWrapping.Wrap });
        return new Border
        {
            Background = Brush(running ? "#16233A" : "#1B263B"), BorderBrush = Brush(running ? "#34D399" : "#2A3853"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10), Child = details
        };
    }

    /// <summary>How fast a machine of this architecture runs here, with the hypervisor setting applied.</summary>
    private string SpeedHint(string architecture) => MachineCatalog.SpeedHint(architecture, MachineCatalog.HostArchitecture, _platform.UsesHypervisor(_settings));

    private Control ResourceControls(Machine machine)
    {
        var saved = MachineResources.Load(machine, _settings);
        var minimumDisk = Math.Max(8, (int)Math.Ceiling(MachineResources.VirtualDiskBytes(machine) / (1024d * 1024 * 1024)));
        var memory = new Slider { Minimum = machine.Distribution.StartsWith("android-", StringComparison.Ordinal) ? 4096 : 1024, Maximum = 65536, TickFrequency = 256, IsSnapToTickEnabled = true, Value = saved.MemoryMb, MinWidth = 200 };
        var disk = new Slider { Minimum = minimumDisk, Maximum = Math.Max(512, minimumDisk), TickFrequency = 1, IsSnapToTickEnabled = true, Value = Math.Max(minimumDisk, saved.DiskGb), MinWidth = 200, IsEnabled = MachineResources.CanGrowDisk(machine) };
        var ramLabel = UiKit.Hint(""); var diskLabel = UiKit.Hint("");
        void Labels() { ramLabel.Text = Loc.Format("RAM: {0:N0} MB", memory.Value); diskLabel.Text = Loc.Format("Disk capacity: {0:N0} GB", disk.Value); }
        memory.ValueChanged += (_, _) => Labels(); disk.ValueChanged += (_, _) => Labels(); Labels();
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(ramLabel); panel.Children.Add(memory); panel.Children.Add(diskLabel); panel.Children.Add(disk);
        if (!disk.IsEnabled) panel.Children.Add(UiKit.Hint(Loc.Text("This image has a fixed disk layout. RAM can be changed; disk growth is currently available for Ubuntu and Debian.")));
        var result = UiKit.Hint(Loc.Text("Changes apply after restarting this VM. Disk size can only increase; allocated host space grows as it is used."));
        panel.Children.Add(Button(Loc.Text("Apply VM resources"), () =>
        {
            try
            {
                new MachineResources((int)memory.Value, (int)disk.Value).Save(machine);
                result.Text = Loc.Text("Saved. Restart this VM to apply the new RAM and disk capacity.");
            }
            catch (Exception ex) { result.Text = ex.Message; }
        }));
        panel.Children.Add(result);
        return panel;
    }

    /// <summary>
    /// The hypervisor, where the person can choose (Windows): whether it is on, a switch to stop using it,
    /// and how to turn it on when it is off (DISTROS.md §1). Null where there is nothing to choose.
    /// </summary>
    private Control? SpeedSection()
    {
        if (_platform.HypervisorName is not { } name)
        {
            Trace.WriteLine("PersonaBotView.SpeedSection: no hypervisor choice on this platform");
            return null;
        }
        Trace.WriteLine($"PersonaBotView.SpeedSection: {name}, present={_platform.HasHypervisor}, use={_settings.UseHypervisor}");
        var panel = new StackPanel { Spacing = 6 };
        if (_platform.HasHypervisor)
        {
            var use = new CheckBox { Content = Loc.Format("Use the {0} for {1} machines", name, MachineCatalog.ArchitectureName(MachineCatalog.HostArchitecture)), IsChecked = _settings.UseHypervisor };
            use.IsCheckedChanged += (_, _) =>
            {
                _settings.UseHypervisor = use.IsChecked == true;
                Trace.WriteLine($"PersonaBotView.SpeedSection: UseHypervisor = {_settings.UseHypervisor}");
                SaveChatPreferences();
                SetStatus(_settings.UseHypervisor
                    ? Loc.Format("The {0} will be used from the next start (↻).", name)
                    : Loc.Text("Machines will use software emulation from the next start (↻)."));
                ShowVmWindow();
            };
            panel.Children.Add(use);
            panel.Children.Add(new TextBlock
            {
                Text = Loc.Format("The {0} is on: machines of this PC's own architecture run at close to full speed. Other architectures are always emulated. A change applies when a machine next starts.", name),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#A9B5CC")
            });
        }
        if (_platform.HypervisorAdvice is { } advice)
            panel.Children.Add(new TextBlock { Text = advice, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#FBBF24") });
        return panel.Children.Count == 0 ? null : panel;
    }

    private static Control Spaced(Control control)
    {
        control.Margin = new Thickness(0, 0, 8, 6);
        return control;
    }

    private static Border Badge(string text, string colour) => new()
    {
        Child = new TextBlock { Text = text, FontSize = 9, FontWeight = FontWeight.Bold, Foreground = Brush(colour) },
        BorderBrush = Brush(colour), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), VerticalAlignment = VerticalAlignment.Center
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        <= 0 => Loc.Text("not installed"),
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB"
    };

    /// <summary>Shuts the running machine down cleanly (saving the chat) and boots another.</summary>
    private async Task SwitchMachineAsync(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (_platform.CannotRun(machine) is { } reason)
        {
            Trace.WriteLine($"PersonaBotView.SwitchMachineAsync: {machine.Id} cannot run here, {reason}");
            SetStatus(reason); return;
        }
        if (OpenMachineInTab != null)
        {
            Trace.WriteLine($"PersonaBotView.SwitchMachineAsync: opening {machine.Id} in a tab");
            OpenMachineInTab(machine); return;
        }
        Trace.WriteLine($"PersonaBotView.SwitchMachineAsync enter: to {machine.Id} from {_machine?.Id ?? "none"} (vm running={_vm != null})");
        _nextMachineId = machine.Id;
        if (_vm != null && !await StopVmAsync())
        {
            Trace.TraceWarning($"PersonaBotView.SwitchMachineAsync exit: the running machine did not stop, staying on {_machine?.Id}");
            _nextMachineId = null;
            return;
        }
        await StartVmAsync();
        _chat?.QueueInstruction($"The operator switched the Linux computer to {machine.Name}. It is a different machine with its own disk: files and windows from before may not be here. Call cu_begin and inspect its fresh thumbnail before acting.");
        if (_vmWindow?.IsOpen == true) ShowVmWindow();
        Trace.WriteLine($"PersonaBotView.SwitchMachineAsync exit: running {_machine?.Id}");
    }

    private void ConfirmRemoveMachine(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        Trace.WriteLine($"PersonaBotView.ConfirmRemoveMachine enter: {machine.Id}");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Format("Remove {0} and delete its disk ({1})? Files the bots kept on it, and its snapshots, are deleted. Chats stay.", machine.Name, FormatBytes(MachineStore.DiskBytes(machine))),
            TextWrapping = TextWrapping.Wrap
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var remove = Button(Loc.Text("Remove and delete"), () =>
        {
            Trace.WriteLine($"PersonaBotView.ConfirmRemoveMachine: Remove and delete clicked for {machine.Id}");
            CloseModal();
            try
            {
                _machines!.Remove(machine.Id, IsMachineTabOpen?.Invoke(machine.Id) == true ? machine.Id : _vm != null ? _machine?.Id : null);
                Trace.WriteLine($"PersonaBotView.ConfirmRemoveMachine: {machine.Id} removed");
                SetStatus(Loc.Format("Removed {0}.", machine.Name));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"PersonaBotView.ConfirmRemoveMachine: {machine.Id} not removed, {ex.GetType().Name}: {ex.Message}");
                SetStatus(Loc.Format("{0} could not be removed: {1}", machine.Name, ex.Message));
            }
            ShowVmWindow();
        });
        UiKit.Kind(remove, ButtonKind.Destroy);
        buttons.Children.Add(remove);
        buttons.Children.Add(Button(Loc.Text("Cancel"), CloseModal));
        form.Children.Add(buttons);
        ShowModal(Loc.Format("Remove {0}?", machine.Name), form);
        Trace.WriteLine("PersonaBotView.ConfirmRemoveMachine exit: confirmation shown");
    }

    /// <summary>The catalogue (DISTROS.md §7): Debian 13 and Ubuntu 24.04 minimal on x86-64 and ARM64. Installing them is phase 2.</summary>
    private void ShowAddMachine()
    {
        Trace.WriteLine($"PersonaBotView.ShowAddMachine enter: installing={_installing}, store={_machines != null}");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = Loc.Text("Choose an operating system and processor. Each machine has its own disk and chats. Open machines in separate tabs to keep them running together."),
            TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC")
        });
        foreach (var entry in MachineCatalog.Entries.Where(e => e.Offered && _platform.CanInstall(e)))
        {
            var row = new DockPanel();
            var chosen = entry;
            var candidate = new Machine { Id = "candidate", Name = $"{entry.Name} · {MachineCatalog.ArchitectureName(entry.Architecture)}", Distribution = entry.Distribution, Architecture = entry.Architecture, Folder = Settings.VmDirectory };
            var cannot = _platform.CannotRun(candidate);
            var install = Button(Loc.Text("Install"), async () => await InstallMachineAsync(chosen), ButtonKind.Primary);
            install.IsEnabled = cannot == null && _machines != null && !_installing;
            if (cannot != null) ToolTip.SetTip(install, cannot);
            DockPanel.SetDock(install, Dock.Right); row.Children.Add(install);
            var words = new StackPanel { Spacing = 2 };
            words.Children.Add(new TextBlock { Text = Loc.Format("{0} · {1}", entry.Name, MachineCatalog.ArchitectureName(entry.Architecture)), FontWeight = FontWeight.SemiBold });
            words.Children.Add(new TextBlock
            {
                Text = Loc.Format("{0} · about {1} MB to download · {2}", entry.PackageManager, entry.DownloadMb, SpeedHint(entry.Architecture)),
                FontSize = 12, Foreground = Brush("#A9B5CC")
            });
            row.Children.Add(words);
            content.Children.Add(new Border { Background = Brush("#1B263B"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8), Child = row });
        }
        content.Children.Add(new TextBlock
        {
            Text = Loc.Format("Installing downloads the image and checks it against the distribution's published checksum while your current machine keeps running. The new " +
                "machine's first start then installs its desktop and Firefox; under emulation that takes a while (longer still for another architecture).{0}", (_platform.HypervisorAdvice is { } advice ? " " + advice : "")),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("#A9B5CC")
        });
        content.Children.Add(Button(Loc.Text("Back to machines"), ShowVmWindow));
        ShowInVmWindow(Loc.Text("VM · Add a machine"), content);
        Trace.WriteLine("PersonaBotView.ShowAddMachine exit");
    }

    private bool _installing;

    /// <summary>
    /// Adds the machine and prepares its disk (download, checksum, copy, cloud-init seed) while the running
    /// machine carries on; then offers to switch to it. A failed install leaves the machine listed to retry.
    /// </summary>
    private async Task InstallMachineAsync(CatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_machines == null || _installing)
        {
            Trace.WriteLine($"PersonaBotView.InstallMachineAsync: skipped (store={_machines != null}, installing={_installing})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.InstallMachineAsync enter: {entry.Distribution}/{entry.Architecture}");
        var machine = _machines.Add(entry.Distribution, entry.Architecture);
        Trace.WriteLine($"PersonaBotView.InstallMachineAsync: added {machine.Id}, preparing its disk");
        await PrepareMachineAsync(machine);
        Trace.WriteLine($"PersonaBotView.InstallMachineAsync exit: {machine.Id}");
    }

    private async Task PrepareMachineAsync(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (_installing)
        {
            Trace.WriteLine($"PersonaBotView.PrepareMachineAsync: another install is running, {machine.Id} not prepared");
            return;
        }
        Trace.WriteLine($"PersonaBotView.PrepareMachineAsync enter: {machine.Id} ({machine.Distribution}/{machine.Architecture})");
        _installing = true;
        var progressText = new TextBlock { Text = Loc.Text("Starting…"), TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = Loc.Format("Installing {0}", machine.Name), FontSize = 16, FontWeight = FontWeight.SemiBold });
        content.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 8, Foreground = Brush("#4F8CFF") });
        content.Children.Add(progressText);
        ShowInVmWindow(Loc.Text("VM · Installing"), content);
        void Report(string text) => Avalonia.Threading.Dispatcher.UIThread.Post(() => progressText.Text = text);
        try
        {
            await Task.Run(() => _platform.PrepareAsync(_settings, machine, Report, _lifetime.Token));
            Trace.WriteLine($"PersonaBotView.PrepareMachineAsync: {machine.Id} prepared");
            var done = new StackPanel { Spacing = 12 };
            done.Children.Add(new TextBlock { Text = Loc.Format("{0} is installed.", machine.Name), FontSize = 16, FontWeight = FontWeight.SemiBold });
            done.Children.Add(new TextBlock
            {
                Text = Loc.Text("Its first start sets up the desktop and Firefox inside it. The status line shows the progress; your chats carry over."),
                TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC")
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var start = Button(_vm != null ? Loc.Text("Switch to it now") : Loc.Text("Start it now"), async () => await SwitchMachineAsync(machine));
            UiKit.Kind(start, ButtonKind.Primary);
            buttons.Children.Add(start);
            buttons.Children.Add(Button(Loc.Text("Later"), ShowVmWindow));
            done.Children.Add(buttons);
            ShowInVmWindow(Loc.Text("VM · Installed"), done);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetime.IsCancellationRequested)
        {
            Trace.WriteLine($"PersonaBotView.PrepareMachineAsync failed: {ex}");
            var failed = new StackPanel { Spacing = 12 };
            failed.Children.Add(new TextBlock { Text = Loc.Format("{0} couldn't be installed", machine.Name), FontSize = 16, FontWeight = FontWeight.SemiBold });
            failed.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#F87171") });
            failed.Children.Add(new TextBlock { Text = Loc.Text("It stays in the list: use Install there to try again, or Remove it."), TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC") });
            failed.Children.Add(Button(Loc.Text("Back to machines"), ShowVmWindow));
            ShowInVmWindow(Loc.Text("VM · Install failed"), failed);
        }
        finally
        {
            _installing = false;
            Trace.WriteLine($"PersonaBotView.PrepareMachineAsync exit: {machine.Id}");
        }
    }
}
