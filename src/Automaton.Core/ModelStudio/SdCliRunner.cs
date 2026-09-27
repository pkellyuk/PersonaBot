using System.Diagnostics;
using System.Text.RegularExpressions;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>What one generation produced.</summary>
public sealed class DiffusionResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }

    /// <summary>Images or video written by the run, in name order.</summary>
    public IReadOnlyList<string> OutputFiles { get; init; } = [];

    /// <summary>An mp4 transcode of <see cref="OutputFiles"/>, when one was made.</summary>
    public string? PlayableVideoPath { get; init; }

    /// <summary>The still pulled from the video's first frame, when ffmpeg was there to pull it.</summary>
    public string? PosterFramePath { get; init; }

    public TimeSpan Duration { get; init; }
    public string CommandLine { get; init; } = string.Empty;
    public string Log { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
}

/// <summary>How far along a run is.</summary>
public sealed class DiffusionProgress
{
    public int Step { get; init; }
    public int TotalSteps { get; init; }
    public string Stage { get; init; } = string.Empty;

    public double Fraction => TotalSteps > 0 ? Math.Clamp((double)Step / TotalSteps, 0, 1) : 0;
}

/// <summary>
/// Runs one <c>sd-cli</c> generation to completion.
///
/// Deliberately not modelled on <see cref="LlamaServerLauncher"/>, despite the family
/// resemblance: llama-server is a long-lived service you start and connect to, while
/// sd-cli is a batch job that runs once and exits. So there is no port, no instance lock
/// and no "already running" state to reconcile - just a process, its output, and the
/// files it left behind.
///
/// One run at a time per instance, enforced here rather than left to the caller, because
/// two concurrent generations on one GPU do not go faster; they run the card out of VRAM
/// and both fail.
/// </summary>
public sealed partial class SdCliRunner : IDisposable
{
    /// <summary>
    /// The per-step progress line: "|=====     | 5/20 - 1.23it/s".
    ///
    /// Anchored on the rate suffix rather than just "n/m", because the log is full of
    /// other fractions - tensor counts, layer counts - that would otherwise drive the
    /// progress bar backwards.
    /// </summary>
    [GeneratedRegex(@"(\d+)\s*/\s*(\d+)\s*[-–]\s*[\d.]+\s*(?:it/s|s/it)", RegexOptions.Compiled)]
    private static partial Regex ProgressRegex();

    /// <summary>Lines like "save result image to 'out.png'".</summary>
    [GeneratedRegex(@"save result (?:image|video) to '([^']+)'", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SavedPathRegex();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _current;
    private bool _disposed;

    /// <summary>Each line of output as it arrives. Raised off the UI thread.</summary>
    public event Action<string>? OutputReceived;

    /// <summary>Progress updates parsed from the log. Raised off the UI thread.</summary>
    public event Action<DiffusionProgress>? ProgressChanged;

    public bool IsRunning => _gate.CurrentCount == 0;

    public async Task<DiffusionResult> RunAsync(
        string exePath,
        IReadOnlyList<string> args,
        string? cudaBin,
        bool transcodeVideo,
        string? ffmpegPath,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"SdCliRunner.RunAsync: Entry - exe='{exePath}'");

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return Failed($"sd-cli was not found at '{exePath}'.");
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return Failed("A generation is already running.");
        }

        var log = new System.Text.StringBuilder();
        var commandLine = SdCliCommandBuilder.Render(exePath, args);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var outputPath = ExtractOutputPath(args);
            var outputDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            // Anything already at the output path is from a previous run. Recording the
            // moment we started is what lets the file sweep below tell the two apart,
            // rather than reporting a stale image as this run's result.
            var startedAt = DateTime.UtcNow.AddSeconds(-2);

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            SdProcessEnvironment.ApplyCudaBin(startInfo, cudaBin);

            using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var savedPaths = new List<string>();

            void HandleLine(object sender, DataReceivedEventArgs e)
            {
                if (e?.Data is null)
                {
                    return;
                }

                lock (log)
                {
                    log.AppendLine(e.Data);
                }

                try
                {
                    OutputReceived?.Invoke(e.Data);

                    var saved = SavedPathRegex().Match(e.Data);
                    if (saved.Success)
                    {
                        lock (savedPaths)
                        {
                            savedPaths.Add(saved.Groups[1].Value);
                        }
                    }

                    var progress = ProgressRegex().Match(e.Data);
                    if (progress.Success
                        && int.TryParse(progress.Groups[1].Value, out var step)
                        && int.TryParse(progress.Groups[2].Value, out var total))
                    {
                        ProgressChanged?.Invoke(new DiffusionProgress
                        {
                            Step = step,
                            TotalSteps = total,
                            Stage = "Sampling"
                        });
                    }
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"SdCliRunner.HandleLine: {ex.GetType().Name}: {ex.Message}");
                }
            }

