using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One view the model was shown, as a row in the viewer.
/// </summary>
public partial class ComputerUseStepViewModel : ObservableObject, IDisposable
{
    private Bitmap? _image;
    private byte[]? _bytes;
    private bool _disposed;

    public ComputerUseStepViewModel(ComputerUseViewEventArgs view)
    {
        ArgumentNullException.ThrowIfNull(view);

        Sequence = view.Sequence;
        Kind = view.Kind;
        Where = view.Where;
        RegionText = view.Region.ToString();
        ZoomDepth = view.ZoomDepth;
        Magnification = view.Magnification;
        Timestamp = view.TimestampUtc.ToLocalTime().DateTime;
        _bytes = view.ImageBytes;

        Headline = $"{Sequence}. {Kind}";
        Detail = $"{Magnification:0.##}x · depth {ZoomDepth} · labels {view.ScreenPitchX:0}x{view.ScreenPitchY:0}px apart";
        Position = view.Where;
        SizeText = $"{(view.ImageBytes.Length / 1024.0):0} KB";
        TimeText = Timestamp.ToString("HH:mm:ss");
    }

    public int Sequence { get; }

    public string Kind { get; }

    public string Where { get; }

    public string RegionText { get; }

    public int ZoomDepth { get; }

    public double Magnification { get; }

    public DateTime Timestamp { get; }

    public string Headline { get; }

    public string Detail { get; }

    public string Position { get; }

    public string SizeText { get; }

    public string TimeText { get; }

    /// <summary>
    /// Decoded on first display and kept.
    ///
    /// A descent is a handful of images and the operator will page back and forth
    /// through them, so decoding once and holding the bitmap beats re-decoding on
    /// every selection change.
    /// </summary>
    public Bitmap? Image
    {
        get
        {
            if (_image != null || _disposed || _bytes == null || _bytes.Length == 0)
            {
                return _image;
            }

            try
            {
                using var stream = new MemoryStream(_bytes);
                _image = new Bitmap(stream);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ComputerUseStepViewModel] Failed to decode view {Sequence}: {ex.GetType().Name}: {ex.Message}");
            }

            return _image;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _image?.Dispose();
        _image = null;
        _bytes = null;
    }
}

/// <summary>
/// The descent, step by step.
///
/// Shows exactly what the model was shown, in order — including views that image
/// pruning has already removed from the conversation, which is why this cannot just
/// read the chat transcript back.
/// </summary>
public partial class ComputerUseViewerViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Cap on retained steps. Each is a decoded bitmap of a 4K-ish screenshot, so an
    /// unbounded list would quietly consume hundreds of megabytes across a long
    /// session. Old steps drop off the front.
    /// </summary>
    private const int MaxSteps = 60;

    private bool _disposed;

    [ObservableProperty]
    private ComputerUseStepViewModel? _selectedStep;

    [ObservableProperty]
    private bool _followLatest = true;

    [ObservableProperty]
    private string _statusText = "Waiting for the assistant to take control of the desktop.";

    [ObservableProperty]
    private bool _isSessionActive;

    public ComputerUseViewerViewModel()
    {
        ComputerUseViewFeed.ViewPublished += OnViewPublished;
        ComputerUseViewFeed.SessionStarted += OnSessionStarted;
        ComputerUseViewFeed.SessionEnded += OnSessionEnded;

        AutomatonDebug.Log("ComputerUseViewerViewModel: Entry - subscribed to the computer-use view feed");
    }

    public ObservableCollection<ComputerUseStepViewModel> Steps { get; } = new();

    public bool HasSteps => Steps.Count > 0;

    public string KillChordText =>
        $"Press {ComputerUseSession.KillChordDescription} to revoke desktop control immediately." +
        (Automaton.UI.Views.ComputerUseViewerHotkey.IsRegistered
            ? $" {Automaton.UI.Views.ComputerUseViewerHotkey.Description} shows or hides this window from anywhere."
            : string.Empty);

    [RelayCommand]
    private void Clear()
    {
        AutomatonDebug.Log($"ComputerUseViewerViewModel.Clear: Entry - discarding {Steps.Count} step(s)");

        foreach (var step in Steps)
        {
            step.Dispose();
        }

        Steps.Clear();
        SelectedStep = null;
        OnPropertyChanged(nameof(HasSteps));

        AutomatonDebug.Log("ComputerUseViewerViewModel.Clear: Exit");
    }

    private void OnViewPublished(object? sender, ComputerUseViewEventArgs view)
    {
        if (_disposed || view is null)
        {
            return;
        }

        // The feed fires on whichever background thread ran the tool.
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var step = new ComputerUseStepViewModel(view);
            Steps.Add(step);

            while (Steps.Count > MaxSteps)
            {
                var oldest = Steps[0];
                Steps.RemoveAt(0);
                oldest.Dispose();
            }

            if (FollowLatest || SelectedStep is null)
            {
                SelectedStep = step;
            }

            StatusText = $"Step {view.Sequence}: {view.Kind} — {view.Where}";
            OnPropertyChanged(nameof(HasSteps));
        });
    }

    private void OnSessionStarted(object? sender, ComputerUseSessionEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsSessionActive = true;
            StatusText = $"Desktop control granted — {args.Reason}";
        });
    }

    private void OnSessionEnded(object? sender, ComputerUseSessionEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsSessionActive = false;
            StatusText = $"Desktop control ended — {args.Reason}";
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        ComputerUseViewFeed.ViewPublished -= OnViewPublished;
        ComputerUseViewFeed.SessionStarted -= OnSessionStarted;
        ComputerUseViewFeed.SessionEnded -= OnSessionEnded;

        foreach (var step in Steps)
        {
            step.Dispose();
        }

        Steps.Clear();

        AutomatonDebug.Log("ComputerUseViewerViewModel.Dispose: Exit - unsubscribed from the view feed");
    }
}
