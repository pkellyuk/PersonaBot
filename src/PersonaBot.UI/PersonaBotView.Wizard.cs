using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The setup wizard's "Linux computer" step (DISTROS.md §5 and phase 3): which distribution and
/// processor to install, with the recommended one for this computer preselected, and its screen size.
/// Where the platform can't install machines (the Mac today, Android) the choice is shown as fixed.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>One option in the step: a catalogue entry to install, or a machine that already exists.</summary>
    private sealed record WizardMachineOption(CatalogueEntry? Entry, Machine? Existing, bool OriginalOnDisk, string Title, string Details, bool Recommended);

    private WizardMachineOption? _wizardMachine;
    private GuestResolution _wizardResolution = GuestResolution.Default;

    /// <summary>The options: machines already registered (or an original install already on disk), then what can be installed here.</summary>
    private List<WizardMachineOption> WizardMachineOptions(MachineStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Trace.WriteLine("PersonaBotView.WizardMachineOptions enter");
        var options = new List<WizardMachineOption>();
        var original = _platform.OriginalMachine;
        var defaultId = store.IsEmpty ? null : store.DefaultId;
        foreach (var machine in store.All.OrderByDescending(m => m.Id == defaultId))
        {
            options.Add(new WizardMachineOption(null, machine, false, Loc.Format("Keep {0}", machine.Name),
                Loc.Format("Already set up on this computer · {0} MB on disk · {1}", MachineStore.DiskBytes(machine) / (1024 * 1024), SpeedHint(machine.Architecture)), false));
        }
        var originalCandidate = new Machine { Id = Machine.OriginalId, Name = original.Name, Distribution = original.Distribution, Architecture = original.Architecture, Folder = Settings.VmDirectory };
        if (store.IsEmpty && _platform.IsInstalled(originalCandidate))
        {
            options.Add(new WizardMachineOption(null, null, true, Loc.Format("Keep {0}", original.Name), Loc.Format("Already installed on this computer · {0}", SpeedHint(original.Architecture)), false));
        }
        var installable = MachineCatalog.Entries.Where(e => e.Offered && _platform.CanInstall(e)).ToList();
        var recommended = MachineCatalog.Recommended(installable, MachineCatalog.HostArchitecture);
        foreach (var entry in installable.OrderByDescending(e => e == recommended))
        {
            options.Add(new WizardMachineOption(entry, null, false, $"{entry.Name} · {MachineCatalog.ArchitectureName(entry.Architecture)}",
                Loc.Format("{0} · about {1} MB to download · {2}", entry.PackageManager, entry.DownloadMb, SpeedHint(entry.Architecture)), entry == recommended && options.Count == 0));
        }
        Trace.WriteLine($"PersonaBotView.WizardMachineOptions exit: {options.Count} options, recommended {recommended?.Distribution}/{recommended?.Architecture}");
        return options;
    }

    /// <summary>The step's choice and screen size, above the platform's CPU, memory and disk fields.</summary>
    private Control LinuxComputerChoice()
    {
        Trace.WriteLine("PersonaBotView.LinuxComputerChoice enter");
        var panel = new StackPanel { Spacing = 8 };
        MachineStore store;
        try
        {
            store = _machines ??= new MachineStore(_platform.OriginalMachine, registerOriginal: false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            panel.Children.Add(new TextBlock { Text = Loc.Format("PersonaBot's database couldn't be opened: {0}", ex.Message), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Salmon });
            Trace.TraceError($"PersonaBotView.LinuxComputerChoice: machine store could not be opened, {ex.GetType().Name}");
            Trace.WriteLine($"PersonaBotView.LinuxComputerChoice exit: database failed: {ex.Message}");
            return panel;
        }
        var options = WizardMachineOptions(store);
        // The folder can be chosen only while nothing is kept in it yet; afterwards the VM window moves the machines.
        var folderEditable = store.IsEmpty && !options.Any(o => o.OriginalOnDisk);
        if (options.Count == 0)
        {
            // Nothing to choose: the platform's own built-in machine.
            _wizardMachine = null;
            panel.Children.Add(OptionCard(_platform.OriginalMachine.Name, Loc.Format("Built into PersonaBot on this device · {0}", SpeedHint(_platform.OriginalMachine.Architecture)), recommended: false, radio: null));
            if (_platform.CanChooseVmFolder) panel.Children.Add(WizardVmFolderSection(folderEditable));
            Trace.WriteLine("PersonaBotView.LinuxComputerChoice exit: fixed choice");
            return panel;
        }
        // Keep the earlier pick when the person comes back to this page.
        _wizardMachine = options.FirstOrDefault(o => o.Title == _wizardMachine?.Title) ?? options[0];
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Text("Which Linux should your bots use? It runs in its own virtual machine, separate from this computer. You can add others, and switch between them, later in the VM window."),
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray
        });
        foreach (var option in options)
        {
            var radio = new RadioButton { GroupName = "wizard-machine", IsChecked = option == _wizardMachine, VerticalAlignment = VerticalAlignment.Center };
            var chosen = option;
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked != true) return;
                _wizardMachine = chosen;
                Trace.WriteLine($"PersonaBotView.LinuxComputerChoice: chose {chosen.Title}");
            };
            panel.Children.Add(OptionCard(option.Title, option.Details, option.Recommended, radio));
        }
        if (_platform.SupportsResolutions)
        {
            panel.Children.Add(Label(Loc.Text("Screen size")));
            var sizes = new ComboBox { ItemsSource = GuestResolution.Offered.Select(r => r.ToString()).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
            sizes.SelectedIndex = GuestResolution.Offered.ToList().FindIndex(r => r == _wizardResolution);
            sizes.SelectionChanged += (_, _) =>
            {
                if (sizes.SelectedIndex >= 0) _wizardResolution = GuestResolution.Offered[sizes.SelectedIndex];
                Trace.WriteLine($"PersonaBotView.LinuxComputerChoice: screen size {_wizardResolution} (index {sizes.SelectedIndex})");
            };
            panel.Children.Add(sizes);
            panel.Children.Add(new TextBlock { Text = Loc.Text("For a new machine; one you keep has its own size, changed in the VM window."), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray });
        }
        if (_platform.CanChooseVmFolder) panel.Children.Add(WizardVmFolderSection(folderEditable));
        Trace.WriteLine($"PersonaBotView.LinuxComputerChoice exit: {options.Count} options, chose {_wizardMachine.Title}");
        return panel;
    }

    private static Control OptionCard(string title, string details, bool recommended, RadioButton? radio)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(details);
        var words = new StackPanel { Spacing = 2 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (recommended) heading.Children.Add(Badge("RECOMMENDED", "#34D399"));
        words.Children.Add(heading);
        words.Children.Add(new TextBlock { Text = details, FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap });
        var row = new DockPanel();
        if (radio != null)
        {
            radio.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(radio, Dock.Left);
            row.Children.Add(radio);
        }
        row.Children.Add(words);
        var card = new Border
        {
            Background = Brush("#1B263B"), BorderBrush = Brush(recommended ? "#34D399" : "#2A3853"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8), Child = row
        };
        // The whole card picks the option, not only the small circle.
        if (radio != null) card.PointerPressed += (_, _) => radio.IsChecked = true;
        return card;
    }

    /// <summary>
    /// Makes the wizard's choice the default machine, after the settings are saved (so the QEMU path is
    /// known): adds a new machine from the catalogue (reusing one an earlier, unfinished setup added), or
    /// keeps an existing one. Throws ArgumentException when this computer can't run it.
    /// </summary>
    private void ApplyWizardMachine()
    {
        Trace.WriteLine($"PersonaBotView.ApplyWizardMachine enter: {_wizardMachine?.Title ?? "fixed"}");
        var store = _machines ??= new MachineStore(_platform.OriginalMachine, registerOriginal: false);
        var option = _wizardMachine;
        if (option == null || option.OriginalOnDisk)
        {
            var original = store.RegisterOriginal(_platform.OriginalMachine);
            store.SetDefault(original.Id);
            Trace.WriteLine("PersonaBotView.ApplyWizardMachine exit: the original install");
            return;
        }
        if (option.Existing is { } existing)
        {
            if (_platform.CannotRun(existing) is { } cannotKeep)
            {
                Trace.TraceWarning($"PersonaBotView.ApplyWizardMachine: {existing.Id} can't run here, {cannotKeep}");
                throw new ArgumentException(cannotKeep);
            }
            store.SetDefault(existing.Id);
            Trace.WriteLine($"PersonaBotView.ApplyWizardMachine exit: kept {existing.Id}");
            return;
        }
        var entry = option.Entry ?? throw new InvalidOperationException("The wizard's choice has neither a machine nor a catalogue entry.");
        var candidate = new Machine { Id = "candidate", Name = option.Title, Distribution = entry.Distribution, Architecture = entry.Architecture, Folder = Settings.VmDirectory };
        if (_platform.CannotRun(candidate) is { } cannot)
        {
            Trace.TraceWarning($"PersonaBotView.ApplyWizardMachine: {entry.Distribution}/{entry.Architecture} can't run here, {cannot}");
            throw new ArgumentException(cannot);
        }
        var machine = store.All.FirstOrDefault(m => !m.IsOriginal && m.Distribution == entry.Distribution && m.Architecture == entry.Architecture && !_platform.IsInstalled(m));
        if (machine == null)
        {
            machine = store.Add(entry.Distribution, entry.Architecture, _wizardResolution);
            Trace.WriteLine($"PersonaBotView.ApplyWizardMachine: added {machine.Id} for {entry.Distribution}/{entry.Architecture}");
        }
        else if (_platform.SupportsResolutions)
        {
            Trace.WriteLine($"PersonaBotView.ApplyWizardMachine: reusing uninstalled {machine.Id} from an earlier setup");
            store.SetResolution(machine.Id, _wizardResolution);
        }
        store.SetDefault(machine.Id);
        Trace.WriteLine($"PersonaBotView.ApplyWizardMachine exit: default is {machine.Id} at {_wizardResolution}");
    }
}
