using System;
using System.ComponentModel;
using System.Text.Json;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The generating indicator the WebUI shows.
/// </summary>
/// <remarks>
/// <para>
/// The Shell already draws this - a pulsing dot beside the status text, and a
/// Stop button that enables only while a turn is running - all driven by the
/// <c>GenerationStatus</c> event it has always understood. Nothing was feeding
/// it, so a browser sat looking idle throughout a reply. This supplies the
/// master's real state; no new rendering was needed.
/// </para>
/// <para>
/// <see cref="MainWindowViewModel.IsProcessing"/> and
/// <see cref="MainWindowViewModel.StatusText"/> are the same two values the
/// desktop's own indicator binds to, so the two surfaces cannot disagree about
/// whether the model is working.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    private DispatcherTimer? _webUiStatusTimer;
    private bool _webUiStatusWired;

    /// <inheritdoc />
    public event EventHandler? StatusChanged;

    private void StartWebUiStatusWatch()
    {
        if (_webUiStatusWired)
        {
            return;
        }

        _webUiStatusWired = true;
        PropertyChanged += OnWebUiStatusPropertyChanged;
        AutomatonDebug.Log("[WebUi] status watch started");
    }

    private void OnWebUiStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsProcessing) or nameof(StatusText))
        {
            RaiseWebUiStatusChanged();

            // The tree marks the working chat with its own pulse, and that flag
            // comes from the same processing state - so it goes stale here too.
            if (e.PropertyName == nameof(IsProcessing))
            {
                RaiseWebUiTreeChanged();
            }
        }
    }

    /// <inheritdoc />
    public string BuildStatusJson()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildStatusJson);
        }

        bool busy = IsProcessing;

        // The Shell falls back to "LLM busy" / "Ready" on an empty string, which
        // is the right wording anyway when the view-model has nothing specific.
        string text = string.IsNullOrWhiteSpace(StatusText) ? string.Empty : StatusText;

        return JsonSerializer.Serialize(new
        {
            @event = "GenerationStatus",
            isBusy = busy,
            statusText = text,
        });
    }

    /// <summary>
    /// Debounced, like the transcript: a turn flips these properties several
    /// times as it starts, streams and settles.
    /// </summary>
    internal void RaiseWebUiStatusChanged()
    {
        if (StatusChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiStatusChanged);
            return;
        }

        _webUiStatusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _webUiStatusTimer.Stop();
        _webUiStatusTimer.Tick -= OnWebUiStatusTick;
        _webUiStatusTimer.Tick += OnWebUiStatusTick;
        _webUiStatusTimer.Start();
    }

    private void OnWebUiStatusTick(object? sender, EventArgs e)
    {
        _webUiStatusTimer?.Stop();

        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A browser transport fault must never propagate into the view-model.
            AutomatonDebug.LogWarning($"[WebUi] status notification failed: {ex.Message}");
        }
    }
}
