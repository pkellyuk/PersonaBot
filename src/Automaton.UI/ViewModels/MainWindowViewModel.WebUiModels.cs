using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The model picker the WebUI shows, mirroring the desktop's.
/// </summary>
/// <remarks>
/// <para>
/// Like the tree, this is a projection of what the desktop already has:
/// <see cref="MainWindowViewModel.AvailableChatModels"/> is rebuilt per chat by
/// navigation, and assigning <see cref="MainWindowViewModel.SelectedChatModel"/>
/// runs the existing change handler, which records the override on the session
/// and applies it. A browser therefore switches models through the same path as
/// the desktop dropdown, and the choice is scoped to the current chat in the
/// same way.
/// </para>
/// <para>
/// <see cref="MainWindowViewModel.CanSelectChatModel"/> is sent along rather
/// than inferred, so a browser greys the picker out for the same reasons the
/// desktop does - a read-only chat, or one that is mid-generation.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    /// <summary>
    /// Key for the "use the chat's default" entry. Anything else is a
    /// provider and model pair joined by <see cref="WebUiModelKeySeparator"/>.
    /// </summary>
    private const string WebUiDefaultModelKey = "default";

    /// <summary>
    /// Separator inside a model key. Two colons, because a provider key or model
    /// id may itself contain a single one (as "openai:gpt-4" style ids do).
    /// </summary>
    private const string WebUiModelKeySeparator = "::";

    private DispatcherTimer? _webUiModelsTimer;
    private bool _webUiModelsWired;

    /// <inheritdoc />
    public event EventHandler? ModelsChanged;

    /// <summary>
    /// Starts watching the model list. Called alongside the transcript mirror
    /// and tree watch once the master decides to serve browsers.
    /// </summary>
    private void StartWebUiModelWatch()
    {
        if (_webUiModelsWired)
        {
            return;
        }

        _webUiModelsWired = true;
        AvailableChatModels.CollectionChanged += OnWebUiModelsCollectionChanged;
        PropertyChanged += OnWebUiModelsPropertyChanged;
        AutomatonDebug.Log("[WebUi] model watch started");
    }

    private void OnWebUiModelsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        RaiseWebUiModelsChanged();

    private void OnWebUiModelsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // IsProcessing matters as much as the selection: it is what makes the
        // desktop picker unavailable mid-turn, and the browser must follow.
        if (e.PropertyName is nameof(SelectedChatModel)
            or nameof(CanSelectChatModel)
            or nameof(IsProcessing))
        {
            RaiseWebUiModelsChanged();
        }
    }

    /// <summary>Builds the key a browser sends back to choose this option.</summary>
    private static string WebUiModelKey(ChatModelOption option) =>
        option.IsDefault
            ? WebUiDefaultModelKey
            : string.Concat(option.ProviderKey, WebUiModelKeySeparator, option.ModelId);

    /// <inheritdoc />
    public string BuildModelsJson()
    {
        // AvailableChatModels is an Avalonia collection rebuilt on the UI thread
        // by navigation, and a browser can ask at any moment.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildModelsJson);
        }

        try
        {
            var selectedKey = SelectedChatModel is null ? null : WebUiModelKey(SelectedChatModel);

            var models = AvailableChatModels
                .Select(option =>
                {
                    var key = WebUiModelKey(option);
                    return new
                    {
                        key,
                        label = option.Label,
                        isDefault = option.IsDefault,
                        selected = key == selectedKey,
                    };
                })
                .ToList();

            // The picker lists what can be chosen; these say what is actually
            // answering. A browser showed only the former, so it repeated the
            // request back rather than reporting the turn.
            var session = _currentChatSession;
            var resolved = session == null || string.IsNullOrWhiteSpace(session.ResolvedModelId)
                ? null
                : string.IsNullOrWhiteSpace(session.ResolvedProviderKey)
                    ? session.ResolvedModelId
                    : ConversationModelResolver.FormatProviderLabel(session.ResolvedProviderKey!, session.ResolvedModelId!);

            return JsonSerializer.Serialize(new
            {
                @event = "ModelsUpdate",
                canSelect = CanSelectChatModel,
                models,
                resolved,
                resolvedBaseUrl = session?.ResolvedBaseUrl,
                substitutionReason = session?.ModelSubstitutionReason,
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] model projection failed: {ex.Message}");
            return JsonSerializer.Serialize(new
            {
                @event = "ModelsUpdate",
                canSelect = false,
                models = Array.Empty<object>(),
            });
        }
    }

    /// <inheritdoc />
    public async Task SelectModelAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!CanSelectChatModel)
            {
                AutomatonDebug.LogWarning("[WebUi] model switch ignored - not selectable right now");
                return;
            }

            var option = AvailableChatModels.FirstOrDefault(candidate => WebUiModelKey(candidate) == key);
            if (option is null)
            {
                AutomatonDebug.LogWarning($"[WebUi] model switch ignored - no option for key '{key}'");
                return;
            }

            AutomatonDebug.Log($"[WebUi] browser switched model to '{option.Label}'");

            // Assigning the property is the switch: the generated change handler
            // records the override on the session and applies it, exactly as the
            // desktop dropdown does.
            SelectedChatModel = option;
        });
    }

    /// <summary>
    /// Debounced: navigation clears and refills the collection, which would
    /// otherwise fan several payloads out per chat switch.
    /// </summary>
    internal void RaiseWebUiModelsChanged()
    {
        if (ModelsChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiModelsChanged);
            return;
        }

        _webUiModelsTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _webUiModelsTimer.Stop();
        _webUiModelsTimer.Tick -= OnWebUiModelsTick;
        _webUiModelsTimer.Tick += OnWebUiModelsTick;
        _webUiModelsTimer.Start();
    }

    private void OnWebUiModelsTick(object? sender, EventArgs e)
    {
        _webUiModelsTimer?.Stop();

        try
        {
            ModelsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A browser transport fault must never propagate into the view-model.
            AutomatonDebug.LogWarning($"[WebUi] model notification failed: {ex.Message}");
        }
    }
}
