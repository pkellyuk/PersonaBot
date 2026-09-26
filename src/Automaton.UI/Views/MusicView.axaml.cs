using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace Automaton.UI.Views;

/// <summary>
/// The Music page. Behaviour lives in <see cref="MusicViewModel"/>; this adds only the folder
/// pickers, which need the window's storage provider.
/// </summary>
public partial class MusicView : UserControl
{
    public MusicView()
    {
        InitializeComponent();

        // The seek bars live in the song template; their press and release are caught here, on the
        // way down (tunnel) and even when the slider has handled them, so a drag is one seek, made
        // when it is let go, rather than a tug-of-war with the player's position updates.
        AddHandler(PointerPressedEvent, OnScrubPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnScrubReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnScrubCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private SongViewModel? _scrubbing;

    private static SongViewModel? ScrubbedSong(object? source)
    {
        for (var visual = source as Visual; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is Slider slider && slider.Classes.Contains("scrub"))
            {
                return slider.DataContext as SongViewModel;
            }
        }

        return null;
    }

    private void OnScrubPressed(object? sender, PointerPressedEventArgs e)
    {
        var song = ScrubbedSong(e.Source);
        if (song == null)
        {
            return;
        }

        _scrubbing = song;
        song.BeginScrub();
    }

    private void OnScrubReleased(object? sender, PointerReleasedEventArgs e) => FinishScrub();

    private void OnScrubCaptureLost(object? sender, PointerCaptureLostEventArgs e) => FinishScrub();

    private void FinishScrub()
    {
        var song = _scrubbing;
        _scrubbing = null;

        // Posted: the slider moves its value on the same release, and the seek must use the new one.
        if (song != null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(song.EndScrub);
        }
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private async void OnBrowseRepoClick(object? sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync("Choose the ACE-Step 1.5 folder");
        if (folder != null && DataContext is MusicViewModel viewModel)
        {
            viewModel.RepoFolder = folder;
        }
    }

    private async void OnBrowseOutputClick(object? sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync("Choose where songs are saved");
        if (folder != null && DataContext is MusicViewModel viewModel)
        {
            viewModel.OutputFolder = folder;
        }
    }

    private async void OnBrowseSourceClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage == null || !storage.CanOpen)
            {
                AutomatonDebug.LogWarning("MusicView.OnBrowseSourceClick: no file picker available");
                return;
            }

            var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a song to cover or remix",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Audio") { Patterns = ["*.mp3", "*.flac", "*.wav", "*.ogg", "*.opus", "*.m4a", "*.aac"] }
                ]
            });

            var path = picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
            AutomatonDebug.Log($"MusicView.OnBrowseSourceClick: {path ?? "(cancelled)"}");
            if (path != null && DataContext is MusicViewModel viewModel)
            {
                viewModel.UseSourceFile(path);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicView.OnBrowseSourceClick: {ex.GetType().Name}: {ex.Message}");
            Services.AppErrorReporter.Report("Choose a song", ex);
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage == null || !storage.CanPickFolder)
            {
                AutomatonDebug.LogWarning("MusicView.PickFolderAsync: no folder picker available");
                return null;
            }

            var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            });

            var path = picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
            AutomatonDebug.Log($"MusicView.PickFolderAsync: '{title}' -> {path ?? "(cancelled)"}");
            return path;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MusicView.PickFolderAsync: {ex.GetType().Name}: {ex.Message}");
            Services.AppErrorReporter.Report("Choose folder", ex);
            return null;
        }
    }
}
