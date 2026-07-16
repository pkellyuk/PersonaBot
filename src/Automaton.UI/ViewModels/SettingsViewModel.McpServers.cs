using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Mcp.Integration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One MCP server row in the Settings page. Mirrors <see cref="McpServerConfig"/> with
/// string-friendly fields (environment/headers as KEY=VALUE lines) for easy editing.
/// </summary>
public partial class McpServerItem : ObservableObject
{
    public Action<McpServerItem>? OnPropertyChange { get; set; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _transport = McpServerConfig.TransportStdio;

    [ObservableProperty]
    private string _command = string.Empty;

    [ObservableProperty]
    private string _arguments = string.Empty;

    [ObservableProperty]
    private string _workingDirectory = string.Empty;

    [ObservableProperty]
    private string _environmentText = string.Empty;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _headersText = string.Empty;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    private string _toolTimeoutSecondsText = string.Empty;

    /// <summary>Live status line ("Connected — 12 tools", "Failed: ...", "Testing...").</summary>
    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isTesting;

    public bool IsStdio => string.Equals(Transport, McpServerConfig.TransportStdio, StringComparison.OrdinalIgnoreCase);
    public bool IsHttp => string.Equals(Transport, McpServerConfig.TransportHttp, StringComparison.OrdinalIgnoreCase);
    public bool IsWebSocket => string.Equals(Transport, McpServerConfig.TransportWebSocket, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for URL-based transports (http and ws) that share the URL/headers fields.</summary>
    public bool IsRemote => IsHttp || IsWebSocket;

    /// <summary>Short one-line summary shown in the server list.</summary>
    public string Summary => IsRemote
        ? (string.IsNullOrWhiteSpace(Url) ? $"{Transport} — no URL set" : Url)
        : (string.IsNullOrWhiteSpace(Command) ? "stdio — no command set" : $"{Command} {Arguments}".Trim());

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.PropertyName == nameof(Transport))
        {
            OnPropertyChanged(nameof(IsStdio));
            OnPropertyChanged(nameof(IsHttp));
            OnPropertyChanged(nameof(IsWebSocket));
            OnPropertyChanged(nameof(IsRemote));
        }

        if (e.PropertyName is nameof(Transport) or nameof(Command) or nameof(Arguments) or nameof(Url))
        {
            OnPropertyChanged(nameof(Summary));
        }

        // Status fields are runtime-only; touching them must not mark settings dirty.
        if (e.PropertyName is not (nameof(StatusText) or nameof(IsTesting) or nameof(Summary) or nameof(IsStdio) or nameof(IsHttp) or nameof(IsWebSocket) or nameof(IsRemote)))
        {
            OnPropertyChange?.Invoke(this);
        }
    }
}

public partial class SettingsViewModel : ViewModelBase
{
    public ObservableCollection<McpServerItem> McpServers { get; } = new();

    [ObservableProperty]
    private McpServerItem? _selectedMcpServer;

    /// <summary>Raised after a save that changed the MCP server list, so the host can reconnect.</summary>
    public event EventHandler? McpServersChanged;

    private McpConnectionManager? _mcpConnectionManager;

    /// <summary>
    /// Live connection manager (null on platforms without MCP support). Set by the host
    /// view-model after construction; enables live status display in the list.
    /// </summary>
    public McpConnectionManager? McpConnectionManager
    {
        get => _mcpConnectionManager;
        set
        {
            if (ReferenceEquals(_mcpConnectionManager, value))
            {
                return;
            }

            if (_mcpConnectionManager != null)
            {
                _mcpConnectionManager.StatusChanged -= OnMcpManagerStatusChanged;
            }

            _mcpConnectionManager = value;
            if (_mcpConnectionManager != null)
            {
                _mcpConnectionManager.StatusChanged += OnMcpManagerStatusChanged;
            }

            RefreshMcpStatuses();
        }
    }

    public IReadOnlyList<string> AvailableMcpTransports { get; } = new[]
    {
        McpServerConfig.TransportStdio,
        McpServerConfig.TransportHttp,
        McpServerConfig.TransportWebSocket
    };

    public bool CanDeleteSelectedMcpServer => SelectedMcpServer != null;

