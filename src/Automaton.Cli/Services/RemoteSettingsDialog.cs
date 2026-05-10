using System.Text.Json;
using Automaton.Core.Models;
using Terminal.Gui;
using NStack;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class RemoteSettingsDialog
{
    private readonly ConnectionConfig _workingConfig;

    private Dialog? _dialog;
    private RadioGroup? _modeRadioGroup;
    private TextField? _listenPortField;
    private TextField? _serverField;
    private TextField? _serverPortField;
    private TextField? _sharedKeyField;
    private CheckBox? _generateCertCheckBox;
    private Label? _statusLabel;
    private Label? _currentStatusLabel;
    private bool _saved;

    public RemoteSettingsDialog(ConnectionConfig config)
    {
        _workingConfig = CloneConfig(config);
    }

    public RemoteSettingsDialogResult Show()
    {
        var saveButton = new Button("Save")
        {
            IsDefault = true
        };
        var cancelButton = new Button("Close");

        saveButton.Clicked += SaveAndClose;
        cancelButton.Clicked += () => TuiApplication.RequestStop();

        // Use terminal dimensions if available, otherwise default
        var terminalWidth = TuiApplication.Top?.Frame.Width ?? 80;
        var terminalHeight = TuiApplication.Top?.Frame.Height ?? 24;
        var dialogWidth = Math.Min(terminalWidth - 2, 100);
        var dialogHeight = Math.Min(terminalHeight - 2, 35);

        _dialog = new Dialog("Remote Connection Settings", dialogWidth, dialogHeight, saveButton, cancelButton)
        {
            ColorScheme = Colors.Dialog
        };

        BuildLayout();
        LoadConfigIntoEditor();

        TuiApplication.Run(_dialog);
        return _saved
            ? new RemoteSettingsDialogResult(true, CloneConfig(_workingConfig))
            : new RemoteSettingsDialogResult(false, null);
    }

    private void BuildLayout()
    {
        if (_dialog == null)
        {
            return;
        }

        var titleLabel = new Label("Configure Master/Slave remote connection settings.")
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = 1
        };

        // Connection Mode Section - more compact
        var modeFrame = new FrameView("Connection Mode")
        {
            X = 1,
            Y = Pos.Bottom(titleLabel) + 1,
            Width = 28,
            Height = 5
        };

        _modeRadioGroup = new RadioGroup(new ustring[] {
            ustring.Make("Disabled"),
            ustring.Make("Master"),
            ustring.Make("Slave")
        })
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill()
        };
        _modeRadioGroup.SelectedItemChanged += args => OnModeChanged(args.SelectedItem);

        modeFrame.Add(_modeRadioGroup);

        // Master Settings Section - compact
        var masterFrame = new FrameView("Master (Host)")
        {
            X = Pos.Right(modeFrame) + 1,
            Y = Pos.Top(modeFrame),
            Width = Dim.Fill(1),
            Height = 5
        };

        var listenPortLabel = new Label("Listen Port:")
        {
            X = 0,
            Y = 0,
            Width = 12
        };
        _listenPortField = new TextField("8443")
        {
            X = 13,
            Y = 0,
            Width = 8
        };

        var certLabel = new Label("Cert: auto-gen")
        {
            X = 0,
            Y = 2,
            Width = Dim.Fill(),
            ColorScheme = Colors.Base
        };

        masterFrame.Add(listenPortLabel, _listenPortField, certLabel);

        // Slave Settings Section - compact
        var slaveFrame = new FrameView("Slave (Connect)")
        {
            X = 1,
            Y = Pos.Bottom(modeFrame) + 1,
            Width = 45,
            Height = 4
        };

        var serverLabel = new Label("Server:")
        {
            X = 0,
            Y = 0,
            Width = 8
        };
        _serverField = new TextField("https://localhost")
        {
            X = 9,
            Y = 0,
            Width = Dim.Fill()
        };

        var serverPortLabel = new Label("Port:")
        {
            X = 0,
            Y = 2,
            Width = 8
        };
        _serverPortField = new TextField("8443")
        {
            X = 9,
            Y = 2,
            Width = 8
        };

        slaveFrame.Add(serverLabel, _serverField, serverPortLabel, _serverPortField);

        // Authentication Section - compact
        var authFrame = new FrameView("Authentication")
        {
            X = Pos.Right(slaveFrame) + 1,
            Y = Pos.Top(slaveFrame),
            Width = Dim.Fill(1),
            Height = 4
        };

        var sharedKeyLabel = new Label("Shared Key:")
        {
            X = 0,
            Y = 0,
            Width = 12
        };
        _sharedKeyField = new TextField(string.Empty)
        {
            X = 13,
            Y = 0,
            Width = Dim.Fill(),
            Secret = true
        };

        authFrame.Add(sharedKeyLabel, _sharedKeyField);

        // Current Status Section - compact
        var statusFrame = new FrameView("Current Status")
        {
            X = 1,
            Y = Pos.Bottom(slaveFrame) + 1,
            Width = Dim.Fill(1),
            Height = 3
        };

        _currentStatusLabel = new Label("Status will appear after save.")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            ColorScheme = Colors.Base
        };

        statusFrame.Add(_currentStatusLabel);

        // Status message
        _statusLabel = new Label(string.Empty)
        {
            X = 1,
            Y = Pos.Bottom(statusFrame) + 1,
            Width = Dim.Fill(1),
            Height = 1,
            ColorScheme = Colors.Base
        };

        _dialog.Add(titleLabel, modeFrame, masterFrame, slaveFrame, authFrame, statusFrame, _statusLabel);
        UpdateUiState();
        SetStatus("Configure remote connection settings. Save applies changes.", isError: false);
    }

    private void LoadConfigIntoEditor()
    {
        if (_modeRadioGroup == null) return;

        _modeRadioGroup.SelectedItem = (int)_workingConfig.Mode;
        _listenPortField!.Text = _workingConfig.Master.ListenPort.ToString();
        _serverField!.Text = _workingConfig.Slave.Server ?? string.Empty;
        _serverPortField!.Text = _workingConfig.Slave.Port.ToString();
        _sharedKeyField!.Text = _workingConfig.Auth.SharedKey ?? string.Empty;
    }

    private void PullEditorState()
    {
        if (_modeRadioGroup == null) return;

        _workingConfig.Mode = (ConnectionMode)_modeRadioGroup.SelectedItem;

        if (int.TryParse(_listenPortField!.Text?.ToString(), out var listenPort))
        {
            _workingConfig.Master.ListenPort = listenPort;
        }

        _workingConfig.Slave.Server = _serverField!.Text?.ToString();
        if (int.TryParse(_serverPortField!.Text?.ToString(), out var serverPort))
        {
            _workingConfig.Slave.Port = serverPort;
        }

        _workingConfig.Auth.SharedKey = _sharedKeyField!.Text?.ToString();
    }

    private void OnModeChanged(int selectedIndex)
    {
        UpdateUiState();
    }

    private void UpdateUiState()
    {
        if (_modeRadioGroup == null || _dialog == null) return;

        var mode = (ConnectionMode)_modeRadioGroup.SelectedItem;
        var isMaster = mode == ConnectionMode.Master;
        var isSlave = mode == ConnectionMode.Slave;

        // Enable/disable master settings
        _listenPortField!.Enabled = isMaster;

        // Enable/disable slave settings
        _serverField!.Enabled = isSlave;
        _serverPortField!.Enabled = isSlave;

        // Shared key is always editable
    }

    private void SaveAndClose()
    {
        PullEditorState();
        var validationErrors = Validate();
        if (validationErrors.Count > 0)
        {
            SetStatus(string.Join("  ", validationErrors), isError: true);
            return;
        }

        _saved = true;
        UpdateCurrentStatus();
        SetStatus("Settings saved. Restart or use '/connection' to apply.", isError: false);
    }

    private List<string> Validate()
    {
        var errors = new List<string>();

        if (int.TryParse(_listenPortField!.Text?.ToString(), out var listenPort))
        {
            if (listenPort < 1 || listenPort > 65535)
            {
                errors.Add("Listen port must be between 1 and 65535.");
            }
        }
        else
        {
            errors.Add("Invalid listen port number.");
        }

        if (int.TryParse(_serverPortField!.Text?.ToString(), out var serverPort))
        {
            if (serverPort < 1 || serverPort > 65535)
            {
                errors.Add("Server port must be between 1 and 65535.");
            }
        }
        else
        {
            errors.Add("Invalid server port number.");
        }

        return errors;
    }

    private void UpdateCurrentStatus()
    {
        var mode = _workingConfig.Mode switch
        {
            ConnectionMode.None => "Disabled",
            ConnectionMode.Master => "Master (Hosting)",
            ConnectionMode.Slave => "Slave (Connecting)",
            _ => "Unknown"
        };

        var endpoint = _workingConfig.Mode == ConnectionMode.Master
            ? $"Listening on port {_workingConfig.Master.ListenPort}"
            : _workingConfig.Mode == ConnectionMode.Slave
                ? $"Will connect to {_workingConfig.Slave.Server}:{_workingConfig.Slave.Port}"
                : string.Empty;

        _currentStatusLabel!.Text = $"Mode: {mode}\n{endpoint}";
    }

    private void SetStatus(string message, bool isError)
    {
        if (_statusLabel == null) return;

        _statusLabel.Text = message;
        _statusLabel.ColorScheme = isError ? Colors.Error : Colors.Base;
    }

    private static ConnectionConfig CloneConfig(ConnectionConfig config)
    {
        return new ConnectionConfig
        {
            Mode = config.Mode,
            Auth = new SharedAuthSettings
            {
                SharedKey = config.Auth.SharedKey
            },
            Master = new MasterConnectionSettings
            {
                ListenPort = config.Master.ListenPort,
                CertificateThumbprint = config.Master.CertificateThumbprint,
                CertificatePath = config.Master.CertificatePath
            },
            Slave = new SlaveConnectionSettings
            {
                Server = config.Slave.Server,
                Port = config.Slave.Port
            }
        };
    }
}

public sealed record RemoteSettingsDialogResult(bool Saved, ConnectionConfig? Config);
