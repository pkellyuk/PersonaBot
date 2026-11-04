using Automaton.Cli.Widgets;
using System.Globalization;
using Terminal.Gui;

namespace Automaton.Cli.Services;

internal sealed partial class SettingsDialog
{
    private readonly CliPromptTemplateEdit? _promptEdit;
    private TextView? _promptField;
    private TextField? _maxTokensField, _contextTokensField, _temperatureField;
    private TextField? _recentMessagesField, _summaryCharactersField;

    private void BuildCategorizedLayout(View general, FrameView providers, FrameView editor, FrameView remote, FrameView logging, FrameView device)
    {
        var tabs = new TabView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ColorScheme = Colors.Dialog };
        _themeSelector!.Width = Dim.Fill(1);
        _maxTokensField = Field(general, "Output tokens", _workingAppConfig.Llm.MaxTokens?.ToString(CultureInfo.InvariantCulture) ?? "", 3);
        _contextTokensField = Field(general, "Context tokens", _workingAppConfig.Llm.ContextLimitTokens.ToString(CultureInfo.InvariantCulture), 4);
        _temperatureField = Field(general, "Temperature (0–2)", _workingAppConfig.Llm.Temperature?.ToString(CultureInfo.InvariantCulture) ?? "", 5);
        _recentMessagesField = Field(general, "Recent messages", _workingAppConfig.Llm.RecentMessagesToKeep.ToString(CultureInfo.InvariantCulture), 6);
        _summaryCharactersField = Field(general, "Summary characters", _workingAppConfig.Llm.SummaryMaxCharacters.ToString(CultureInfo.InvariantCulture), 7);
        general.Add(new Label("Compaction adapts history and summaries.\nProvider caps apply. Local chats only.")
            { X = 1, Y = 9, Width = Dim.Fill(1), Height = 3 });
        general.Add(new Label($"CLI profile: {_configPath}") { X = 1, Y = 13, Width = Dim.Fill(1), Height = 3 });
        general.BringSubviewToFront(_themeSelector);

        providers.X = 0; providers.Y = 0; providers.Width = Dim.Fill(); providers.Height = 7;
        _providerListView!.Height = 2;
        var providerButtons = Descendants(providers).OfType<Button>().ToArray();
        for (var i = 0; i < providerButtons.Length; i++) { providerButtons[i].X = (i % 2) * 13; providerButtons[i].Y = 2 + i / 2; providerButtons[i].Width = 12; }
        editor.X = 0; editor.Y = 7; editor.Width = Dim.Fill(); editor.Height = 10;
        Reflow(editor, "Name", _providerNameField!, 1);
        Reflow(editor, "Type", _providerTypeField!, 2);
        Reflow(editor, "API Key", _providerApiKeyField!, 3);
        Reflow(editor, "Base URL", _providerBaseUrlField!, 4);
        Reflow(editor, "Model", _providerModelField!, 5);
        Reflow(editor, "Max Context Tokens", _providerMaxContextField!, 6, "Context tokens");
        _providerStatusLabel!.X = 0; _providerStatusLabel.Y = 17; _providerStatusLabel.Width = Dim.Fill();
        var providerPage = new View { Width = Dim.Fill(), Height = 19 };
        providerPage.Add(providers, editor, _providerStatusLabel);

        remote.X = 0; remote.Y = 0; remote.Width = Dim.Fill(); remote.Height = 14;
        _remoteModeRadioGroup!.X = 14; _remoteModeRadioGroup.Y = 0;
        Reflow(remote, "Listen Port:", _remoteListenPortField!, 3);
        Reflow(remote, "Server:", _remoteServerField!, 4);
        Reflow(remote, "Port:", _remoteServerPortField!, 5);
        Reflow(remote, "Shared Key:", _remoteSharedKeyField!, 6);
        AddRelayTrust(remote);
        _remoteStatusLabel!.Y = 8;

        logging.X = 0; logging.Y = 0; logging.Width = Dim.Fill(); logging.Height = 17;
        _syslogEnabledCheckBox!.X = 0; _syslogEnabledCheckBox.Y = 0;
        Reflow(logging, "Server IP:", _syslogServerIpField!, 1);
        Reflow(logging, "Port:", _syslogServerPortField!, 2);
        var severity = Descendants(logging).OfType<Label>().First(label => label.Text.ToString() == "Min Severity:");
        severity.X = 0; severity.Y = 4; severity.Width = 14;
        _syslogSeverityRadioGroup!.X = 14; _syslogSeverityRadioGroup.Y = 4; _syslogSeverityRadioGroup.Height = 4;
        var flags = new[] { _syslogAsyncCheckBox!, _syslogTimestampCheckBox!, _syslogSeverityCheckBox!, _syslogHostnameCheckBox!, _syslogThreadIdCheckBox! };
        for (var i = 0; i < flags.Length; i++) { flags[i].X = 0; flags[i].Y = 8 + i; flags[i].Width = Dim.Fill(1); }
        _syslogStatusLabel!.Y = 14;