    partial void OnSelectedMcpServerChanged(McpServerItem? value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedMcpServer));
    }

    private void OnMcpManagerStatusChanged()
    {
        Dispatcher.UIThread.Post(RefreshMcpStatuses);
    }

    private SettingsOperationResult LoadMcpServers()
    {
        return RunSettingsStep("[SETTINGS]->[MCP]->[LOADING]", "Load MCP server settings", () =>
        {
            McpServers.Clear();
            foreach (var server in _config.McpServers)
            {
                McpServers.Add(CreateMcpServerItem(server));
            }

            SelectedMcpServer = McpServers.FirstOrDefault();
            RefreshMcpStatuses();
            AutomatonDebug.Log($"[SETTINGS]->[MCP]->[LOADING] Loaded {McpServers.Count} MCP server(s)");
        });
    }

    private McpServerItem CreateMcpServerItem(McpServerConfig server)
    {
        return new McpServerItem
        {
            Name = server.Name,
            Transport = NormalizeTransport(server.Transport),
            Command = server.Command ?? string.Empty,
            Arguments = server.Arguments ?? string.Empty,
            WorkingDirectory = server.WorkingDirectory ?? string.Empty,
            EnvironmentText = FormatKeyValueLines(server.Environment),
            Url = server.Url ?? string.Empty,
            HeadersText = FormatKeyValueLines(server.Headers),
            IsEnabled = server.Enabled,
            ToolTimeoutSecondsText = server.ToolTimeoutSeconds > 0 ? server.ToolTimeoutSeconds.ToString() : string.Empty,
            OnPropertyChange = _ => MarkSettingsChanged()
        };
    }

    [RelayCommand]
    private void AddMcpServer()
    {
        var index = McpServers.Count + 1;
        var name = $"mcp-server-{index}";
        while (McpServers.Any(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            index++;
            name = $"mcp-server-{index}";
        }

        var item = new McpServerItem
        {
            Name = name,
            Transport = McpServerConfig.TransportStdio,
            IsEnabled = true,
            OnPropertyChange = _ => MarkSettingsChanged()
        };

        McpServers.Add(item);
        SelectedMcpServer = item;
        MarkSettingsChanged();
        StatusMessage = $"Added MCP server: {name} — configure it, Test, then Save Changes";
        OnPropertyChanged(nameof(CanDeleteSelectedMcpServer));
    }

    [RelayCommand]
    private void DeleteMcpServer(McpServerItem? server)
    {
        var target = server ?? SelectedMcpServer;
        if (target == null)
        {
            return;
        }

        McpServers.Remove(target);
        SelectedMcpServer = McpServers.FirstOrDefault();
        MarkSettingsChanged();
        StatusMessage = $"Removed MCP server: {target.Name} (Save Changes to apply)";
        OnPropertyChanged(nameof(CanDeleteSelectedMcpServer));
    }

    [RelayCommand]
    private async Task TestMcpServerAsync(McpServerItem? server)
    {
        var target = server ?? SelectedMcpServer;
        if (target == null)
        {
            return;
        }

        var validationError = ValidateMcpServerItem(target);
        if (validationError != null)
        {
            target.StatusText = $"Invalid: {validationError}";
            return;
        }

        AutomatonDebug.Log($"[SETTINGS]->[MCP]->[TESTING] Testing MCP server '{target.Name}'");
        target.IsTesting = true;
        target.StatusText = "Testing connection…";
        try
        {
            var status = await McpConnectionManager.TestServerAsync(BuildMcpServerConfig(target));
            if (status.IsConnected)
            {
                var toolPreview = status.ToolNames.Take(8).ToList();
                var suffix = status.ToolNames.Count > toolPreview.Count ? ", …" : string.Empty;
                target.StatusText = $"OK — {status.ToolCount} tool(s): {string.Join(", ", toolPreview)}{suffix}";
            }
            else
            {
                target.StatusText = $"Failed: {status.Error}";
            }
        }
        catch (Exception ex)
        {
            target.StatusText = $"Failed: {ex.Message}";
            AutomatonDebug.LogError($"[SETTINGS]->[MCP]->[TESTING] Test of '{target.Name}' threw: {ex.Message}");
        }
        finally
        {
            target.IsTesting = false;
        }
    }

    /// <summary>
    /// Pushes live connection status from the manager into the list items.
    /// </summary>
    private void RefreshMcpStatuses()
    {
        var manager = _mcpConnectionManager;
        if (manager == null)
        {
            return;
        }

        List<McpServerStatus> statuses;
        try
        {
            statuses = manager.GetStatuses().ToList();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[SETTINGS]->[MCP] Failed to read MCP statuses: {ex.Message}");
            return;
        }

        foreach (var item in McpServers)
        {
            if (item.IsTesting)
            {
                continue;
            }

            var status = statuses.FirstOrDefault(entry => string.Equals(entry.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (status == null)
            {
                item.StatusText = item.IsEnabled ? "Not connected" : "Disabled";
            }
            else if (status.IsConnected)
            {
                item.StatusText = $"Connected — {status.ToolCount} tool(s)";
            }
            else
            {
                item.StatusText = $"Failed: {status.Error}";
            }
        }
    }

    private List<string> ValidateMcpServers()
    {
        var errors = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in McpServers)
        {
            if (string.IsNullOrWhiteSpace(item.Name))
            {
                errors.Add("MCP server: name is required");
                continue;
            }

            if (!seenNames.Add(item.Name.Trim()))
            {
                errors.Add($"MCP server '{item.Name}': duplicate name");
            }

            if (!item.IsEnabled)
            {
                continue;
            }

            var itemError = ValidateMcpServerItem(item);
            if (itemError != null)
            {
                errors.Add($"MCP server '{item.Name}': {itemError}");
            }
        }

        return errors;
    }

    private static string? ValidateMcpServerItem(McpServerItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Name))
        {
            return "name is required";
        }

        if (item.IsHttp)
        {
            if (string.IsNullOrWhiteSpace(item.Url) ||
                !Uri.TryCreate(item.Url.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return "a valid http(s) URL is required";
            }
        }
        else if (item.IsWebSocket)
        {
            if (string.IsNullOrWhiteSpace(item.Url) ||
                !Uri.TryCreate(item.Url.Trim(), UriKind.Absolute, out var wsUri) ||
                (wsUri.Scheme != Uri.UriSchemeWs && wsUri.Scheme != Uri.UriSchemeWss))
            {
                return "a valid ws(s):// URL is required";
            }
        }
        else if (string.IsNullOrWhiteSpace(item.Command))
        {
            return "a command is required (e.g. npx, uvx, node)";
        }

        if (!string.IsNullOrWhiteSpace(item.ToolTimeoutSecondsText) &&
            (!int.TryParse(item.ToolTimeoutSecondsText.Trim(), out var timeout) || timeout < 0))
        {
            return "tool timeout must be a non-negative number of seconds";
        }

        var environmentError = ValidateKeyValueLines(item.EnvironmentText, "environment variable");
        if (environmentError != null)
        {
            return environmentError;
        }

        return ValidateKeyValueLines(item.HeadersText, "header");
    }

    private static string? ValidateKeyValueLines(string text, string label)
    {
        foreach (var line in SplitLines(text))
        {
            if (!line.Contains('='))
            {
                return $"{label} '{line}' must use KEY=VALUE form";
            }
        }

        return null;
    }

    private static McpServerConfig BuildMcpServerConfig(McpServerItem item)
    {
        _ = int.TryParse(item.ToolTimeoutSecondsText?.Trim(), out var timeoutSeconds);

        return new McpServerConfig
        {
            Name = item.Name.Trim(),
            Transport = NormalizeTransport(item.Transport),
            Command = string.IsNullOrWhiteSpace(item.Command) ? null : item.Command.Trim(),
            Arguments = string.IsNullOrWhiteSpace(item.Arguments) ? null : item.Arguments.Trim(),
            WorkingDirectory = string.IsNullOrWhiteSpace(item.WorkingDirectory) ? null : item.WorkingDirectory.Trim(),
            Environment = ParseKeyValueLines(item.EnvironmentText),
            Url = string.IsNullOrWhiteSpace(item.Url) ? null : item.Url.Trim(),
            Headers = ParseKeyValueLines(item.HeadersText),
            Enabled = item.IsEnabled,
            ToolTimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 0
        };
    }

    private static string NormalizeTransport(string? transport)
    {
        if (string.Equals(transport, McpServerConfig.TransportHttp, StringComparison.OrdinalIgnoreCase))
        {
            return McpServerConfig.TransportHttp;
        }

        if (string.Equals(transport, McpServerConfig.TransportWebSocket, StringComparison.OrdinalIgnoreCase))
        {
            return McpServerConfig.TransportWebSocket;
        }

        return McpServerConfig.TransportStdio;
    }

    private List<McpServerConfig> BuildMcpServerConfigs()
    {
        return McpServers.Select(BuildMcpServerConfig).ToList();
    }

    private static Dictionary<string, string> ParseKeyValueLines(string text)
    {
        var result = new Dictionary<string, string>();
        foreach (var line in SplitLines(text))
        {
            var separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();
            if (key.Length > 0)
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static string FormatKeyValueLines(Dictionary<string, string> values)
    {
        return values.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, values.Select(pair => $"{pair.Key}={pair.Value}"));
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length > 0)
            {
                yield return line;
            }
        }
    }
}
