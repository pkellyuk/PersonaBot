using System.Diagnostics;
using System.Globalization;
using System.Net;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Music;

/// <summary>A progress line while a song is made, with the fraction when the server gives one.</summary>
public sealed class MusicProgress
{
    public string Text { get; init; } = string.Empty;

    /// <summary>0..1, or null while queued, reconnecting or downloading.</summary>
    public double? Fraction { get; init; }
}

public sealed class MusicGenerationResult
{
    public IReadOnlyList<MusicSong> Songs { get; init; } = [];
    public TimeSpan Elapsed { get; init; }

    /// <summary>How often the request had to be sent again because the server forgot it.</summary>
    public int Resubmissions { get; init; }
}

/// <summary>
/// Makes songs on the ACE-Step server and saves them to the music folder (MUSIC.md §3). Shared by
/// the generate_music tool and the Music page.
///
/// Once a song is queued, nothing short of Stop ends the wait: dropped connections are retried
/// every few seconds, and a job the server forgot (it restarted) is sent again. A server that is
/// not running at all when asked is a setup problem and fails at once, with directions; a job the
/// server itself marks failed also ends the call, because the same inputs would fail again.
/// </summary>
public sealed class MusicGenerationService
{
    /// <summary>How long a server that does not answer at the start is waited for (it may be booting).</summary>
    public static readonly TimeSpan DefaultStartupGrace = TimeSpan.FromSeconds(20);

    private readonly AceStepClient _client;
    private readonly MusicLibrary _library;
    private readonly Func<DateTimeOffset> _now;

    public MusicGenerationService(AceStepClient client, MusicLibrary library, Func<DateTimeOffset>? now = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public MusicLibrary Library => _library;

    /// <summary>Time between /query_result polls.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait before retry number n of a dropped connection: 2s, 4s, then every 5s.</summary>
    public Func<int, TimeSpan> RetryDelay { get; init; } = DefaultRetryDelay;

    public TimeSpan StartupGrace { get; init; } = DefaultStartupGrace;

    public static TimeSpan DefaultRetryDelay(int attempt) => attempt switch
    {
        <= 1 => TimeSpan.FromSeconds(2),
        2 => TimeSpan.FromSeconds(4),
        _ => TimeSpan.FromSeconds(5)
    };

    /// <summary>Builds the service for the current settings; the caller disposes the returned client with it.</summary>
    public static MusicGenerationService Create(MusicConfig config, out AceStepClient client)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        client = new AceStepClient(config.ResolveServerUri(), config.ApiKey);
        return new MusicGenerationService(client, new MusicLibrary(config.ResolveOutputFolder()));
    }

    public async Task<MusicGenerationResult> GenerateAsync(
        MusicRequest request,
        Action<MusicProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new ArgumentException("A style prompt is required.", nameof(request));
        }

        if (request.UsesSource && !File.Exists(request.SourceAudioPath))
        {
            // Checked before anything is queued: a missing source is not worth waiting on.
            throw new MusicServerException($"The song to {MusicModes.Normalise(request.Mode)} is not there: {request.SourceAudioPath}");
        }

        AutomatonDebug.Log($"MusicGenerationService.GenerateAsync: Entry - title='{request.Title}', server={_client.BaseUri}, folder={_library.Folder}, source='{request.SourceChat}'");
        var stopwatch = Stopwatch.StartNew();
        var reporter = new ProgressReporter(progress, stopwatch);

        await WaitForServerAsync(reporter, cancellationToken).ConfigureAwait(false);

        var resubmissions = 0;
        var taskId = await SubmitWithRetryAsync(request, reporter, cancellationToken).ConfigureAwait(false);
        var connectionFailures = 0;

