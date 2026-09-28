using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Faces;

/// <summary>One still of the room.</summary>
/// <param name="Jpeg">The picture, sized to fit a vision request (about 180KB at most).</param>
/// <param name="Source">Where it came from, for the log and the tool's report.</param>
public sealed record CameraSnapshot(byte[] Jpeg, string Source, DateTime TakenAt);

/// <summary>
/// Takes a picture of the room for a chat to look at with its own vision.
///
/// Only one program can hold the webcam. When the face server is running it may already have
/// the camera open, so it is asked first (/snapshot.jpg: its latest plain frame, or one frame
/// it takes itself). Otherwise camera_snapshot.py - OpenCV and nothing else, beside
/// face_server.py - opens the camera, takes one frame and closes it again.
/// </summary>
public sealed class CameraSnapshotService
{
    public const string HelperRelativePath = "face-server\\camera_snapshot.py";

    private static readonly TimeSpan HelperTimeout = TimeSpan.FromSeconds(40);

    public static string HelperPath => Path.Combine(AppContext.BaseDirectory, HelperRelativePath);

    public async Task<CameraSnapshot> TakeAsync(FaceDetectConfig config, CancellationToken cancellationToken = default)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        AutomatonDebug.Log($"CameraSnapshotService.TakeAsync: Entry - camera {config.CameraIndex}");
        using (var client = new FaceDetectClient(config.ResolveServerUri()))
        {
            var health = await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            if (health != null)
            {
                var (jpeg, source) = await client.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                AutomatonDebug.Log($"CameraSnapshotService.TakeAsync: Exit - {jpeg.Length / 1024}KB from the face server ({source})");
                return new CameraSnapshot(jpeg, $"face server, {source}", DateTime.Now);
            }
        }

        var snapshot = await RunHelperAsync(config, cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"CameraSnapshotService.TakeAsync: Exit - {snapshot.Jpeg.Length / 1024}KB from the helper");
        return snapshot;
    }

    private static async Task<CameraSnapshot> RunHelperAsync(FaceDetectConfig config, CancellationToken cancellationToken)
    {
        var python = config.ResolvePython();
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
        {
            throw new InvalidOperationException("No Python with OpenCV was found to take the picture. Set python.exe on the Models page, Faces tab.");
        }

        var helper = HelperPath;
        if (!File.Exists(helper))
        {
            throw new InvalidOperationException($"The snapshot helper is missing: {helper}. Rebuild Automaton.");
        }

        var output = Path.Combine(Path.GetTempPath(), $"automaton-camera-{Guid.NewGuid():N}.jpg");
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(helper);
        start.ArgumentList.Add("--camera");
        start.ArgumentList.Add(config.CameraIndex.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(output);
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        AutomatonDebug.Log($"CameraSnapshotService.RunHelperAsync: {python} {helper} --camera {config.CameraIndex}");
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {python}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HelperTimeout);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new InvalidOperationException($"The camera did not give a picture within {HelperTimeout.TotalSeconds:0} seconds.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        try
        {
            var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? string.Empty;
            if (line.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean() && File.Exists(output))
                {
                    var jpeg = await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false);
                    return new CameraSnapshot(jpeg, $"camera {config.CameraIndex}, single frame", DateTime.Now);
                }

                if (root.TryGetProperty("error", out var error))
                {
                    throw new InvalidOperationException(error.GetString() ?? "The camera did not give a picture.");
                }
            }

            var why = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            AutomatonDebug.LogWarning($"CameraSnapshotService.RunHelperAsync: exit {process.ExitCode}: {why}");
            throw new InvalidOperationException($"The snapshot helper failed (exit {process.ExitCode}): {LastLine(why)}");
        }
        finally
        {
            TryDelete(output);
        }
    }

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "no output";

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AutomatonDebug.LogWarning($"CameraSnapshotService.TryKill: {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException ex)
        {
            AutomatonDebug.LogWarning($"CameraSnapshotService.TryDelete: {path}: {ex.Message}");
        }
    }
}
