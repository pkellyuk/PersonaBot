using Automaton.Core.Services;
using Avalonia.Threading;
using NAudio.Wave;

namespace Automaton.UI.Services;

/// <summary>
/// Plays one song at a time for the whole app (MUSIC.md §5): starting a song stops whatever was
/// playing, and every <see cref="ISongPlaybackListener"/> - the chat's song rows and the Music
/// page's library - hears about it, so ▶/■ agree everywhere. Listeners are held weakly, because
/// chat messages are rebuilt on every reload and must not be kept alive by the player.
/// </summary>
public sealed class SongPlayer : IDisposable
{
    public static SongPlayer Shared { get; } = new();

    private readonly object _gate = new();
    private readonly List<WeakReference<ISongPlaybackListener>> _listeners = [];
    private readonly DispatcherTimer _positionTimer;

    private WasapiPlayer? _output;
    private AudioFileSource? _reader;
    private string? _currentPath;

    private SongPlayer()
    {
        // Four times a second: often enough for a seek bar to move smoothly.
        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _positionTimer.Tick += (_, _) => NotifyPosition();
    }

    /// <summary>The song playing now, or null.</summary>
    public string? CurrentPath
    {
        get
        {
            lock (_gate)
            {
                return _currentPath;
            }
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                return _reader?.CurrentTime ?? TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Length
    {
        get
        {
            lock (_gate)
            {
                return _reader?.TotalTime ?? TimeSpan.Zero;
            }
        }
    }

    public bool IsPlaying(string? path) =>
        path != null && string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);

    public void Register(ISongPlaybackListener listener)
    {
        if (listener == null)
        {
            return;
        }

        lock (_gate)
        {
            _listeners.RemoveAll(reference => !reference.TryGetTarget(out _));
            _listeners.Add(new WeakReference<ISongPlaybackListener>(listener));
        }
    }

    /// <summary>Plays <paramref name="path"/>, or stops it when it is the song already playing.</summary>
    public void Toggle(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            AutomatonDebug.Log("SongPlayer.Toggle: no path");
            return;
        }

        if (IsPlaying(path))
        {
            Stop();
            return;
        }

        Play(path);
    }

    public void Play(string path)
    {
        AutomatonDebug.Log($"SongPlayer.Play: Entry - {path}");
        if (string.IsNullOrWhiteSpace(path))
        {
            AutomatonDebug.Log("SongPlayer.Play: Exit - no path");
            return;
        }

        if (!File.Exists(path))
        {
            AutomatonDebug.LogWarning($"SongPlayer.Play: Exit - {path} no longer exists");
            AppErrorReporter.Report("Play song", new FileNotFoundException($"The song is no longer at {path}.", path));
            return;
        }

        StopCore();
        AudioFileSource? reader = null;
        WasapiPlayer? output = null;
        try
        {
            reader = new AudioFileSource(path);
            output = new WasapiPlayerBuilder().Build();
            output.PlaybackStopped += OnPlaybackStopped;
            output.Init(reader.WaveProvider);
            output.Play();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SongPlayer.Play: could not play {path} - {ex.GetType().Name}: {ex.Message}");
            if (output != null)
            {
                output.PlaybackStopped -= OnPlaybackStopped;
                output.Dispose();
            }

            reader?.Dispose();
            AppErrorReporter.Report("Play song", ex);
            Notify();
            return;
        }

        lock (_gate)
        {
            _reader = reader;
            _output = output;
            _currentPath = path;
        }

        Dispatcher.UIThread.Post(_positionTimer.Start);
        AutomatonDebug.Log($"SongPlayer.Play: Exit - playing {Path.GetFileName(path)} ({reader.TotalTime:m\\:ss})");
        Notify();
    }