            process.OutputDataReceived += HandleLine;
            process.ErrorDataReceived += HandleLine;

            process.Start();
            _current = process;

            // A generation run holds the GPU; tie it to this process so a hard kill of the
            // app takes it with us rather than leaving it grinding with nobody watching.
            ChildProcessJob.Shared.TryAssign(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The whole tree: sd-cli's backend threads keep the GPU allocation alive
                // after the parent is gone, and the next run would fail on VRAM.
                TryKill(process);
                stopwatch.Stop();

                return new DiffusionResult
                {
                    Success = false,
                    ExitCode = -1,
                    Duration = stopwatch.Elapsed,
                    CommandLine = commandLine,
                    Log = log.ToString(),
                    ErrorMessage = "Generation was cancelled."
                };
            }

            stopwatch.Stop();
            var exitCode = process.ExitCode;

            var files = ResolveOutputs(savedPaths, outputPath, startedAt);

            if (exitCode != 0)
            {
                return new DiffusionResult
                {
                    Success = false,
                    ExitCode = exitCode,
                    Duration = stopwatch.Elapsed,
                    CommandLine = commandLine,
                    Log = log.ToString(),
                    OutputFiles = files,
                    ErrorMessage = SummariseFailure(log.ToString(), exitCode)
                };
            }

            if (files.Count == 0)
            {
                return new DiffusionResult
                {
                    Success = false,
                    ExitCode = exitCode,
                    Duration = stopwatch.Elapsed,
                    CommandLine = commandLine,
                    Log = log.ToString(),
                    ErrorMessage = "sd-cli reported success but wrote no output file."
                };
            }

            var video = files.FirstOrDefault(f =>
                SdCliCommandBuilder.VideoExtensions.Contains(
                    Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));

            string? playable = null;
            if (transcodeVideo && video is not null)
            {
                playable = await TryTranscodeAsync(video, ffmpegPath, cancellationToken);
            }

            // The poster goes with whichever file the library will list, so the chat can find
            // it from the path alone.
            var posterFor = playable ?? video;
            var poster = posterFor is null
                ? null
                : await TryPosterFrameAsync(posterFor, ffmpegPath, cancellationToken);

            AutomatonDebug.LogInfo($"SdCliRunner.RunAsync: Exit - {files.Count} file(s) in {stopwatch.Elapsed}");

            return new DiffusionResult
            {
                Success = true,
                ExitCode = exitCode,
                Duration = stopwatch.Elapsed,
                CommandLine = commandLine,
                Log = log.ToString(),
                OutputFiles = files,
                PlayableVideoPath = playable,
                PosterFramePath = poster
            };
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SdCliRunner.RunAsync: {ex.GetType().Name}: {ex.Message}");
            stopwatch.Stop();

