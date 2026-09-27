using System;
using System.Collections.ObjectModel;
using Automaton.Core.Services.FileTransfer;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// What a transfer is doing, while it does it.
///
/// A transfer is several seconds of silence followed by either files appearing on
/// another machine or nothing at all, and the status line was too quiet to tell those
/// apart. This shows the states a transfer actually passes through — offering, waiting
/// for the other machine to accept, sending, done — so a refusal or a timeout reads as
/// itself rather than as nothing happening.
/// </summary>
public partial class FileTransferProgressViewModel : ObservableObject
{
    private readonly string _transferId;

    public FileTransferProgressViewModel(string transferId, string title, string subtitle)
    {
        _transferId = transferId;
        Title = title;
        Subtitle = subtitle;
        State = "Offering the file list…";
    }

    /// <summary>"Sending Houseyboots" or "Receiving Houseyboots".</summary>
    [ObservableProperty]
    private string _title = string.Empty;

    /// <summary>Which machine, and how much.</summary>
    [ObservableProperty]
    private string _subtitle = string.Empty;

    /// <summary>The step it is on, in words.</summary>
    [ObservableProperty]
    private string _state = string.Empty;

    [ObservableProperty]
    private double _fraction;

    [ObservableProperty]
    private bool _isRunning = true;

    /// <summary>Set when it ended badly, so the window can colour the state line.</summary>
    [ObservableProperty]
    private bool _failed;

    /// <summary>Files as they complete, newest last — the part that makes it look like a transfer.</summary>
    public ObservableCollection<string> Files { get; } = new();

    /// <summary>Called on every progress event; ignores other transfers sharing the hub.</summary>
    public void Apply(FileTransferProgress progress)
    {
        if (progress.TransferId != _transferId)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Fraction = progress.Fraction;
            State = $"{progress.FilesDone} of {progress.FilesTotal} files · {Describe(progress.BytesDone)} of {Describe(progress.BytesTotal)}";

            if (!string.IsNullOrEmpty(progress.CurrentPath))
            {
                Files.Add(progress.CurrentPath);
            }
        });
    }

    /// <summary>The transfer is over, one way or the other.</summary>
    public void Finish(FileTransferResultBody result)
    {
        if (result.TransferId != _transferId)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            IsRunning = false;
            Failed = !result.Succeeded;
            Fraction = result.Succeeded ? 1 : Fraction;

            State = result.Succeeded
                ? $"Done — {result.FilesWritten} written, {result.FilesSkipped} already there ({Describe(result.BytesWritten)})"
                : $"Stopped — {result.Error}";
        });
    }

    /// <summary>Says what it is waiting for, so a pause has a reason attached to it.</summary>
    public void Waiting(string what) => Dispatcher.UIThread.Post(() => State = what);

    private static string Describe(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024d:0.#} MB",
        _ => $"{bytes / 1024d / 1024d / 1024d:0.##} GB"
    };
}
