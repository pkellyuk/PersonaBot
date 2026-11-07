using System;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Settings -> Group chat (MULTICHAT.md §6.1): whether the local MCP endpoint that agent members
/// join through is served, and on which port. It only ever listens on 127.0.0.1.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    private bool _groupChatMcpEnabled = true;

    [ObservableProperty]
    private decimal? _groupChatMcpPort = GroupChatConfig.DefaultMcpPort;

    private bool _groupChatMcpChanged;

    /// <summary>Called while the settings load, so the saved values show without marking a change.</summary>
    private SettingsOperationResult LoadGroupChatSettings()
    {
        return RunSettingsStep("[SETTINGS]->[GROUPCHAT]->[LOADING]", "Load group chat settings", () =>
        {
            var settings = _config.GroupChat ?? new GroupChatConfig();
            GroupChatMcpEnabled = settings.McpEnabled;
            GroupChatMcpPort = settings.EffectivePort;
            _groupChatMcpChanged = false;
            AutomatonDebug.Log($"[SETTINGS]->[GROUPCHAT]->[LOADING] mcpEnabled={GroupChatMcpEnabled}, port={GroupChatMcpPort}");
        });
    }

    /// <summary>Called by Save, before the config is written.</summary>
    private void ApplyGroupChatSettings()
    {
        var settings = _config.GroupChat ??= new GroupChatConfig();
        var port = GroupChatMcpPort is >= 1 and <= 65535 ? (int)GroupChatMcpPort.Value : GroupChatConfig.DefaultMcpPort;
        _groupChatMcpChanged = settings.McpEnabled != GroupChatMcpEnabled || settings.EffectivePort != port;
        settings.McpEnabled = GroupChatMcpEnabled;
        settings.McpPort = port;
        AutomatonDebug.Log($"[SETTINGS]->[GROUPCHAT]->[SAVING] mcpEnabled={settings.McpEnabled}, port={settings.McpPort}, changed={_groupChatMcpChanged}");
    }

    /// <summary>Called by Save once the config is written: a changed endpoint restarts on the new values.</summary>
    private void AfterGroupChatSettingsSaved()
    {
        if (!_groupChatMcpChanged)
        {
            return;
        }

        _groupChatMcpChanged = false;
        GroupChatSettingsEvents.RaiseMcpSettingsSaved();
    }

    partial void OnGroupChatMcpEnabledChanged(bool value) => MarkSettingsChanged();

    partial void OnGroupChatMcpPortChanged(decimal? value) => MarkSettingsChanged();
}
