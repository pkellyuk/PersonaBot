using System.Diagnostics;
using System.Globalization;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.UI.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.Models;

/// <summary>
/// One song as a row with ▶/■ (MUSIC.md §5): under a chat message that generate_music produced,
/// and in the Music page's library. Play state comes from the shared <see cref="SongPlayer"/>, so
/// every row showing the same file agrees.
/// </summary>
public partial class SongViewModel : ObservableObject, ISongPlaybackListener
{
    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private string _positionText = string.Empty;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private bool _exists;

    /// <summary>Library rows only: the first click on Delete arms it, the second deletes.</summary>
    [ObservableProperty]
    private bool _isConfirmingDelete;

    /// <summary>Where the song has got to, in seconds, for the seek bar.</summary>
    [ObservableProperty]
    private double _positionSeconds;

    /// <summary>The song's length in seconds; 0 until known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScrub))]
    private double _lengthSeconds;

    // True while the seek bar is held: the player's own position updates would otherwise pull the
    // handle back from under the pointer.
    private bool _isScrubbing;

    public SongViewModel(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A song path is required.", nameof(filePath));
        }

        FilePath = filePath;
        Song = File.Exists(filePath) ? MusicLibrary.Load(filePath) : null;
        Exists = Song != null;
        Title = Song?.DisplayTitle ?? Path.GetFileNameWithoutExtension(filePath);
        Detail = BuildDetail(Song, null);
        LengthSeconds = Song?.Info.DurationSeconds is > 0 ? Song.Info.DurationSeconds.Value : 0;
        IsPlaying = SongPlayer.Shared.IsPlaying(filePath);
        SongPlayer.Shared.Register(this);

        if (Exists && Song?.Info.DurationSeconds is not > 0)
        {
            // No length in the sidecar (a bare mp3): read it off the file, away from the UI thread.
            _ = ReadLengthAsync();
        }
    }

    public SongViewModel(MusicSong song)
        : this(song?.FilePath ?? throw new ArgumentNullException(nameof(song)))
    {
    }

    public string FilePath { get; }
    public MusicSong? Song { get; }
    public string Title { get; }
    public string FileName => Path.GetFileName(FilePath);
    public string Prompt => Song?.Info.Prompt ?? string.Empty;
    public string Lyrics => Song?.Info.Lyrics ?? string.Empty;
    public bool HasLyrics => !string.IsNullOrWhiteSpace(Lyrics);
    public string SourceChat => Song?.Info.SourceChat ?? string.Empty;
    public bool IsFromChat => !string.IsNullOrWhiteSpace(SourceChat);
    public string CreatedText => Song == null || Song.Info.CreatedAt == DateTimeOffset.MinValue
        ? string.Empty
        : Song.Info.CreatedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);

    /// <summary>The seek bar is shown once the length is known and the file is there.</summary>
    public bool CanScrub => Exists && LengthSeconds > 0;

    public string PlayGlyph => IsPlaying ? "■" : "▶";
    public string PlayToolTip => IsPlaying ? "Stop" : Exists ? "Play" : "This song file is no longer there";
    public string DeleteButtonText => IsConfirmingDelete ? "Really delete?" : "Delete";

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayGlyph));
        OnPropertyChanged(nameof(PlayToolTip));
        if (!value)
        {
            PositionText = string.Empty;
            if (!_isScrubbing)
            {
                PositionSeconds = 0;
            }
        }
    }

    partial void OnExistsChanged(bool value) => OnPropertyChanged(nameof(CanScrub));

    /// <summary>The seek bar has been taken hold of.</summary>
    public void BeginScrub()
    {
        _isScrubbing = true;
        AutomatonDebug.Log($"SongViewModel.BeginScrub: {FileName} at {PositionSeconds:0.0}s");
    }

    /// <summary>The seek bar has been let go: play from where it was left (starting the song if it was not playing).</summary>
    public void EndScrub()
    {
        if (!_isScrubbing)
        {
            return;
        }

        _isScrubbing = false;
        if (!Exists)
        {
            return;
        }

        AutomatonDebug.Log($"SongViewModel.EndScrub: {FileName} to {PositionSeconds:0.0}s");
        SongPlayer.Shared.Seek(FilePath, TimeSpan.FromSeconds(Math.Clamp(PositionSeconds, 0, LengthSeconds > 0 ? LengthSeconds : PositionSeconds)));
    }

    partial void OnIsConfirmingDeleteChanged(bool value) => OnPropertyChanged(nameof(DeleteButtonText));

    [RelayCommand]
    private void TogglePlay()
    {
        AutomatonDebug.Log($"SongViewModel.TogglePlay: {FilePath}, playing={IsPlaying}, exists={Exists}");
        if (!IsPlaying && !File.Exists(FilePath))
        {
            Exists = false;
            OnPropertyChanged(nameof(PlayToolTip));
            AppErrorReporter.ReportMessage("Play song", $"The song is no longer at {FilePath}.");
            return;
        }

        SongPlayer.Shared.Toggle(FilePath);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        AutomatonDebug.Log($"SongViewModel.OpenFolder: {FilePath}");
        try
        {
            if (File.Exists(FilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{FilePath}\"") { UseShellExecute = true });
                return;
            }

            var folder = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Open song folder", ex);
        }
    }

    public void OnPlaybackChanged(string? currentPath)
    {
        IsPlaying = currentPath != null && string.Equals(currentPath, FilePath, StringComparison.OrdinalIgnoreCase);
    }

    public void OnPositionChanged(string currentPath, TimeSpan position, TimeSpan length)
    {
        if (!string.Equals(currentPath, FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PositionText = $"{Clock(position)} / {Clock(length)}";
        if (length > TimeSpan.Zero)
        {
            LengthSeconds = length.TotalSeconds;
        }

        if (!_isScrubbing)
        {
            PositionSeconds = position.TotalSeconds;
        }
    }

    private async Task ReadLengthAsync()
    {
        try
        {
            var length = await Task.Run(() =>
            {
                return AudioFileSource.ReadLength(FilePath);
            }).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                Detail = BuildDetail(Song, length);
                if (LengthSeconds <= 0 && length > TimeSpan.Zero)
                {
                    LengthSeconds = length.TotalSeconds;
                }
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"SongViewModel.ReadLengthAsync: could not read the length of {FilePath} - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string BuildDetail(MusicSong? song, TimeSpan? measured)
    {
        if (song == null)
        {
            return "missing";
        }

        var parts = new List<string>();
        var length = song.Info.DurationSeconds is > 0 ? TimeSpan.FromSeconds(song.Info.DurationSeconds.Value) : measured;
        if (length is { } known && known > TimeSpan.Zero)
        {
            parts.Add(Clock(known));
        }

        if (song.Info.Bpm is > 0)
        {
            parts.Add($"{song.Info.Bpm} BPM");
        }

        if (!string.IsNullOrWhiteSpace(song.Info.Key))
        {
            parts.Add(song.Info.Key);
        }

        if (song.HasSidecar)
        {
            parts.Add(song.Info.IsInstrumental ? "instrumental" : "vocals");
        }

        if (song.Info.IsDerived && !string.IsNullOrWhiteSpace(song.Info.SourceTitle))
        {
            parts.Add($"{song.Info.Mode} of {song.Info.SourceTitle}");
        }

        return string.Join(" · ", parts);
    }

    private static string Clock(TimeSpan span) =>
        span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
}
