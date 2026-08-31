using System;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Files a browser stages to go with its next message.
/// </summary>
/// <remarks>
/// The staging itself is the desktop's: uploads land in the same
/// <see cref="MainWindowViewModel.PendingAttachments"/> collection the composer
/// uses, prepared by the same <c>AttachmentPreparer</c>. So a browser gets the
/// same accepted types, the same 32 MB ceiling, the same image downscaling and
/// the same error wording, and the pending files are picked up by the existing
/// send path without it knowing where they came from.
/// </remarks>
public partial class MainWindowViewModel
{
    private bool _webUiAttachmentsWired;

    /// <inheritdoc />
    public event EventHandler? AttachmentsChanged;

    private void StartWebUiAttachmentWatch()
    {
        if (_webUiAttachmentsWired)
        {
            return;
        }

        _webUiAttachmentsWired = true;
        PendingAttachments.CollectionChanged += OnWebUiAttachmentsChanged;
        AutomatonDebug.Log("[WebUi] attachment watch started");
    }

    private void OnWebUiAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (AttachmentsChanged is null)
        {
            return;
        }

        try
        {
            AttachmentsChanged.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A browser transport fault must never propagate into the view-model.
            AutomatonDebug.LogWarning($"[WebUi] attachment notification failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public string BuildAttachmentsJson()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(BuildAttachmentsJson);
        }

        var items = PendingAttachments
            .Select(a => new
            {
                id = a.Attachment.Id,
                name = a.FileName,
                kind = a.Attachment.Kind,
                size = a.Attachment.ByteSize,
                // Preparation can succeed with a complaint - an image too large to
                // inline, say - so the file stays staged and the reason travels
                // with it rather than being swallowed.
                error = a.Error,
            })
            .ToList();

        return JsonSerializer.Serialize(new { @event = "AttachmentsUpdate", items });
    }

    /// <inheritdoc />
    public async Task<WebUiAttachResult> AttachAsync(string fileName, byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return WebUiAttachResult.Rejected("That file was empty.");
        }

        if (bytes.LongLength > AttachmentPreparer.MaxAttachmentBytes)
        {
            // Also checked at the endpoint before the body is read; this guards
            // the view-model regardless of how it was reached.
            return WebUiAttachResult.Rejected(
                $"That file is over the {AttachmentPreparer.MaxAttachmentBytes / (1024 * 1024)} MB attachment limit.");
        }

        // Staging with nothing open would attach to a chat the person cannot see.
        if (_currentChatSession is null)
        {
            return WebUiAttachResult.Rejected("No chat is open. Pick one from the list first.");
        }

        if (_currentChatSession.IsReadOnly)
        {
            return WebUiAttachResult.Rejected("This chat is read-only.");
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
                await AddAttachmentFromBytesAsync(SanitiseFileName(fileName), bytes));

            return WebUiAttachResult.Ok();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] attach failed for '{fileName}': {ex.Message}");
            return WebUiAttachResult.Rejected($"Could not read that file: {ex.Message}");
        }
    }

    /// <summary>
    /// Reduces an uploaded name to its last segment. The name is chosen by the
    /// caller, and it is used to pick an extension and shown in the composer, so
    /// a path is stripped rather than trusted.
    /// </summary>
    private static string SanitiseFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "attachment";
        }

        var trimmed = fileName.Replace('\\', '/');
        var lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            trimmed = trimmed[(lastSlash + 1)..];
        }

        trimmed = trimmed.Trim().TrimStart('.');
        return string.IsNullOrWhiteSpace(trimmed) ? "attachment" : trimmed;
    }

    /// <inheritdoc />
    public async Task RemoveAttachmentAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var match = PendingAttachments.FirstOrDefault(a =>
                string.Equals(a.Attachment.Id, id, StringComparison.Ordinal));

            if (match is null)
            {
                return;
            }

            PendingAttachments.Remove(match);
            match.Dispose();
        });
    }

    /// <inheritdoc />
    public async Task ClearAttachmentsAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var attachment in PendingAttachments)
            {
                attachment.Dispose();
            }

            PendingAttachments.Clear();
        });
    }
}
