using System.Text.Json;

namespace Automaton.Cli.Services;

internal sealed record CliRunResult(string RunId, string Status, int ExitCode, string Answer = "", string? Error = null, CliExecutionUsage? Usage = null, bool ReadOnly = false);

internal sealed class CliRunOutput(string format, TextWriter output, TextWriter error) : IDisposable
{
    private readonly object _sync = new();
    private bool _finished;
    private long _sequence;
    private readonly CancellationTokenSource _brokenPipe = new();
    internal CancellationToken BrokenPipeToken => _brokenPipe.Token;
    internal void Event(string runId, string type, object? data = null)
    {
        lock (_sync)
        {
            if (_finished) return;
            if (format == "jsonl") Write(new { schemaVersion = 1, runId, sequence = ++_sequence, type, data });
        }
    }

    internal void Finish(CliRunResult result)
    {
        lock (_sync)
        {
            if (_finished) return;
            _finished = true;
            if (format == "text")
            {
                if (!string.IsNullOrEmpty(result.Answer)) output.WriteLine(result.Answer);
                if (!string.IsNullOrEmpty(result.Error)) error.WriteLine(result.Error);
                error.WriteLine($"Run {result.RunId}: {result.Status}" + (result.ReadOnly ? " (read-only review)" : ""));
            }
            else Write(new { schemaVersion = 1, runId = result.RunId, sequence = ++_sequence, type = "result",
                status = result.Status, exitCode = result.ExitCode, answer = result.Answer, error = result.Error, usage = result.Usage, readOnly = result.ReadOnly });
            output.Flush();
        }
    }

    private void Write(object value)
    {
        try { output.WriteLine(JsonSerializer.Serialize(value)); output.Flush(); }
        catch (IOException) { _brokenPipe.Cancel(); throw; }
    }
    public void Dispose() => _brokenPipe.Dispose();
}