        while (true)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);

            MusicJobStatus status;
            try
            {
                status = await _client.QueryAsync(taskId, cancellationToken).ConfigureAwait(false);
                connectionFailures = 0;
            }
            catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
            {
                connectionFailures++;
                var delay = RetryDelay(connectionFailures);
                AutomatonDebug.LogWarning($"MusicGenerationService.GenerateAsync: lost the music server while waiting on {taskId} (attempt {connectionFailures}): {ex.GetType().Name}: {ex.Message}; retrying in {delay.TotalSeconds:0}s until stopped");
                reporter.Report($"Lost the music server ({ex.Message.TrimEnd('.')}). Retrying in {delay.TotalSeconds:0}s, attempt {connectionFailures}", null);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            switch (status.State)
            {
                case MusicJobState.Running:
                    reporter.Report(DescribeRunning(status), status.Progress);
                    continue;

                case MusicJobState.Lost:
                    resubmissions++;
                    AutomatonDebug.LogWarning($"MusicGenerationService.GenerateAsync: the server no longer knows task {taskId} (it restarted?); submitting again (resubmission {resubmissions})");
                    reporter.Report("The music server forgot the song (it restarted?). Asking again", null);
                    taskId = await SubmitWithRetryAsync(request, reporter, cancellationToken).ConfigureAwait(false);
                    continue;

                case MusicJobState.Failed:
                    AutomatonDebug.LogWarning($"MusicGenerationService.GenerateAsync: Exit - task {taskId} failed on the server: {status.Error}");
                    throw new MusicServerException($"The music server could not make the song: {status.Error}");

                case MusicJobState.Succeeded:
                    if (status.Files.Count == 0)
                    {
                        // ACE-Step marks the job done even when writing the file failed; the
                        // usual cause is an mp3 export through an ffmpeg without MP3 support.
                        AutomatonDebug.LogWarning($"MusicGenerationService.GenerateAsync: Exit - task {taskId} succeeded with no files (format {request.AudioFormat})");
                        throw new MusicServerException(string.Equals(request.AudioFormat, "mp3", StringComparison.OrdinalIgnoreCase)
                            ? "The music server made the song but could not save it as mp3 - that needs an ffmpeg with MP3 support on the server's PATH. Switch the song format to flac on the Music page, which needs nothing extra."
                            : "The music server made the song but returned no audio file; its log on the Music page says why.");
                    }

                    var songs = await SaveSongsAsync(request, status, reporter, cancellationToken).ConfigureAwait(false);
                    if (songs == null)
                    {
                        // The files were gone from the server (it restarted between finishing and
                        // the download): make the song again rather than give up.
                        resubmissions++;
                        reporter.Report("The finished song vanished from the music server. Asking again", null);
                        taskId = await SubmitWithRetryAsync(request, reporter, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    stopwatch.Stop();
                    AutomatonDebug.Log($"MusicGenerationService.GenerateAsync: Exit - {songs.Count} song(s) in {stopwatch.Elapsed.TotalSeconds:0.0}s, resubmissions={resubmissions}: {string.Join(", ", songs.Select(s => s.FileName))}");
                    return new MusicGenerationResult
                    {
                        Songs = songs,
                        Elapsed = stopwatch.Elapsed,
                        Resubmissions = resubmissions
                    };
            }
        }
    }

    private async Task WaitForServerAsync(ProgressReporter reporter, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        var announced = false;
        while (true)
        {
            var health = await _client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            if (health != null)
            {
                AutomatonDebug.Log($"MusicGenerationService.WaitForServerAsync: server up after {waited.Elapsed.TotalSeconds:0.0}s, models loaded={health.ModelsInitialized}");
                if (!health.ModelsInitialized)
                {
                    reporter.Report("Loading the music models (the very first song also downloads them, which can take a while)", null);
                }

                return;
            }

            if (waited.Elapsed >= StartupGrace)
            {
                AutomatonDebug.LogWarning($"MusicGenerationService.WaitForServerAsync: nothing answered at {_client.BaseUri} for {StartupGrace.TotalSeconds:0}s");
                throw new MusicServerException(
                    $"The music server isn't running at {_client.BaseUri}. Start it on the Music page (or tick Auto start there), then ask again.");
            }

            if (!announced)
            {
                announced = true;
                reporter.Report($"Waiting for the music server at {_client.BaseUri}", null);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> SubmitWithRetryAsync(MusicRequest request, ProgressReporter reporter, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            try
            {
                var taskId = await _client.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
                reporter.Report("Queued on the music server", null);
                return taskId;
            }
            catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
            {
                failures++;
                var delay = RetryDelay(failures);
                AutomatonDebug.LogWarning($"MusicGenerationService.SubmitWithRetryAsync: submit failed (attempt {failures}): {ex.GetType().Name}: {ex.Message}; retrying in {delay.TotalSeconds:0}s until stopped");
                reporter.Report($"Could not reach the music server ({ex.Message.TrimEnd('.')}). Retrying in {delay.TotalSeconds:0}s, attempt {failures}", null);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Downloads every file and writes its sidecar. Null when the server no longer has the files.</summary>
    private async Task<List<MusicSong>?> SaveSongsAsync(
        MusicRequest request,
        MusicJobStatus status,
        ProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_library.Folder);
        var createdAt = _now();
        var songs = new List<MusicSong>();
        var name = string.IsNullOrWhiteSpace(request.Title) ? request.Prompt : request.Title;

        for (var index = 0; index < status.Files.Count; index++)
        {
            var file = status.Files[index];
            var variation = status.Files.Count > 1 ? index + 1 : 0;
            var path = _library.NewSongPath(name, createdAt, variation, ExtensionOf(file));
            reporter.Report(status.Files.Count > 1 ? $"Saving song {index + 1} of {status.Files.Count}" : "Saving the song", null);

            var failures = 0;
            while (true)
            {
                try
                {
                    await _client.DownloadAsync(file, path, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (MusicServerException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    AutomatonDebug.LogWarning($"MusicGenerationService.SaveSongsAsync: {file} is gone from the server ({ex.Message})");
                    foreach (var saved in songs)
                    {
                        _library.Delete(saved.FilePath);
                    }

                    return null;
                }
                catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
                {
                    failures++;
                    var delay = RetryDelay(failures);
                    AutomatonDebug.LogWarning($"MusicGenerationService.SaveSongsAsync: download of {file} failed (attempt {failures}): {ex.Message}; retrying in {delay.TotalSeconds:0}s until stopped");
                    reporter.Report($"Lost the music server while saving ({ex.Message.TrimEnd('.')}). Retrying in {delay.TotalSeconds:0}s, attempt {failures}", null);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            var info = new MusicSongInfo
            {
                Title = string.IsNullOrWhiteSpace(request.Title) ? string.Empty : request.Title.Trim(),
                Prompt = request.Prompt.Trim(),
                Lyrics = MusicRequest.IsInstrumentalLyrics(request.Lyrics) ? string.Empty : request.Lyrics.Trim(),
                DurationSeconds = status.Metas.DurationSeconds ?? request.DurationSeconds,
                Bpm = status.Metas.Bpm ?? request.Bpm,
                Key = FirstNonEmpty(status.Metas.Key, request.Key),
                TimeSignature = FirstNonEmpty(status.Metas.TimeSignature, AceStepClient.NormaliseTimeSignature(request.TimeSignature)),
                Genres = status.Metas.Genres,
                VocalLanguage = request.VocalLanguage.Trim(),
                Seed = request.Seed,
                Model = request.Model.Trim(),
                Thinking = request.Thinking,
                SourceChat = request.SourceChat.Trim(),
                Variation = variation,
                CreatedAt = createdAt,
                Mode = MusicModes.Normalise(request.Mode),
                SourceTitle = request.UsesSource ? request.SourceTitle.Trim() : string.Empty,
                SourceFile = request.UsesSource ? request.SourceAudioPath : string.Empty,
                Strength = request.UsesSource ? request.ResolveStrength() : null
            };
            MusicLibrary.WriteSidecar(path, info);
            songs.Add(new MusicSong { FilePath = path, Info = info, HasSidecar = true });
        }

        return songs;
    }

    /// <summary>A connection problem worth retrying: not the user's Stop, and not the server refusing the request.</summary>
    private static bool IsConnectionProblem(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return ex is HttpRequestException or IOException or TimeoutException ||
               (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);
    }

    internal static string DescribeRunning(MusicJobStatus status)
    {
        var stage = FirstNonEmpty(status.Stage, status.ProgressText);
        if (string.Equals(stage, "queued", StringComparison.OrdinalIgnoreCase))
        {
            return "Queued on the music server";
        }

        var percent = status.Progress is > 0 and < 1
            ? $" {Math.Round(status.Progress.Value * 100).ToString(CultureInfo.InvariantCulture)}%"
            : string.Empty;
        return stage.Length > 0 && !string.Equals(stage, "running", StringComparison.OrdinalIgnoreCase)
            ? $"Making the song{percent} - {Shorten(stage)}"
            : $"Making the song{percent}";
    }

    private static string ExtensionOf(string fileUrl)
    {
        var decoded = Uri.UnescapeDataString(fileUrl);
        var extension = Path.GetExtension(decoded.Split('&')[0]);
        return MusicLibrary.IsAudioFile("x" + extension) ? extension.ToLowerInvariant() : ".flac";
    }

    private static string FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim() : (second ?? string.Empty).Trim();

    private static string Shorten(string text)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length <= 80 ? flat : flat[..80] + "…";
    }

    /// <summary>Passes on progress lines, dropping repeats, with the elapsed time appended.</summary>
    private sealed class ProgressReporter
    {
        private readonly Action<MusicProgress>? _sink;
        private readonly Stopwatch _stopwatch;
        private string _last = string.Empty;

        public ProgressReporter(Action<MusicProgress>? sink, Stopwatch stopwatch)
        {
            _sink = sink;
            _stopwatch = stopwatch;
        }

        public void Report(string text, double? fraction)
        {
            if (_sink == null || string.Equals(text, _last, StringComparison.Ordinal))
            {
                return;
            }

            _last = text;
            var elapsed = _stopwatch.Elapsed;
            var clock = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);
            try
            {
                _sink(new MusicProgress { Text = $"{text} ({clock})", Fraction = fraction });
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"MusicGenerationService.ProgressReporter: progress sink threw {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
