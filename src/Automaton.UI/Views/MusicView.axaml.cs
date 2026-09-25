using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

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
