using Automaton.Cli.Widgets;
using Terminal.Gui;

namespace Automaton.Cli.Services;

internal sealed partial class SettingsDialog
{
    private TextField? _relayPinField;
    private Label? _relayTrustLabel;
    private CliRelayPinEdit? _relayPinEdit;

    private void AddRelayTrust(View remote)
    {
        remote.Add(new Label("SHA-256 pin:") { X = 0, Y = 7, Width = 14, Height = 1 });
        _relayPinField = new CliTextField("") { X = 14, Y = 7, Width = Dim.Fill(1), Height = 1, ColorScheme = Colors.Base };
        _relayTrustLabel = new Label("") { X = 0, Y = 9, Width = Dim.Fill(1), Height = 4 };
        remote.Add(_relayPinField, _relayTrustLabel);
        _remoteServerField!.TextChanged += _ => RefreshRelayTrust();
        _remoteServerPortField!.TextChanged += _ => RefreshRelayTrust();
    }

    private void RefreshRelayTrust()
    {
        if (_relayPinField == null) return;
        var endpoint = _remoteModeRadioGroup?.SelectedItem == (int)Automaton.Core.Models.ConnectionMode.Slave
            ? CliRelayCertificatePolicy.TryEndpoint(_remoteServerField?.Text.ToString(), _remoteServerPortField?.Text.ToString()) : null;
        _relayPinField.Enabled = endpoint != null;
        if (_relayPinEdit?.Endpoint != endpoint)
        {
            _relayPinEdit = endpoint == null ? null : CliRelayCertificatePolicy.BeginEdit(endpoint);
            _relayPinField.Text = _relayPinEdit?.Edited ?? "";
        }
        _relayTrustLabel!.Text = endpoint == null ? "Choose Slave and a valid relay host/port to edit trust." :
            $"Trust for {endpoint}\nBlank: accept the relay certificate, as the desktop does. A pin accepts only that certificate. Save reconnects after trust changes.";
    }

    private bool ValidateRelayTrust()
    {
        if (_remoteModeRadioGroup?.SelectedItem != (int)Automaton.Core.Models.ConnectionMode.Slave) return true;
        RefreshRelayTrust();
        if (_relayPinEdit == null) { _mainStatusLabel!.Text = "Relay server must be a hostname/IP without a URL, path or credentials."; return false; }
        try { CliRelayCertificatePolicy.Normalize(_relayPinField?.Text.ToString()); return true; }
        catch (ArgumentException ex) { _mainStatusLabel!.Text = ex.Message; return false; }
    }
}
