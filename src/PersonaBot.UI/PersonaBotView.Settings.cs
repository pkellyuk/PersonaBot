using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// Settings, in collapsible sections after VRX's Expert settings: your account, the AI provider, the chat, the Linux
/// computer and logging. Which sections are open is remembered.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly TextBlock _modelLabel = new() { Foreground = Brush("#A9B5CC"), FontSize = 11 };

    private void ShowSettingsPanel()
    {
        Trace.WriteLine("PersonaBotView.ShowSettingsPanel enter");
        var candidate = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(_settings))!;
        candidate.Logging ??= new LogSettings();
        candidate.SettingsSections ??= [];
        var error = new TextBlock { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
        var theme = UiKit.FieldLook(new ComboBox { ItemsSource = UiAppearance.Themes, SelectedItem = UiAppearance.Themes.FirstOrDefault(t => t.Id == candidate.Theme) ?? UiAppearance.Themes[0], HorizontalAlignment = HorizontalAlignment.Stretch });
        var languages = Loc.Languages;
        var language = UiKit.FieldLook(new ComboBox { ItemsSource = languages, SelectedItem = languages.FirstOrDefault(l => l.Id == candidate.Language) ?? languages[0], HorizontalAlignment = HorizontalAlignment.Stretch });
        var appearanceBody = Fields();
        appearanceBody.Children.Add(Label(Loc.Text("Theme"))); appearanceBody.Children.Add(theme);
        appearanceBody.Children.Add(Label(Loc.Text("Language"))); appearanceBody.Children.Add(language);
        appearanceBody.Children.Add(UiKit.Hint(Loc.Text("Themes apply immediately, including the subtle theme symbols in panel backgrounds. A language change applies after you restart PersonaBot; the bots are then asked to write to you in that language too.")));
        var keepInTray = new CheckBox { IsChecked = candidate.KeepRunningInTray };
        if (_platform.SupportsSystemTray)
        {
            keepInTray.Content = Loc.Text("Keep PersonaBot running in the system tray when the window closes");
            appearanceBody.Children.Add(keepInTray);
            appearanceBody.Children.Add(UiKit.Hint(Loc.Text("Choose Quit PersonaBot from the tray menu to exit.")));
        }

        // Opening or closing a section is remembered at once, whether or not the rest is saved.
        Border Section(string name, string title, Control body, bool openByDefault, string? summary = null)
        {
            var open = _settings.SettingsSections != null && _settings.SettingsSections.TryGetValue(name, out var saved) ? saved : openByDefault;
            return UiKit.Section(title, body, open, isOpen =>
            {
                Trace.WriteLine($"PersonaBotView.ShowSettingsPanel: section '{name}' {(isOpen ? "opened" : "closed")}");
                _settings.SettingsSections ??= [];
                _settings.SettingsSections[name] = isOpen;
                candidate.SettingsSections[name] = isOpen;
                SaveChatPreferences();
            }, summary);
        }

        StackPanel Fields() => new() { Spacing = 6 };

        // 1 Your account: its own dialog, as it is saved apart from the settings file.
        var account = PersonAccounts.Load();
        Trace.WriteLine($"PersonaBotView.ShowSettingsPanel: account={account?.LinuxUser ?? "none"}, provider={candidate.ProviderType}, model={candidate.Model}, vm running={_vm != null}, syslog={candidate.Logging?.SyslogEnabled}");
        var accountBody = Fields();
        accountBody.Children.Add(UiKit.Hint(account == null
            ? Loc.Text("Your own user, with sudo that never asks for your password, on every Linux computer.")
            : Loc.Format("{0} · Linux user {1} · sudo without a password. Computers installed after you made it run their desktop as you.", account.Name, account.LinuxUser)));
        var accountButton = UiKit.TextButton(account == null ? Loc.Text("Make your account…") : Loc.Text("Change your account…"));
        accountButton.HorizontalAlignment = HorizontalAlignment.Left;
        accountBody.Children.Add(accountButton);

        // 2 AI provider.
        var provider = new ComboBox { ItemsSource = new[] { "OpenAI-compatible", "OpenAI Responses" }, SelectedIndex = candidate.ProviderType == "openai-responses" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var url = new TextBox { Text = candidate.BaseUrl };
        var model = new TextBox { Text = candidate.Model };
        var thinkingLevels = new TextBox { Text = string.Join(", ", candidate.ConfiguredThinkingLevels ?? []), PlaceholderText = Loc.Text("e.g. none,high,max") };
        var key = new TextBox { PasswordChar = '●', PlaceholderText = Loc.Text("Leave blank to keep the saved key") };
        var turns = new NumericUpDown { Minimum = 1, Maximum = 10000, Value = candidate.MaxModelTurns };
        // Automaton's per-model "Max Context Tokens" and "Max Output Tokens"; blank uses Automaton's defaults.
        var maxContext = new TextBox { Text = candidate.MaxContextTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", PlaceholderText = Loc.Format("Blank uses {0:N0}", Settings.DefaultContextTokens) };
        var maxOutput = new TextBox { Text = candidate.MaxOutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", PlaceholderText = Loc.Format("Blank uses {0:N0}", Settings.DefaultOutputTokens) };
        var providerBody = Fields();
        providerBody.Children.Add(RecommendedProvidersPanel(provider, url, model, key, thinkingLevels));
        providerBody.Children.Add(Label(Loc.Text("Provider"))); providerBody.Children.Add(provider);
        providerBody.Children.Add(Label(Loc.Text("API base URL"))); providerBody.Children.Add(url);
        providerBody.Children.Add(Label(Loc.Text("Model"))); providerBody.Children.Add(model);
        providerBody.Children.Add(Label(Loc.Text("Thinking levels"))); providerBody.Children.Add(thinkingLevels);
        providerBody.Children.Add(UiKit.Hint(Loc.Text("Enter the levels your model accepts, in the order the Effort button should cycle. Leave blank for the standard levels.")));
        providerBody.Children.Add(Label(Loc.Text("API key"))); providerBody.Children.Add(key);
        providerBody.Children.Add(Label(Loc.Text("Model turns per instruction"))); providerBody.Children.Add(turns);
        providerBody.Children.Add(Label(Loc.Text("Max context tokens"))); providerBody.Children.Add(maxContext);
        providerBody.Children.Add(UiKit.Hint(Loc.Text("How much the model can read. The chat is compacted (older messages summarised) as it nears this.")));
        providerBody.Children.Add(Label(Loc.Text("Max output tokens"))); providerBody.Children.Add(maxOutput);
        providerBody.Children.Add(UiKit.Hint(Loc.Text("The longest reply the model may write in one go. Raise it for reasoning models that think before answering. Provider changes apply to the next instruction.")));

        // 3 Chat.
        // The positions and helper modes are saved as their English names; the lists show them translated.
        var dockChoices = ChatLayout.Positions.Select(position => new UiKit.Choice(position, Loc.Text(position))).ToList();
        var dock = new ComboBox { ItemsSource = dockChoices, SelectedItem = dockChoices.First(c => c.Id == ChatLayout.NormalizePosition(candidate.ChatDockPosition)), HorizontalAlignment = HorizontalAlignment.Stretch };
        var floating = new CheckBox { Content = Loc.Text("Float the chat over the desktop"), IsChecked = candidate.ChatFloating };
        var opacity = new Slider { Minimum = 40, Maximum = 100, Value = candidate.ChatOverlayOpacity * 100 };
        var suggest = new CheckBox { Content = Loc.Text("Suggest my next reply after the bot answers (Tab takes it)"), IsChecked = candidate.SuggestReplies };
        var chatBody = Fields();
        var sharedClipboard = new CheckBox { Content = Loc.Text("Share text clipboard with the selected Linux computer"), IsChecked = candidate.SharedClipboard };
        var sharedFiles = new CheckBox { Content = Loc.Text("Copy files and folders between Windows and the selected Linux computer"), IsChecked = candidate.SharedFiles };
        if (!_platform.PreferCompactLayout)
        {
            chatBody.Children.Add(sharedClipboard);
            chatBody.Children.Add(sharedFiles);
            chatBody.Children.Add(UiKit.Hint(Loc.Format("Drop onto the guest desktop, or paste Windows files there, to copy into Downloads/PersonaBot. Copy in the Linux file manager, then paste in Windows " +
                "Explorer. Up to 1 GiB and 10,000 entries; links and Android guests are not supported. {0}", _fileTransferStatus)));
            chatBody.Children.Add(UiKit.Hint(Loc.Format("Copy and paste in either direction. Text up to 16 KiB; images and files stay on their original computer. Android guests are not supported. {0}", _clipboardStatus)));
        }
        if (!_platform.PreferCompactLayout)
        {
            chatBody.Children.Add(Label(Loc.Text("Dock position"))); chatBody.Children.Add(dock); chatBody.Children.Add(floating);
            chatBody.Children.Add(Label(Loc.Text("Floating chat opacity · 40–100%"))); chatBody.Children.Add(opacity);
        }
        chatBody.Children.Add(suggest);

        // 3b The helper bot.
        var helperChoices = Mascot.HelperBotMode.All.Select(mode => new UiKit.Choice(mode, Mascot.HelperBotMode.Label(mode))).ToList();
        var helperMode = UiKit.FieldLook(new ComboBox { ItemsSource = helperChoices, SelectedItem = helperChoices.First(c => c.Id == Mascot.HelperBotMode.Normalize(candidate.HelperBot)), HorizontalAlignment = HorizontalAlignment.Stretch });
        var helperWatches = new CheckBox { Content = Loc.Text("In Helpful mode, it glances at what you're doing now and then and offers help (it remembers places you've been)"), IsChecked = candidate.HelperWatches };
        var helperBody = Fields();
        helperBody.Children.Add(Label(Loc.Text("Bot control"))); helperBody.Children.Add(helperMode);
        helperBody.Children.Add(helperWatches);
        helperBody.Children.Add(UiKit.Hint(Loc.Text("In Helpful mode, middle-click the VM screen to ask about that area. This sends a cropped guest screenshot to your AI provider.")));
        helperBody.Children.Add(UiKit.Hint(Loc.Text("It reads the text near your pointer on the desktop (on this PC) and, only when something has changed, sends that text to your AI provider for a remark, at most about once a minute. No pictures are sent.")));
        helperBody.Children.Add(UiKit.Hint(Loc.Text("Helpful: it keeps you company by the pointer and tells you what things do as you go near them. Quiet: it stays in its corner, watching, and says nothing. Off: no bot. It dresses as the persona you have open; the Bot control switch in the desktop toolbar and Shift+F1 change it too, and F1 gives the tour.")));

        // 3c Voice: the bots speak and listen (on this computer).
        var (voiceBody, voiceSummary, applyVoice) = VoiceSettingsSection(candidate);

        // 4 Linux computer.
        var editedMachine = _preview ? null : _machine;
        var machineSettings = editedMachine == null ? candidate : candidate.ForMachine(editedMachine);
        var savedResources = new MachineResources(machineSettings.MemoryMb, machineSettings.DiskGb);
        var machineBody = Fields();
        machineBody.Children.Add(new TextBlock { Text = _vm == null ? Loc.Text("The Linux computer isn't running.") : Loc.Format("Running: {0} cores · {1} MB RAM", _vm.CpuCount, _vm.MemoryMb), TextWrapping = TextWrapping.Wrap });
        if (editedMachine != null)
            machineBody.Children.Add(UiKit.Hint(Loc.Format("RAM and disk settings for {0}.", editedMachine.Name)));
        machineBody.Children.Add(_platform.CreateMachineSettings(machineSettings, editedMachine));
        machineBody.Children.Add(UiKit.Hint(Loc.Text("Restart the computer from PersonaBot to apply CPU, RAM and disk changes. Disks can only grow.")));

        // 5 Logging: Automaton's syslog settings, and whether the machines' own logs go there too.
        var log = candidate.Logging;
        var syslog = new CheckBox { Content = Loc.Text("Send the log to a syslog server"), IsChecked = log.SyslogEnabled, FontWeight = FontWeight.SemiBold };
        var server = new TextBox { Text = log.SyslogServer, PlaceholderText = Loc.Text("Server address, e.g. 192.168.1.10") };
        var port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = log.SyslogPort, FormatString = "0" };
        var severity = UiKit.FieldLook(new ComboBox { ItemsSource = LogSettings.Severities, SelectedItem = LogSettings.Severities.FirstOrDefault(s => string.Equals(s, log.MinimumSeverity, StringComparison.OrdinalIgnoreCase)) ?? "Debug", HorizontalAlignment = HorizontalAlignment.Stretch });
        var machineLogs = new CheckBox { Content = Loc.Text("Include the machines' own logs: QEMU, and each Linux computer's console (kernel, systemd, desktop)"), IsChecked = log.MachineLogs };
        var asyncLog = new CheckBox { Content = Loc.Text("Send in the background, so logging never slows PersonaBot"), IsChecked = log.AsyncLogging };
        var timestamp = new CheckBox { Content = Loc.Text("Timestamp (UTC)"), IsChecked = log.IncludeTimestamp };
        var level = new CheckBox { Content = Loc.Text("Severity"), IsChecked = log.IncludeSeverity };
        var host = new CheckBox { Content = Loc.Text("Host name"), IsChecked = log.IncludeHostname };
        var thread = new CheckBox { Content = Loc.Text("Thread id"), IsChecked = log.IncludeThreadId };
        var syslogFields = Fields();
        var serverRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,130") };
        var serverColumn = new StackPanel { Spacing = 4 }; serverColumn.Children.Add(Label(Loc.Text("Server"))); serverColumn.Children.Add(server);
        var portColumn = new StackPanel { Spacing = 4 }; portColumn.Children.Add(Label(Loc.Text("Port (UDP)"))); portColumn.Children.Add(port);
        Grid.SetColumn(portColumn, 2);
        serverRow.Children.Add(serverColumn); serverRow.Children.Add(portColumn);
        syslogFields.Children.Add(serverRow);
        syslogFields.Children.Add(Label(Loc.Text("Lowest severity sent"))); syslogFields.Children.Add(severity);
        syslogFields.Children.Add(machineLogs);
        syslogFields.Children.Add(UiKit.Hint(Loc.Text("When a Linux computer goes down, its last words (a kernel panic, a crash) arrive here with the reason, tagged [guest …] and [qemu …].")));
        syslogFields.Children.Add(asyncLog);
        syslogFields.Children.Add(Label(Loc.Text("Each line carries")));
        var carries = new WrapPanel();
        foreach (var box in new[] { timestamp, level, host, thread }) { box.Margin = new Thickness(0, 0, 16, 0); carries.Children.Add(box); }
        syslogFields.Children.Add(carries);
        void ShowSyslogFields() => syslogFields.IsEnabled = syslog.IsChecked == true;
        syslog.IsCheckedChanged += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.ShowSettingsPanel: syslog checkbox toggled to {syslog.IsChecked == true}");
            ShowSyslogFields();
        };
        ShowSyslogFields();
        var loggingBody = Fields();
        loggingBody.Children.Add(UiKit.Hint(Loc.Text("Everything PersonaBot and Automaton log, as Automaton's syslog does. Off by default.")));
        loggingBody.Children.Add(syslog);
        loggingBody.Children.Add(syslogFields);

        var sections = new StackPanel();
        sections.Children.Add(Section("appearance", Loc.Text("Appearance and language"), appearanceBody, openByDefault: false, UiAppearance.Current.ToString()));
        sections.Children.Add(Section("account", Loc.Text("Your account"), accountBody, openByDefault: false,
            account == null ? Loc.Text("Not made yet") : $"{account.Name} · {account.LinuxUser}"));
        sections.Children.Add(Section("provider", Loc.Text("AI provider"), providerBody, openByDefault: true, $"{candidate.Model} · {(candidate.ProviderType == "openai-responses" ? "OpenAI Responses" : "OpenAI-compatible")}"));
        sections.Children.Add(Section("chat", Loc.Text("Chat"), chatBody, openByDefault: false, candidate.ChatFloating ? Loc.Text("Floating") : ChatLayout.NormalizePosition(candidate.ChatDockPosition) switch
            {
                "Left" => Loc.Text("Docked left"),
                "Top" => Loc.Text("Docked top"),
                "Bottom" => Loc.Text("Docked bottom"),
                _ => Loc.Text("Docked right")
            }));
        sections.Children.Add(Section("helper", Loc.Text("Helper bot"), helperBody, openByDefault: false, Mascot.HelperBotMode.Label(Mascot.HelperBotMode.Normalize(candidate.HelperBot))));
        sections.Children.Add(Section("voice", Loc.Text("Voice"), voiceBody, openByDefault: false, voiceSummary));
        sections.Children.Add(Section("machine", Loc.Text("Linux computer"), machineBody, openByDefault: false, _vm == null ? Loc.Text("Not running") : Loc.Format("{0} cores · {1} MB", _vm.CpuCount, _vm.MemoryMb)));
        sections.Children.Add(Section("logging", Loc.Text("Logging"), loggingBody, openByDefault: false,
            log.SyslogEnabled ? Loc.Format(log.MachineLogs ? "Syslog to {0}:{1}, with the machines' logs" : "Syslog to {0}:{1}", log.SyslogServer, log.SyslogPort) : Loc.Text("Syslog off")));

        bool Save()
        {
            Trace.WriteLine("PersonaBotView.ShowSettingsPanel: Save settings clicked");
            try
            {
                if (_run != null)
                {
                    Trace.WriteLine("PersonaBotView.ShowSettingsPanel: not saved, a run is active");
                    error.Text = Loc.Text("Stop the current AI instruction before saving provider settings."); return false;
                }
                candidate.ChatDockPosition = (dock.SelectedItem as UiKit.Choice)?.Id ?? "Right";
                candidate.ChatFloating = floating.IsChecked == true; candidate.ChatOverlayOpacity = opacity.Value / 100;
                candidate.ProviderType = provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
                candidate.Model = model.Text?.Trim() ?? "";
                candidate.ReasoningEffort = _settings.ReasoningEffort;
                candidate.Verbosity = _settings.Verbosity;
                candidate.MaxModelTurns = (int)(turns.Value ?? 300);
                candidate.SuggestReplies = suggest.IsChecked == true;
                candidate.Theme = (theme.SelectedItem as UiAppearance.Palette)?.Id ?? "default";
                candidate.Language = (language.SelectedItem as Loc.LanguageChoice)?.Id ?? "system";
                if (_platform.SupportsSystemTray) candidate.KeepRunningInTray = keepInTray.IsChecked == true;
                candidate.DoNotDisturb = _settings.DoNotDisturb;
                candidate.SharedClipboard = sharedClipboard.IsChecked == true;
                candidate.SharedFiles = sharedFiles.IsChecked == true;
                candidate.HelperBot = Mascot.HelperBotMode.Normalize((helperMode.SelectedItem as UiKit.Choice)?.Id);
                candidate.HelperWatches = helperWatches.IsChecked == true;
                applyVoice(candidate);
                candidate.MaxContextTokens = ParseOptionalTokens(maxContext.Text, Loc.Text("Max context tokens"));
                candidate.MaxOutputTokens = ParseOptionalTokens(maxOutput.Text, Loc.Text("Max output tokens"));
                // Reapply the original credential before validating again after a failed save.
                candidate.BaseUrl = _settings.BaseUrl;
                candidate.ProtectedApiKey = _settings.ProtectedApiKey;
                candidate.SetProviderEndpoint(url.Text, key.Text);
                candidate.SetThinkingLevels(thinkingLevels.Text);
                candidate.Logging = new LogSettings
                {
                    SyslogEnabled = syslog.IsChecked == true, SyslogServer = server.Text?.Trim() ?? "", SyslogPort = (int)(port.Value ?? 514),
                    MinimumSeverity = severity.SelectedItem as string ?? "Debug", MachineLogs = machineLogs.IsChecked == true,
                    AsyncLogging = asyncLog.IsChecked == true, IncludeTimestamp = timestamp.IsChecked == true, IncludeSeverity = level.IsChecked == true,
                    IncludeHostname = host.IsChecked == true, IncludeThreadId = thread.IsChecked == true
                };
                Trace.WriteLine($"PersonaBotView.ShowSettingsPanel: saving provider={candidate.ProviderType}, model={candidate.Model}, turns={candidate.MaxModelTurns}, context={candidate.MaxContextTokens?.ToString() ?? "default"}, output={candidate.MaxOutputTokens?.ToString() ?? "default"}, new key={!string.IsNullOrEmpty(key.Text)}, dock={candidate.ChatDockPosition}, floating={candidate.ChatFloating}, syslog={candidate.Logging.SyslogEnabled} {candidate.Logging.SyslogServer}:{candidate.Logging.SyslogPort} min={candidate.Logging.MinimumSeverity}, preview={_preview}");
                if (candidate.Logging.Problem() is { } logProblem) throw new ArgumentException(logProblem);
                // Save VM resources to the same record used by the VM panel and the next cold boot.
                var defaultResources = new MachineResources(_settings.MemoryMb, _settings.DiskGb);
                candidate.MemoryMb = savedResources.MemoryMb;
                candidate.DiskGb = savedResources.DiskGb;
                _platform.ApplyMachineSettings(candidate);
                var resources = new MachineResources(candidate.MemoryMb, candidate.DiskGb);
                if (editedMachine != null)
                {
                    candidate.MemoryMb = defaultResources.MemoryMb;
                    candidate.DiskGb = defaultResources.DiskGb;
                }
                candidate.Validate();
                var resourcesChanged = editedMachine != null && resources != savedResources;
                if (!_preview)
                {
                    if (resourcesChanged && editedMachine != null)
                        PersonaBotDatabase.EnsureReady().ExecuteInTransaction((_, _) =>
                        {
                            resources.Save(editedMachine);
                            candidate.Save();
                        });
                    else candidate.Save();
                }
                // TestingChat holds this settings instance; update it after validation and saving.
                foreach (var property in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.GetMethod?.IsStatic == false && p.Name != nameof(Settings.ApiKey))) property.SetValue(_settings, property.GetValue(candidate));
                _clipboardEpoch++;
                UiAppearance.Configure(_settings.Theme);
                PersonaBotLogging.Apply(_settings.Logging);
                // The helper bot follows at once (saved already with the rest).
                Mascot.HelperBotMode.Set(_settings.HelperBot, _settings, save: false);
                _modelLabel.Text = _settings.Model; ApplyChatLayout(); UpdateThinkingButton();
                if (_chat != null) UpdateContextRing(_chat.ContextUsage);
                CloseModal();
                SetStatus(resourcesChanged ? Loc.Text("Settings saved · Restart this VM to apply its RAM and disk settings")
                    : Loc.Text("Settings saved · Desktop is still running"));
                Trace.WriteLine("PersonaBotView.ShowSettingsPanel: saved");
                return true;
            }
            catch (Exception ex)
            {
                // As before: any problem with the values is shown here, never a crash.
                Trace.WriteLine("PersonaBotView.ShowSettingsPanel: not saved: " + ex);
                error.Text = ex.Message;
                return false;
            }
        }

        var fields = sections.GetLogicalDescendants().OfType<Control>()
            .Where(control => control is TextBox or NumericUpDown or ComboBox or CheckBox or Slider)
            .ToArray();
        var originalValues = fields.Select(SettingsFieldValue).ToArray();
        var editor = new StackPanel { Spacing = 8 };
        editor.Children.Add(sections);
        editor.Children.Add(error);
        var saveSettings = Button(Loc.Text("Save settings"), () => { Save(); }, ButtonKind.Primary);
        editor.Children.Add(saveSettings);

        Action? afterClose = null;
        var confirmation = new StackPanel { Spacing = 12, IsVisible = false };
        confirmation.Children.Add(UiKit.Hint(Loc.Text("Save your changes to Settings before leaving?")));
        var choices = new WrapPanel { ItemSpacing = 8 };
        var keepEditing = Button(Loc.Text("Keep editing"), ReturnToEditor);
        choices.Children.Add(Button(Loc.Text("Save"), () =>
        {
            var next = afterClose;
            ReturnToEditor();
            if (Save()) next?.Invoke();
        }, ButtonKind.Primary));
        choices.Children.Add(Button(Loc.Text("Discard changes"), () =>
        {
            CloseModal();
            afterClose?.Invoke();
        }));
        choices.Children.Add(keepEditing);
        confirmation.Children.Add(choices);

        void ReturnToEditor()
        {
            confirmation.IsVisible = false;
            editor.IsVisible = true;
            saveSettings.Focus();
            afterClose = null;
        }

        void RequestClose(Action? next = null)
        {
            if (confirmation.IsVisible) { ReturnToEditor(); return; }
            if (originalValues.SequenceEqual(fields.Select(SettingsFieldValue)))
            {
                CloseModal();
                next?.Invoke();
                return;
            }
            afterClose = next;
            editor.IsVisible = false;
            confirmation.IsVisible = true;
            keepEditing.Focus();
        }

        accountButton.Click += (_, _) => RequestClose(() => ShowPersonAccountDialog(firstTime: false));
        if (_platform.SupportsHealthCheck && _machines != null)
        {
            var health = Fields();
            health.Children.Add(UiKit.Hint(Loc.Text("Health check stops the selected VM, checks its disk in Tiny Core rescue Linux, then restarts it. Your AI provider receives boot indicators and filesystem check results. Verified repairs keep a backup of the original disk.")));
            foreach (var machine in _machines.All)
            {
                var row = new WrapPanel { ItemSpacing = 8 };
                row.Children.Add(Label(machine.Name));
                row.Children.Add(HealthCheckButton(machine, next => RequestClose(next)));
                if (HealthReportButton(machine, next => RequestClose(next)) is { } report) row.Children.Add(report);
                health.Children.Add(row);
            }
            sections.Children.Add(Section("health", Loc.Text("VM health checks"), health, openByDefault: false));
        }
        var form = new StackPanel { Children = { editor, confirmation } };
        ShowModal(Loc.Text("Settings"), form, maxWidth: 780, requestClose: () => RequestClose());
        Trace.WriteLine("PersonaBotView.ShowSettingsPanel exit");
    }

    private static object? SettingsFieldValue(Control control) => control switch
    {
        TextBox text => text.Text ?? "",
        NumericUpDown number => number.Value,
        ComboBox choice => choice.SelectedIndex,
        CheckBox option => option.IsChecked,
        Slider slider => slider.Value,
        _ => null
    };

    /// <summary>A whole number of tokens typed in Settings (commas and spaces allowed), or null when blank.</summary>
    internal static int? ParseOptionalTokens(string? text, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var cleaned = (text ?? "").Replace(",", "").Replace(" ", "").Replace("_", "").Trim();
        if (cleaned.Length == 0) return null;
        return int.TryParse(cleaned, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException(Loc.Format("{0} must be a whole number of tokens, or blank.", label));
    }
}
