using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Questions from tools, mirrored to browsers.
/// </summary>
/// <remarks>
/// <para>
/// The same problem permission prompts had, and worse: a question blocks the
/// turn, and until now it could only ever be answered at one screen. A chat
/// driven from a browser stopped dead on a dialog the person driving it could
/// not see, with nothing on their screen to say why.
/// </para>
/// <para>
/// Like the permission mirror, this shows the desktop's own pending question
/// rather than replacing it. Both read the same state and answer through
/// <see cref="MainWindowViewModel.ResolvePendingQuestion"/>, so whichever
/// surface answers first settles it and the others close.
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{
    private bool _webUiQuestionWired;

    /// <inheritdoc />
    public event EventHandler? QuestionChanged;

    private void StartWebUiQuestionWatch()
    {
        if (_webUiQuestionWired)
        {
            return;
        }

        _webUiQuestionWired = true;
        PropertyChanged += OnWebUiQuestionPropertyChanged;
        AutomatonDebug.Log("[WebUi] question watch started");
    }

    private void OnWebUiQuestionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShowQuestionDialog)
            or nameof(QuestionDialogTitle)
            or nameof(QuestionDialogMessage)
            or nameof(QuestionDialogMultiSelect)
            or nameof(HasQuestionDialogOptions))
        {
            RaiseWebUiQuestionChanged();
        }
    }

    /// <inheritdoc />
    public string BuildQuestionJson()
    {
        // The options are an Avalonia collection rebuilt on the UI thread as each
        // question arrives, and a browser can ask at any moment.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildQuestionJson);
        }

        try
        {
            var options = _questionDialogOptions
                .Select(option => new
                {
                    label = option.Label ?? string.Empty,
                    description = option.Description ?? string.Empty,
                })
                .ToList();

            return JsonSerializer.Serialize(new
            {
                @event = "QuestionRequest",
                show = ShowQuestionDialog,
                title = QuestionDialogTitle ?? "Question",
                message = QuestionDialogMessage ?? string.Empty,
                multiSelect = QuestionDialogMultiSelect,
                options,
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] question projection failed: {ex.Message}");
            return JsonSerializer.Serialize(new
            {
                @event = "QuestionRequest",
                show = false,
                title = "Question",
                message = string.Empty,
                multiSelect = false,
                options = Array.Empty<object>(),
            });
        }
    }

    /// <inheritdoc />
    public async Task AnswerQuestionAsync(IReadOnlyList<string> selectedOptions, string freeText)
    {
        AutomatonDebug.Log($"[WebUi] Enter {nameof(AnswerQuestionAsync)} - options={selectedOptions?.Count ?? 0}, typedLength={freeText?.Length ?? 0}");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ShowQuestionDialog)
            {
                // Already answered, at the desktop or by another browser.
                AutomatonDebug.Log("[WebUi] question answer ignored - nothing is pending");
                return;
            }

            var typed = (freeText ?? string.Empty).Trim();
            var picked = (selectedOptions ?? [])
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => label.Trim())
                .ToList();

            if (picked.Count == 0 && typed.Length == 0)
            {
                // An empty frame is not an answer, and resolving on one would
                // hand the model a blank as though someone had chosen it.
                AutomatonDebug.LogWarning("[WebUi] question answer ignored - nothing selected and nothing typed");
                return;
            }

            // Only labels the question actually offered. A browser is untrusted
            // input, and an invented label would reach the model as though the
            // person had picked it.
            var offered = _questionDialogOptions
                .Select(option => option.Label ?? string.Empty)
                .ToList();
            var recognised = picked
                .Where(label => offered.Any(candidate => string.Equals(candidate, label, StringComparison.Ordinal)))
                .ToList();

            if (recognised.Count != picked.Count)
            {
                AutomatonDebug.LogWarning($"[WebUi] question answer dropped {picked.Count - recognised.Count} option(s) the question never offered");
            }

            if (recognised.Count == 0 && typed.Length == 0)
            {
                AutomatonDebug.LogWarning("[WebUi] question answer ignored - no recognised option and nothing typed");
                return;
            }

            AutomatonDebug.Log($"[WebUi] question answered from a browser - options={recognised.Count}, typed={typed.Length > 0}");

            ResolvePendingQuestion(new QuestionResponse
            {
                Answer = typed.Length > 0 ? typed : string.Join(", ", recognised),
                SelectedOptions = recognised,
            });
        });

        AutomatonDebug.Log($"[WebUi] Exit {nameof(AnswerQuestionAsync)}");
    }

    internal void RaiseWebUiQuestionChanged()
    {
        if (QuestionChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiQuestionChanged);
            return;
        }

        try
        {
            QuestionChanged.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] question notification failed: {ex.Message}");
        }
    }
}
