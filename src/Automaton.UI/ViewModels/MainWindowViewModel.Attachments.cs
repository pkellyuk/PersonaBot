using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Composer attachments: files and images staged alongside the typed message until it
/// is sent.
///
/// The list lives on the view model rather than the session for the same reason
/// <c>InputText</c> does - it is what is currently in the composer, and the composer is
/// shared across threads.
/// </summary>
public partial class MainWindowViewModel
{
    private AsyncRelayCommand? _attachFilesCommand;
    private RelayCommand<ChatAttachmentViewModel>? _removeAttachmentCommand;
    private RelayCommand? _clearAttachmentsCommand;

    /// <summary>Files staged for the next send, in the order the user added them.</summary>
    public ObservableCollection<ChatAttachmentViewModel> PendingAttachments { get; } = new();

    public bool HasPendingAttachments => PendingAttachments.Count > 0;

    public ICommand AttachFilesCommand => _attachFilesCommand ??= new AsyncRelayCommand(AttachFilesAsync);

    public ICommand RemoveAttachmentCommand =>
        _removeAttachmentCommand ??= new RelayCommand<ChatAttachmentViewModel>(RemoveAttachment);

    public ICommand ClearAttachmentsCommand => _clearAttachmentsCommand ??= new RelayCommand(ClearAttachments);

    /// <summary>
    /// Wired from the constructor so the composer's attachment strip appears and
    /// disappears with the list, and Send re-evaluates when text is empty but a file
    /// has just been attached.
    /// </summary>
    private void InitializeAttachments()
    {
        PendingAttachments.CollectionChanged += OnPendingAttachmentsChanged;
    }

    private void OnPendingAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(CanSend));
        _sendMessageCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>Opens the picker and stages whatever the user chose.</summary>
    private async Task AttachFilesAsync()
    {
        var paths = await StoragePickers.PickFilesAsync("Attach files");
        if (paths.Count > 0)
        {
            await AddAttachmentsFromPathsAsync(paths);
        }
    }

    /// <summary>
    /// Stages files by path. Used by the picker, by drag-and-drop onto the composer,
    /// and by pasting files copied in the file manager.
    /// </summary>
    public async Task AddAttachmentsFromPathsAsync(IReadOnlyList<string> paths)
    {
        AutomatonDebug.LogInfo($"MainWindowViewModel.AddAttachmentsFromPathsAsync: {paths.Count} path(s)");

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            // A dropped folder is almost always a mistake rather than a request to
            // attach everything under it, so say so instead of guessing.
            if (Directory.Exists(path))
            {
                UpdateSessionStatus(
                    _currentChatSession,
                    $"'{Path.GetFileName(path)}' is a folder - attach individual files instead.",
                    false);
                continue;
            }

            var attachment = await AttachmentPreparer.PrepareFromFileAsync(path);
            AddPrepared(attachment);
        }
    }

    /// <summary>
    /// Stages bytes that have no file behind them - a clipboard image, most commonly.
    /// Runs the encode off the UI thread because a full-resolution screenshot takes
    /// long enough to decode and downscale to drop frames.
    /// </summary>
    public async Task AddAttachmentFromBytesAsync(string fileName, byte[] bytes)
    {
        AutomatonDebug.LogInfo($"MainWindowViewModel.AddAttachmentFromBytesAsync: '{fileName}', {bytes.Length} bytes");
        var attachment = await Task.Run(() => AttachmentPreparer.Prepare(fileName, bytes));
        AddPrepared(attachment);
    }

    private void AddPrepared(ChatAttachment attachment)
    {
        PendingAttachments.Add(new ChatAttachmentViewModel(attachment));

        var status = string.IsNullOrEmpty(attachment.Error)
            ? $"Attached {attachment.FileName}."
            : $"Could not attach {attachment.FileName}: {attachment.Error}";
        UpdateSessionStatus(_currentChatSession, status, false);
    }

    private void RemoveAttachment(ChatAttachmentViewModel? attachment)
    {
        if (attachment == null)
        {
            return;
        }

        PendingAttachments.Remove(attachment);
        attachment.Dispose();
    }

    private void ClearAttachments()
    {
        foreach (var attachment in PendingAttachments)
        {
            attachment.Dispose();
        }
        PendingAttachments.Clear();
    }

    /// <summary>
    /// Hands the staged attachments to the outgoing message and empties the composer
    /// strip, mirroring what sending does to <c>InputText</c>.
    ///
    /// The view models are handed on rather than disposed: the sent message renders the
    /// same chips, thumbnails included, and owns them from here.
    /// </summary>
    private List<ChatAttachmentViewModel> TakePendingAttachments()
    {
        if (PendingAttachments.Count == 0)
        {
            return [];
        }

        var taken = PendingAttachments.ToList();
        PendingAttachments.Clear();
        AutomatonDebug.LogInfo($"MainWindowViewModel.TakePendingAttachments: {taken.Count} attachment(s) moving to the outgoing message");
        return taken;
    }
}