        device.X = 0; device.Y = 0; device.Width = Dim.Fill(); device.Height = 9;
        Reflow(device, "Name:", _deviceNameField!, 0);
        _deviceIdLabel!.Y = 2; _deviceIdLabel.Height = 2;
        _devicePlatformLabel!.Y = 4;
        _deviceOverrideNote!.Y = 6; _deviceOverrideNote.Height = 2;

        var prompts = new View { Width = Dim.Fill(), Height = Dim.Fill() };
        prompts.Add(new Label("Assistant system instructions. Blank uses the CLI default. Changes apply to the next local turn, including resumed chats.")
        { X = 0, Y = 0, Width = Dim.Fill(), Height = 3 });
        _promptField = new CliTextView { X = 0, Y = 3, Width = Dim.Fill(), Height = Dim.Fill(2), WordWrap = true,
            Text = _promptEdit?.Original ?? "", ColorScheme = Colors.Base, ReadOnly = _promptEdit == null, AllowsTab = false };
        var reset = new Button("Reset default") { X = 0, Y = Pos.AnchorEnd(1), Enabled = _promptEdit != null };
        reset.Clicked += () => _promptField.Text = "";
        var help = new Button("Placeholders") { X = Pos.Right(reset) + 1, Y = Pos.AnchorEnd(1) };
        help.Clicked += () => MessageBox.Query("Prompt placeholders", CliPromptTemplates.Placeholders, "Close");
        prompts.Add(_promptField, reset, help);

