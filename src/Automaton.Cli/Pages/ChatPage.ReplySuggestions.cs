using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Pages;

internal sealed partial class ChatPage
{
    private CancellationTokenSource? _replySuggestionCancellation;
    private long _replySuggestionEpoch;
    private string? _replySuggestion;
    private Func<bool>? _replySuggestionOwnerIsCurrent;
    internal Task ReplySuggestionCompletion { get; private set; } = Task.CompletedTask;
    internal string? ReplySuggestion { get { lock (_lock) return _replySuggestion; } }
    private bool CanOfferReplySuggestion => _initialized && !_disposed && !_interactions.IsClosed && !_isAssistantBusy && !_isConversationSwitching && !_automationEnabled &&
        _queuedInputs.Count == 0 && _attachmentPaths.Count == 0 && string.IsNullOrEmpty(_inputField?.Text) && !_inputChannel.Reader.TryPeek(out _) &&
        BackgroundControlsAllowed;

    internal void InvalidateReplySuggestion() => InvalidateReplySuggestion(refreshUi: true);

    private void InvalidateReplySuggestion(bool refreshUi)
    {
        CancellationTokenSource? cancellation;
        lock (_lock)
        {
            _replySuggestionEpoch++; cancellation = _replySuggestionCancellation; _replySuggestionCancellation = null;
            _replySuggestion = null; _replySuggestionOwnerIsCurrent = null;
        }
        CancelSafely(cancellation);
        if (refreshUi) UpdateUi();
        else RunOnUiThread(() =>
        {
            if (_inputField == null) return;
            _inputField.Placeholder = null;
            _inputField.SetNeedsDisplay();
        });
    }

    internal Task GenerateReplySuggestionAsync(Func<CancellationToken, Task<ReplySuggestionBody>> generate,
        CancellationToken applicationToken, Func<bool>? ownerIsCurrent = null)
    {
        InvalidateReplySuggestion();
        lock (_lock)
        {
            if (!ReplySuggestionCompletion.IsCompleted) return ReplySuggestionCompletion;
            if (!CanOfferReplySuggestion || !OwnerCurrent(ownerIsCurrent)) return Task.CompletedTask;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(applicationToken);
            cancellation.CancelAfter(TimeSpan.FromSeconds(15)); _replySuggestionCancellation = cancellation;
            var epoch = _replySuggestionEpoch; var scope = _inputScope; var draft = Interlocked.Read(ref _composerTextVersion);
            return ReplySuggestionCompletion = GenerateAsync();

            async Task GenerateAsync()
            {
                try
                {
                    var response = await generate(cancellation.Token).ConfigureAwait(false);
                    cancellation.Token.ThrowIfCancellationRequested();
                    var clean = CliReplySuggestions.Clean(response.Suggestion).Suggestion;
                    lock (_lock)
                    {
                        if (_replySuggestionEpoch != epoch || _inputScope != scope || Interlocked.Read(ref _composerTextVersion) != draft ||
                            !CanOfferReplySuggestion || !OwnerCurrent(ownerIsCurrent)) return;
                        _replySuggestion = clean; _replySuggestionOwnerIsCurrent = ownerIsCurrent;
                    }
                    UpdateUi();
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception ex) { AutomatonDebug.Log($"[CLI ReplySuggestion] Optional result skipped: {ex.GetType().Name}"); }
                finally
                {
                    lock (_lock) if (ReferenceEquals(_replySuggestionCancellation, cancellation)) _replySuggestionCancellation = null;
                    cancellation.Dispose();
                }
            }
        }
    }

    internal bool UseReplySuggestion()
    {
        string? text;
        lock (_lock)
        {
            if (!CanOfferReplySuggestion) return false;
            text = OwnerCurrent(_replySuggestionOwnerIsCurrent) ? _replySuggestion : null;
            if (!string.IsNullOrEmpty(text)) _inputField?.SetText(text, moveCursorToEnd: true);
        }
        if (string.IsNullOrEmpty(text)) { InvalidateReplySuggestion(); return false; }
        InvalidateReplySuggestion();
        UpdateInputFieldHeight(); FocusInput();
        return true;
    }

    private static bool OwnerCurrent(Func<bool>? current)
    {
        try { return current?.Invoke() != false; }
        catch (Exception ex) { AutomatonDebug.Log($"[CLI ReplySuggestion] Owner validation failed: {ex.GetType().Name}"); return false; }
    }
}
