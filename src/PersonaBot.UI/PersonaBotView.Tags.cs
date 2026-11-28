using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// xidentify: the live tag overlay. With "Tags" on, the newest desktop frame is tagged by the host's local vision
/// model whenever the model is free (frames that arrive meanwhile are skipped, so the overlay never lags behind
/// the picture by more than one tagging), and the boxes are drawn over the person's view.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly ToggleButton _tagsButton = new() { Content = Loc.Text("Tags"), IsEnabled = false };
    private bool _tagBusy;
    private byte[] _tagPixels = [];
    private readonly Stopwatch _tagClock = Stopwatch.StartNew();
    private int _taggedSince;
    private double _tagRate;

    private void InitializeTags()
    {
        Trace.WriteLine($"PersonaBotView.InitializeTags enter: tagger={_platform.ScreenTagger?.Description ?? "none"}");
        ToolTip.SetTip(_tagsButton, Loc.Text("Tag controls and everyday objects on the desktop live, with a local vision model on this PC's GPU"));
        _tagsButton.IsCheckedChanged += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.Tags: overlay {(_tagsButton.IsChecked == true ? "on" : "off")}");
            if (_tagsButton.IsChecked != true) _screen.ClearTags();
            else { _taggedSince = 0; _tagClock.Restart(); _screen.ShowTags([], Loc.Text("Tags · starting the vision model…")); }
        };
        UpdateTagsButton();
        Trace.WriteLine($"PersonaBotView.InitializeTags exit: button enabled={_tagsButton.IsEnabled}");
    }

    /// <summary>The button works once a desktop is running and the host has a tagger.</summary>
    private void UpdateTagsButton()
    {
        var available = _platform.ScreenTagger != null;
        _tagsButton.IsEnabled = available && _vm != null;
        if (!available) ToolTip.SetTip(_tagsButton, Loc.Text("No local vision model is installed with this copy of PersonaBot"));
        if (!_tagsButton.IsEnabled && _tagsButton.IsChecked == true)
            Trace.WriteLine($"PersonaBotView.UpdateTagsButton: turning the overlay off (tagger={available}, vm running={_vm != null})");
        if (!_tagsButton.IsEnabled && _tagsButton.IsChecked == true) _tagsButton.IsChecked = false;
    }

    /// <summary>On the UI thread, for each live frame: tags it when tagging is on and the model is free.</summary>
    private void TagLiveFrame(GuestDisplayFrame frame)
    {
        if (_tagsButton.IsChecked != true || _tagBusy || _platform.ScreenTagger is not { } tagger) return;
        // The stream reuses its buffer for the next frame, so the model gets its own copy.
        if (_tagPixels.Length != frame.Pixels.Length) _tagPixels = new byte[frame.Pixels.Length];
        frame.Pixels.CopyTo(_tagPixels);
        var pixels = _tagPixels;
        _tagBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await tagger.TagAsync(pixels, frame.Width, frame.Height, new ScreenTagRequest(), _lifetime.Token);
                Dispatcher.UIThread.Post(() => ShowLiveTags(result, tagger));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
            {
                Trace.WriteLine($"PersonaBotView.TagLiveFrame: {ex.Message}");
                Dispatcher.UIThread.Post(() => { if (_tagsButton.IsChecked == true) _screen.ShowTags([], Loc.Format("Tags · {0}", ex.Message)); });
            }
            finally
            {
                _tagBusy = false;
            }
        });
    }

    /// <summary>Screenshot-based runtimes (no live stream): the same, from each PNG.</summary>
    private void TagLivePng(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (_tagsButton.IsChecked != true || _tagBusy || _platform.ScreenTagger is not { } tagger) return;
        _tagBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await ScreenTags.TagImageAsync(tagger, png, new ScreenTagRequest(), _lifetime.Token);
                Dispatcher.UIThread.Post(() => ShowLiveTags(result, tagger));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
            {
                Trace.WriteLine($"PersonaBotView.TagLivePng: {ex.Message}");
            }
            finally
            {
                _tagBusy = false;
            }
        });
    }

    private void ShowLiveTags(ScreenTagResult result, IScreenTagger tagger)
    {
        if (_tagsButton.IsChecked != true) return;
        _taggedSince++;
        if (_tagClock.Elapsed.TotalSeconds >= 1)
        {
            _tagRate = _taggedSince / _tagClock.Elapsed.TotalSeconds;
            _taggedSince = 0; _tagClock.Restart();
        }
        var controls = result.Tags.Count(t => t.Kind == "ui");
        var objects = result.Tags.Count - controls;
        _screen.ShowTags(result.Tags, Loc.Format("Tags · {0:F0} ms · {1:F0}/s · {2} controls · {3} objects · {4}", result.Milliseconds, _tagRate, controls, objects, tagger.Description));
    }
}