            return new DiffusionResult
            {
                Success = false,
                ExitCode = -1,
                Duration = stopwatch.Elapsed,
                CommandLine = commandLine,
                Log = log.ToString(),
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            _current = null;
            _gate.Release();
        }
    }

    /// <summary>Stops the run in progress, if there is one.</summary>
    public void Cancel() => TryKill(_current);

    /// <summary>
    /// Works out which files the run produced.
    ///
    /// The log is believed first, because sd-cli names each file it saves. The directory
    /// sweep is the fallback for when that line changes wording again: the output name is
    /// known, so any file starting with it and touched since the run began is ours.
    /// Batches land as "name_0.png", "name_1.png", which is why this is a prefix match
    /// rather than an exact one.
    /// </summary>
    private static List<string> ResolveOutputs(List<string> savedPaths, string outputPath, DateTime startedAt)
    {
        var fromLog = savedPaths
            .Select(p => Path.IsPathRooted(p) ? p : Path.GetFullPath(p))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (fromLog.Count > 0)
        {
            fromLog.Sort(StringComparer.OrdinalIgnoreCase);
            return fromLog;
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return [];
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        var stem = Path.GetFileNameWithoutExtension(outputPath);

        try
        {
            return Directory
                .EnumerateFiles(dir, stem + "*", SearchOption.TopDirectoryOnly)
                .Where(f => File.GetLastWriteTimeUtc(f) >= startedAt)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SdCliRunner.ResolveOutputs: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Turns the generated container into an mp4.
    ///
    /// stable-diffusion.cpp will only mux into .avi, .webm or .webp - it rewrites
    /// anything else to .avi - and none of those play in an Avalonia surface. Rather than
    /// hand the user a file the app cannot show, ffmpeg makes an mp4 beside it. The
    /// original is kept: the transcode is a convenience, not the artifact.
    ///
    /// A missing ffmpeg is not an error. The .avi is still there and still valid.
    /// </summary>
    private static async Task<string?> TryTranscodeAsync(
        string videoPath,
        string? ffmpegPath,
        CancellationToken cancellationToken)
    {
        var ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath;
        var target = Path.ChangeExtension(videoPath, ".mp4");

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            // yuv420p because the default pixel format for this input is one many players
            // refuse; -movflags +faststart so it can begin playing before it is fully read.
            foreach (var arg in (string[])
                     ["-y", "-i", videoPath, "-c:v", "libx264", "-pix_fmt", "yuv420p",
                      "-movflags", "+faststart", target])
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            ChildProcessJob.Shared.TryAssign(process);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            await process.WaitForExitAsync(timeout.Token);

            if (process.ExitCode == 0 && File.Exists(target))
            {
                AutomatonDebug.LogInfo($"SdCliRunner.TryTranscodeAsync: wrote '{target}'");
                return target;
            }

            AutomatonDebug.LogWarning($"SdCliRunner.TryTranscodeAsync: ffmpeg exited {process.ExitCode}");
            return null;
        }
        catch (Exception ex)
        {
            // Almost always "ffmpeg is not installed", which is a fine thing to be.
            AutomatonDebug.LogWarning($"SdCliRunner.TryTranscodeAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Pulls the first frame out of a video as a PNG beside it.
    ///
    /// Without one a clip shows up in the chat as a grey rectangle, which says nothing
    /// about what was generated - and a two-second clip is quicker to judge from a still
    /// than from opening a player. The poster is a convenience like the transcode: a
    /// missing ffmpeg costs the still, not the video.
    /// </summary>
    private static async Task<string?> TryPosterFrameAsync(
        string videoPath,
        string? ffmpegPath,
        CancellationToken cancellationToken)
    {
        var ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath;
        var target = Images.ImageLibrary.PosterFor(videoPath);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            // -update 1 because a single-frame output to a plain .png name is otherwise
            // treated as an image sequence, which ffmpeg warns about and some builds refuse.
            foreach (var arg in (string[])
                     ["-y", "-i", videoPath, "-frames:v", "1", "-update", "1", target])
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            ChildProcessJob.Shared.TryAssign(process);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));

            await process.WaitForExitAsync(timeout.Token);

            if (process.ExitCode == 0 && File.Exists(target))
            {
                AutomatonDebug.LogInfo($"SdCliRunner.TryPosterFrameAsync: wrote '{target}'");
                return target;
            }

            AutomatonDebug.LogWarning($"SdCliRunner.TryPosterFrameAsync: ffmpeg exited {process.ExitCode}");
            return null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"SdCliRunner.TryPosterFrameAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Picks the line worth showing out of a failed run's log.
    ///
    /// A failure prints hundreds of lines of model loading before the one that matters,
    /// and "exit code 1" on its own tells the user nothing they can act on.
    /// </summary>
    private static string SummariseFailure(string log, int exitCode)
    {
        var lines = log.Replace("\r\n", "\n").Split('\n');

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();

            if (line.Length == 0)
            {
                continue;
            }

            if (line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("error:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("out of memory", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }

        return $"sd-cli exited with code {exitCode}.";
    }

    private static string ExtractOutputPath(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == "-o" || args[i] == "--output")
            {
                return args[i + 1];
            }
        }

        return string.Empty;
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"SdCliRunner.TryKill: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static DiffusionResult Failed(string message) => new()
    {
        Success = false,
        ExitCode = -1,
        ErrorMessage = message
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Cancel();
        _gate.Dispose();
    }
}
