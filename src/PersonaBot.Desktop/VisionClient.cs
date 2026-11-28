using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using PersonaBot.Vision;

namespace PersonaBot;

/// <summary>
/// The screen tagger on Windows (xidentify): runs PersonaBot's personabot-vision helper, shipped beside the app
/// in "vision" with its models in "vision\models", and talks to it. Each frame's pixels go through a memory-mapped
/// file this process owns; the request and the tags are JSON lines on the helper's stdin and stdout. One frame
/// at a time: a caller that asks while another frame is being tagged waits its turn. If the helper stops, the
/// next request starts it again.
/// </summary>
public sealed class VisionClient : IScreenTagger
{
    private readonly string _helper;
    private readonly string _models;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly string _mapName = $"PersonaBotVision-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private MemoryMappedFile? _map;
    private long _mapCapacity;
    private Process? _process;
    private long _nextId;
    private bool _disposed;

    private VisionClient(string helper, string models, string folder)
    {
        _helper = helper;
        _models = models;
        _folder = folder;
        Trace.WriteLine($"VisionClient: created for {helper}, models {models}, map {_mapName}");
    }

    private readonly string _folder;

    /// <summary>The folder beside the app that holds the helper and its models.</summary>
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "vision");

    /// <summary>The tagger when the helper and at least one model are installed with the app; otherwise null.</summary>
    public static VisionClient? TryCreate() => TryCreate(Folder);

    /// <summary>The tagger in <paramref name="folder"/> (a helper and its "models"), or null when either is missing.</summary>
    public static VisionClient? TryCreate(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var helper = Path.Combine(folder, "personabot-vision.exe");
        var models = Path.Combine(folder, "models");
        var present = File.Exists(helper) && (File.Exists(Path.Combine(models, "omniparser-icon", "model.onnx")) || File.Exists(Path.Combine(models, "rtdetr-v2-r18", "model.onnx")));
        Trace.WriteLine($"VisionClient.TryCreate: {(present ? "found" : "missing")} {helper}");
        return present ? new VisionClient(helper, models, folder) : null;
    }

    public string Description { get; private set; } = Loc.Text("local vision model (starting)");

    public async Task<ScreenTagResult> TagAsync(ReadOnlyMemory<byte> bgra, int width, int height, ScreenTagRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width < 8 || height < 8 || bgra.Length < (long)width * height * 4)
        {
            Trace.TraceWarning($"VisionClient.TagAsync: rejected a {width}x{height} frame of {bgra.Length} bytes");
            throw new ArgumentException($"A {width}x{height} frame needs {(long)width * height * 4} bytes, not {bgra.Length}.");
        }
        await _gate.WaitAsync(token);
        var total = Stopwatch.StartNew();
        try
        {
            await EnsureStartedAsync(token);
            var length = (long)width * height * 4;
            if (_map == null || _mapCapacity < length)
            {
                _map?.Dispose();
                _mapCapacity = Math.Max(length, 1920L * 1200 * 4);
                _map = MemoryMappedFile.CreateNew(_mapName, _mapCapacity, MemoryMappedFileAccess.ReadWrite);
                Trace.WriteLine($"VisionClient.TagAsync: frame map {_mapName} now {_mapCapacity} bytes for a {width}x{height} frame");
            }
            using (var view = _map.CreateViewStream(0, length, MemoryMappedFileAccess.Write)) view.Write(bgra.Span[..(int)length]);
            var id = Interlocked.Increment(ref _nextId);
            var line = JsonSerializer.Serialize(new VisionRequest(id, _mapName, width, height, request.Ui, request.Objects, request.UiSize, request.UiMinScore, request.ObjectMinScore), VisionJson.Default.VisionRequest);
            await _process!.StandardInput.WriteLineAsync(line.AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
            var reply = await ReadReplyAsync(token);
            while (reply.Id != id && reply.Id > 0)
            {
                Trace.TraceWarning($"VisionClient.TagAsync: skipping a stale reply {reply.Id} while waiting for {id}");
                reply = await ReadReplyAsync(token);
            }
            if (reply.Error != null)
            {
                Trace.TraceWarning($"VisionClient.TagAsync: helper error for frame {id} ({width}x{height}): {reply.Error}");
                throw new IOException(Loc.Format("The vision helper couldn't tag the frame: {0}", reply.Error));
            }
            var number = 0;
            var tags = (reply.Tags ?? []).Select(t => new ScreenTag(++number, t.Kind, t.Label, t.Score, t.X, t.Y, t.W, t.H)).ToList();
            return new ScreenTagResult(tags, total.Elapsed.TotalMilliseconds, reply.Timings ?? "");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException && !token.IsCancellationRequested)
        {
            Trace.TraceWarning($"VisionClient.TagAsync: {ex.GetType().Name}: {ex.Message} after {total.ElapsedMilliseconds}ms; the helper will be restarted");
            StopHelper();
            throw new IOException(Loc.Format("Tagging failed: {0}", ex.Message), ex);
        }
        catch (OperationCanceledException)
        {
            // A reply may still arrive for this frame; a fresh helper keeps requests and replies in step.
            Trace.WriteLine($"VisionClient.TagAsync: cancelled after {total.ElapsedMilliseconds}ms; stopping the helper to keep replies in step");
            StopHelper();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureStartedAsync(CancellationToken token)
    {
        if (_process is { HasExited: false }) return;
        StopHelper();
        Trace.WriteLine($"VisionClient.EnsureStartedAsync enter: {_helper}");
        var info = new ProcessStartInfo(_helper)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = _folder
        };
        info.ArgumentList.Add("--serve");
        info.ArgumentList.Add(_models);
        var watch = Stopwatch.StartNew();
        _process = Process.Start(info) ?? throw new IOException(Loc.Text("The vision helper couldn't start."));
        Trace.WriteLine($"VisionClient.EnsureStartedAsync: helper pid {_process.Id} started; waiting up to 60s for ready");
        _process.StandardInput.AutoFlush = false;
        var log = Path.Combine(Settings.Root, "vision.log");
        _ = Task.Run(async () =>
        {
            // The helper's own log (model loading, DirectML or CPU, failed frames).
            try { while (await _process.StandardError.ReadLineAsync() is { } line) await File.AppendAllTextAsync(log, DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Trace.WriteLine($"VisionClient.EnsureStartedAsync: stopped copying the helper's log: {ex.GetType().Name}: {ex.Message}");
            }
        });
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
        ready.CancelAfter(TimeSpan.FromSeconds(60));
        var reply = await ReadReplyAsync(ready.Token);
        if (!reply.Ready)
        {
            Trace.TraceError($"VisionClient.EnsureStartedAsync: the helper's first reply wasn't 'ready' (id {reply.Id}, error {reply.Error ?? "none"})");
            throw new IOException(Loc.Text("The vision helper didn't say it was ready."));
        }
        Description = Loc.Format("{0} · local vision model", reply.Provider ?? "?");
        Trace.WriteLine($"VisionClient.EnsureStartedAsync exit: ready on {reply.Provider} after {watch.ElapsedMilliseconds}ms");
    }

    private async Task<VisionReply> ReadReplyAsync(CancellationToken token)
    {
        var line = await _process!.StandardOutput.ReadLineAsync(token);
        if (line is null)
        {
            Trace.TraceError($"VisionClient.ReadReplyAsync: the helper closed its output (exited={_process.HasExited}); see vision.log");
            throw new IOException(Loc.Text("The vision helper stopped (see vision.log)."));
        }
        var reply = JsonSerializer.Deserialize(line, VisionJson.Default.VisionReply);
        if (reply is null)
        {
            Trace.TraceWarning("VisionClient.ReadReplyAsync: the helper sent an empty reply");
            throw new IOException(Loc.Text("The vision helper sent an empty reply."));
        }
        return reply;
    }

    private void StopHelper()
    {
        if (_process == null) return;
        Trace.WriteLine($"VisionClient.StopHelper enter: exited={_process.HasExited}");
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(2000))
                {
                    Trace.TraceWarning("VisionClient.StopHelper: the helper didn't exit within 2s of closing its input; killing it");
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            Trace.WriteLine($"VisionClient.StopHelper: {ex.Message}");
        }
        _process.Dispose();
        _process = null;
        Trace.WriteLine("VisionClient.StopHelper exit");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Trace.WriteLine("VisionClient.DisposeAsync enter");
        await _gate.WaitAsync();
        try
        {
            StopHelper();
            _map?.Dispose();
            _map = null;
        }
        finally
        {
            _gate.Release();
        }
        Trace.WriteLine("VisionClient.DisposeAsync exit");
    }
}
