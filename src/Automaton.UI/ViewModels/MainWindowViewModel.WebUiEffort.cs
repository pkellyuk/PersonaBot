using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The thinking-effort button the WebUI shows, mirroring the desktop's.
/// </summary>
/// <remarks>
/// A cycling button rather than a list, because that is what the desktop is and
/// the two should not disagree about what a click does. The level belongs to the
/// chat, so two threads against the same model can think at different depths -
/// which is exactly why this had to be per-chat state and not an app setting.
/// </remarks>
public partial class MainWindowViewModel
{
    private bool _webUiEffortWired;

    /// <inheritdoc />
    public event EventHandler? EffortChanged;

    private void StartWebUiEffortWatch()
    {
        if (_webUiEffortWired)
        {
            return;
        }

        _webUiEffortWired = true;
        PropertyChanged += OnWebUiEffortPropertyChanged;
        AutomatonDebug.Log("[WebUi] effort watch started");
    }

    private void OnWebUiEffortPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ActiveChatReasoningEffort) or nameof(ActiveChatReasoningEffortLabel))
        {
            RaiseWebUiEffortChanged();
        }
    }

    /// <inheritdoc />
    public string BuildEffortJson()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildEffortJson);
        }

        var session = _currentChatSession;

        return JsonSerializer.Serialize(new
        {
            @event = "EffortUpdate",
            // The desktop's own button face, so the two read identically.
            label = ActiveChatReasoningEffortLabel,
            effort = ActiveChatReasoningEffort ?? string.Empty,
            tooltip = ActiveChatReasoningEffortTooltip,
            // A transcript-only chat shows its owner's level but must not write
            // settings back to it.
            canChange = session is { IsReadOnly: false },
        });
    }

    /// <inheritdoc />
    public async Task CycleEffortAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_currentChatSession is null)
            {
                AutomatonDebug.LogWarning("[WebUi] effort cycle ignored - no chat is open");
                return;
            }

            // The desktop's own command, which rebuilds the provider for a local
            // chat and leaves a remote one to the device that answers it.
            await CycleActiveChatReasoningEffortCommand.ExecuteAsync(null);
            AutomatonDebug.Log($"[WebUi] thinking effort is now '{ActiveChatReasoningEffort}'");
        });
    }

    internal void RaiseWebUiEffortChanged()
    {
        if (EffortChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiEffortChanged);
            return;
        }

        try
        {
            EffortChanged.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] effort notification failed: {ex.Message}");
        }
    }
}
