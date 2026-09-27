using System.Diagnostics;
using Automaton.Core.Images;
using Automaton.Core.Services;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.Models;

/// <summary>
/// An image (or video) generate_image made, as a chat message and the Images page show it: a
/// thumbnail decoded off the UI thread, what was asked for, and open / show-in-folder / delete.
/// </summary>
public partial class GeneratedImageViewModel : ObservableObject
{
    /// <summary>Thumbnails are decoded to this width; the full image opens in the system viewer.</summary>
    public const int ThumbnailWidth = 360;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyPropertyChangedFor(nameof(ShowVideoPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowVideoBadge))]
    private Bitmap? _thumbnail;

    [ObservableProperty]
    private bool _exists;

    [ObservableProperty]
    private bool _isConfirmingDelete;

    public GeneratedImageViewModel(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("An image path is required.", nameof(filePath));
        }

        FilePath = filePath;
        Exists = File.Exists(filePath);
        Image = Exists ? new ImageLibrary(Path.GetDirectoryName(filePath) ?? ".").Load(filePath) : null;
        IsVideo = ImageLibrary.IsVideoFile(filePath);
        Title = Image?.DisplayTitle ?? Path.GetFileNameWithoutExtension(filePath);
        Detail = BuildDetail(Image);

        if (Exists)
        {
            _ = LoadThumbnailAsync();
        }
    }

    public string FilePath { get; }

    public string FileName => Path.GetFileName(FilePath);

    public LibraryImage? Image { get; }

    public bool IsVideo { get; }

    /// <summary>There is something to show: a still, or a video's poster frame.</summary>
    public bool HasPreview => Thumbnail != null;

    /// <summary>A video with no poster - ffmpeg was missing, or it predates posters.</summary>
    public bool ShowVideoPlaceholder => IsVideo && Thumbnail == null;

    /// <summary>A video with a poster, which needs the play mark to read as a clip.</summary>
    public bool ShowVideoBadge => IsVideo && Thumbnail != null;

    public string Title { get; }

    public string Detail { get; }

    public string Prompt => Image?.Info.Prompt ?? string.Empty;

    /// <summary>Raised after the file is deleted, so a list can drop the row.</summary>
    public event Action<GeneratedImageViewModel>? Deleted;

    /// <summary>
    /// Asked to be made again from (its prompt and seed). The page holding it listens; a card
    /// template binds to <see cref="ReuseCommand"/> rather than reaching up to the page, which
    /// Avalonia cannot resolve from inside the template.
    /// </summary>
    public event Action<GeneratedImageViewModel>? ReuseRequested;

    [RelayCommand]
    private void Reuse() => ReuseRequested?.Invoke(this);

    [RelayCommand]
    private void Open() => Launch(FilePath, "open");

    [RelayCommand]
    private void ShowInFolder()
    {
        if (!Exists)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{FilePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GeneratedImageViewModel.ShowInFolder: {ex.Message}");
        }
    }

    [RelayCommand]
    private void AskDelete() => IsConfirmingDelete = true;

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void ConfirmDelete()
    {
        IsConfirmingDelete = false;
        try
        {
            new ImageLibrary(Path.GetDirectoryName(FilePath) ?? ".").Delete(FilePath);
            Exists = false;
            Thumbnail = null;
            AutomatonDebug.Log($"GeneratedImageViewModel.ConfirmDelete: deleted {FilePath}");
            Deleted?.Invoke(this);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"GeneratedImageViewModel.ConfirmDelete: {FilePath} - {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>A video shows its poster frame; without one there is nothing to decode.</summary>
    private string? PreviewPath => IsVideo ? ImageLibrary.FindPoster(FilePath) : FilePath;

    private async Task LoadThumbnailAsync()
    {
        var path = PreviewPath;
        if (path == null)
        {
            return;
        }

        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, ThumbnailWidth, BitmapInterpolationMode.MediumQuality);
            }).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => Thumbnail = bitmap);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GeneratedImageViewModel.LoadThumbnailAsync: {path} could not be decoded - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Launch(string path, string verb)
    {
        if (!File.Exists(path))
        {
            AutomatonDebug.LogWarning($"GeneratedImageViewModel.Launch: {path} is gone");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = verb });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GeneratedImageViewModel.Launch: {path} - {ex.Message}");
        }
    }

    private static string BuildDetail(LibraryImage? image)
    {
        if (image == null)
        {
            return "The file is gone.";
        }

        var info = image.Info;
        var parts = new List<string>();
        if (info.Width > 0)
        {
            parts.Add($"{info.Width}x{info.Height}");
        }

        if (!string.IsNullOrWhiteSpace(info.ModelName))
        {
            parts.Add(info.ModelName);
        }

        if (info.Seed > 0)
        {
            parts.Add($"seed {info.Seed}");
        }

        parts.Add(image.Created.LocalDateTime.ToString("d MMM HH:mm"));
        return string.Join(" · ", parts);
    }
}