    /// <summary>
    /// Moves <paramref name="path"/> to <paramref name="position"/> - the seek bar. A song that is not
    /// playing is started there, so dragging a stopped song's bar plays it from that point.
    /// </summary>
    public void Seek(string path, TimeSpan position)
    {
        AutomatonDebug.Log($"SongPlayer.Seek: Entry - {path} to {position.TotalSeconds:0.0}s");
        if (string.IsNullOrWhiteSpace(path))
        {
            AutomatonDebug.Log("SongPlayer.Seek: Exit - no path");
            return;
        }

        if (!IsPlaying(path))
        {
            Play(path);
        }

        lock (_gate)
        {
            if (_reader == null || !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                AutomatonDebug.Log("SongPlayer.Seek: Exit - the song did not start");
                return;
            }

            try
            {
                _reader.CurrentTime = position;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"SongPlayer.Seek: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }

        NotifyPosition();
        AutomatonDebug.Log("SongPlayer.Seek: Exit");
    }

    public void Stop()
    {
        AutomatonDebug.Log($"SongPlayer.Stop: Entry - playing={CurrentPath ?? "(nothing)"}");
        if (StopCore())
        {
            Notify();
        }
    }

    /// <summary>Stops a song that is about to be deleted, so its file is not held open.</summary>
    public void Release(string path)
    {
        if (IsPlaying(path))
        {
            AutomatonDebug.Log($"SongPlayer.Release: stopping {path} before it is removed");
            Stop();
        }
    }

    private bool StopCore()
    {
        WasapiPlayer? output;
        AudioFileSource? reader;
        lock (_gate)
        {
            output = _output;
            reader = _reader;
            _output = null;
            _reader = null;
            _currentPath = null;
        }

        Dispatcher.UIThread.Post(_positionTimer.Stop);
        if (output == null && reader == null)
        {
            return false;
        }

        if (output != null)
        {
            // Unhooked first: the Stopped event of a song we replaced must not end the new one.
            output.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                output.Stop();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"SongPlayer.StopCore: Stop threw {ex.GetType().Name}: {ex.Message}");
            }

            output.Dispose();
        }

        reader?.Dispose();
        return true;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        string? finished;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _output))
            {
                return;
            }

            finished = _currentPath;
        }

        if (e.Exception != null)
        {
            AutomatonDebug.LogError($"SongPlayer.OnPlaybackStopped: {finished} stopped with {e.Exception.GetType().Name}: {e.Exception.Message}");
        }
        else
        {
            AutomatonDebug.Log($"SongPlayer.OnPlaybackStopped: {finished} reached the end");
        }

        StopCore();
        Notify();
    }

    private void Notify()
    {
        var listeners = AliveListeners();
        var current = CurrentPath;
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var listener in listeners)
            {
                try
                {
                    listener.OnPlaybackChanged(current);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogWarning($"SongPlayer.Notify: a listener threw {ex.GetType().Name}: {ex.Message}");
                }
            }
        });
    }

    private void NotifyPosition()
    {
        var current = CurrentPath;
        if (current == null)
        {
            _positionTimer.Stop();
            return;
        }

        var position = Position;
        var length = Length;
        foreach (var listener in AliveListeners())
        {
            listener.OnPositionChanged(current, position, length);
        }
    }

    private List<ISongPlaybackListener> AliveListeners()
    {
        lock (_gate)
        {
            var alive = new List<ISongPlaybackListener>();
            _listeners.RemoveAll(reference =>
            {
                if (reference.TryGetTarget(out var listener))
                {
                    alive.Add(listener);
                    return false;
                }

                return true;
            });
            return alive;
        }
    }

    public void Dispose()
    {
        StopCore();
    }
}

/// <summary>Something that shows play state: a song row in a chat or on the Music page.</summary>
public interface ISongPlaybackListener
{
    /// <summary>On the UI thread. <paramref name="currentPath"/> is the song now playing, or null.</summary>
    void OnPlaybackChanged(string? currentPath);

    /// <summary>On the UI thread, about twice a second while a song plays.</summary>
    void OnPositionChanged(string currentPath, TimeSpan position, TimeSpan length);
}
