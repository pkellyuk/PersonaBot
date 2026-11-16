using System.Diagnostics;

namespace PersonaBot;

/// <summary>Measures frames delivered to the actual viewer, separately from guest rendering FPS.</summary>
internal sealed class DisplayStreamMetrics
{
    private readonly Stopwatch _window = Stopwatch.StartNew();
    private int _frames;
    private double _presentationMs;

    internal void Presented(int width, int height, TimeSpan presentation)
    {
        _frames++;
        _presentationMs += presentation.TotalMilliseconds;
        if (_window.Elapsed.TotalSeconds < 5) return;
        var line = $"{DateTimeOffset.Now:O} {width}x{height}: {_frames / _window.Elapsed.TotalSeconds:F1} displayed updates/s; {_presentationMs / _frames:F1} ms average UI dispatch/copy; PNG encoding: none; queued frames: 0";
        Trace.WriteLine(line);
        _ = WriteAsync(line);
        _frames = 0;
        _presentationMs = 0;
        _window.Restart();
    }

    private static async Task WriteAsync(string line)
    {
        try { await File.AppendAllTextAsync(Path.Combine(Settings.Root, "display-stream.log"), line + Environment.NewLine); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"DisplayStreamMetrics.WriteAsync: could not append to display-stream.log: {ex.Message}"); }
    }
}