        if (!_providersOnly) tabs.AddTab(Category("General", Scroll(general, 16)), true);
        if (!_providersOnly) tabs.AddTab(Category("Permissions", BuildPermissionSettings()), false);
        tabs.AddTab(Category("Providers", Scroll(providerPage, 19)), _providersOnly);
        tabs.AddTab(Category("Model options", BuildProviderOptions()), false);
        if (!_providersOnly)
        {
            tabs.AddTab(Category("Prompts", prompts), false);
            tabs.AddTab(Category("Connection", Scroll(remote, 14)), false);
            tabs.AddTab(Category("Logging", Scroll(logging, 17)), false);
            tabs.AddTab(Category("Device", Scroll(device, 9)), false);
        }
        _mainStatusLabel!.X = 0; _mainStatusLabel.Y = Pos.AnchorEnd(2); _mainStatusLabel.Height = 1; _mainStatusLabel.Width = Dim.Fill();
        _mainStatusLabel.Text = "Save applies changes. Close discards.";
        _dialog!.Add(tabs, _mainStatusLabel);
        foreach (var control in Descendants(_dialog))
            if (control is Label or FrameView or RadioGroup or CheckBox) control.ColorScheme = Colors.Dialog;
    }

    private static TabView.Tab Category(string name, View body)
    {
        // TabView 1.x hosts the children of Tab.View. Preserve the scroll
        // control itself instead of moving its internal content out of it.
        var wrapper = new View(); wrapper.Add(body);
        foreach (var control in Descendants(body))
        {
            if (control is Label or FrameView or RadioGroup or CheckBox) control.ColorScheme = Colors.Dialog;
            // Terminal.Gui 1.x binds radio acceptance only to Space. Keep
            // settings operable with arrows and Enter, without submitting Save.
            if (control is RadioGroup radio) radio.AddKeyBinding(Key.Enter, Command.Accept);
            if (control is CheckBox check) check.AddKeyBinding(Key.Enter, Command.ToggleChecked);
        }
        return new TabView.Tab(name, wrapper);
    }

    private static ScrollView Scroll(View content, int height)
    {
        var scroll = new ScrollView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(),
            ShowHorizontalScrollIndicator = false, ShowVerticalScrollIndicator = true, ColorScheme = Colors.Dialog };
        content.X = 0; content.Y = 0; content.Width = Dim.Fill(1); content.Height = height;
        scroll.Add(content);
        foreach (var control in Descendants(content))
        {
            if (control.CanFocus) control.Enter += _ => Reveal(control);
        }
        scroll.LayoutStarted += _ =>
        {
            var width = Math.Max(1, scroll.Bounds.Width - 1);
            content.Width = width;
            scroll.ContentSize = new Size(width, height);
        };
        return scroll;
        void Reveal(View control)
        {
            if (scroll.Bounds.Height <= 0) return;
            var y = control.Frame.Y;
            var parent = control.SuperView;
            while (parent != null && parent != content) { y += parent.Frame.Y; parent = parent.SuperView; }
            if (parent != content) return;
            var top = -scroll.ContentOffset.Y;
            var bottom = y + Math.Min(control.Frame.Height, scroll.Bounds.Height);
            var next = y < top ? y : bottom > top + scroll.Bounds.Height ? bottom - scroll.Bounds.Height : top;
            scroll.ContentOffset = new Point(0, Math.Clamp(next, 0, Math.Max(0, height - scroll.Bounds.Height)));
        }
    }

    private static TextField Field(View parent, string label, string value, int row)
    {
        parent.Add(new Label(label) { X = 1, Y = row, Width = 20, Height = 1 });
        var field = new CliTextField(value) { X = 22, Y = row, Width = Dim.Fill(1) };
        parent.Add(field); return field;
    }

    private static void Reflow(FrameView frame, string labelText, TextField field, int row, string? caption = null)
    {
        var label = Descendants(frame).OfType<Label>().First(item => item.Text.ToString() == labelText);
        label.X = 0; label.Y = row; label.Width = 14; label.Height = 1;
        if (caption != null) label.Text = caption;
        field.X = 14; field.Y = row; field.Width = Dim.Fill(1);
    }

    private static IEnumerable<View> Descendants(View view)
    {
        foreach (var child in view.Subviews) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }

    private bool SaveGeneralSettings()
    {
        if (_maxTokensField == null) return true;
        var output = _maxTokensField.Text.ToString() ?? "";
        var context = _contextTokensField!.Text.ToString() ?? "";
        var temperature = _temperatureField!.Text.ToString() ?? "";
        if ((output.Length > 0 && (!int.TryParse(output, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap) || cap <= 0)) ||
            !int.TryParse(context, NumberStyles.Integer, CultureInfo.InvariantCulture, out var window) || window <= 0 ||
            (temperature.Length > 0 && (!double.TryParse(temperature, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0 || value > 2)))
        { _mainStatusLabel!.Text = "Use positive token counts and a temperature between 0 and 2."; return false; }
        if ((_promptField?.Text.ToString()?.Length ?? 0) > CliPromptTemplates.MaximumCharacters)
        { _mainStatusLabel!.Text = $"Assistant instructions exceed {CliPromptTemplates.MaximumCharacters:N0} characters."; return false; }
        var recentText = _recentMessagesField?.Text.ToString();
        var summaryText = _summaryCharactersField?.Text.ToString();
        // Preserve existing fallback values on an unrelated/no-op save. Only
        // newly edited limits must satisfy the form's positive-count contract.
        var recentChanged = recentText != _originalConfig.Llm.RecentMessagesToKeep.ToString(CultureInfo.InvariantCulture);
        var summaryChanged = summaryText != _originalConfig.Llm.SummaryMaxCharacters.ToString(CultureInfo.InvariantCulture);
        if (!int.TryParse(recentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recent) || recent <= 0 && recentChanged)
        { _mainStatusLabel!.Text = "Recent messages must be a positive integer."; return false; }
        if (!int.TryParse(summaryText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var summary) || summary <= 0 && summaryChanged)
        { _mainStatusLabel!.Text = "Summary characters must be a positive integer."; return false; }
        // Core's transcript budget multiplies this setting by four.
        if (summary > int.MaxValue / 4 && summaryChanged)
        { _mainStatusLabel!.Text = "Summary characters must be at most 536870911."; return false; }
        var mode = (Automaton.Core.Models.ConnectionMode)(_remoteModeRadioGroup?.SelectedItem ?? 0);
        if ((mode == Automaton.Core.Models.ConnectionMode.Master && !ValidPort(_remoteListenPortField)) ||
            (mode == Automaton.Core.Models.ConnectionMode.Slave && (!ValidPort(_remoteServerPortField) || string.IsNullOrWhiteSpace(_remoteServerField?.Text.ToString()))) ||
            (mode != Automaton.Core.Models.ConnectionMode.None && string.IsNullOrWhiteSpace(_remoteSharedKeyField?.Text.ToString())))
        { _mainStatusLabel!.Text = "Connection needs a server/listen port (1–65535) and a shared key."; return false; }
        if (_syslogEnabledCheckBox?.Checked == true && (!ValidPort(_syslogServerPortField) || string.IsNullOrWhiteSpace(_syslogServerIpField?.Text.ToString())))
        { _mainStatusLabel!.Text = "Logging needs a server address and a port from 1 to 65535."; return false; }
        if (!ValidateRelayTrust()) return false;
        if (!SavePermissionSettings()) return false;
        _workingAppConfig.Llm.MaxTokens = output.Length == 0 ? null : int.Parse(output, CultureInfo.InvariantCulture);
        _workingAppConfig.Llm.ContextLimitTokens = window;
        _workingAppConfig.Llm.Temperature = temperature.Length == 0 ? null : double.Parse(temperature, CultureInfo.InvariantCulture);
        _workingAppConfig.Llm.RecentMessagesToKeep = recent;
        _workingAppConfig.Llm.SummaryMaxCharacters = summary;
        return true;
    }

    private static bool ValidPort(TextField? field) =>
        int.TryParse(field?.Text.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;
}
