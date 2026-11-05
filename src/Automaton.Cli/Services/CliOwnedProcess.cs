using System.Diagnostics;
using System.Text;
using System.IO.Pipes;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliProcessOutput(string Text, long Characters, int Lines, bool Truncated);

/// <summary>One process tree, bounded stream capture, and a completion that includes verified cleanup.</summary>
internal sealed class CliOwnedProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ChildProcessJob _job;
    private readonly AnonymousPipeServerStream? _linuxCleanup;
    private readonly SemaphoreSlim _termination = new(1, 1);
    private readonly CancellationTokenSource _readers = new();
    private readonly Capture _stdout = new(), _stderr = new();
    private readonly Task _stdoutTask, _stderrTask;
    private volatile bool _finished;
    private Task? _dispose;
    private readonly object _disposeLock = new();
    internal int ProcessId { get; }
    internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    internal int? ExitCode { get; private set; }
    internal Task Completion { get; }
    internal Action? Released { get; set; }
    internal CliProcessOutput Stdout => _stdout.Snapshot();
    internal CliProcessOutput Stderr => _stderr.Snapshot();
    internal bool IsRunning => !_finished;

    private CliOwnedProcess(Process process, ChildProcessJob job, bool preserveUtf8Preamble, AnonymousPipeServerStream? linuxCleanup)
    {
        _process = process; _job = job; _linuxCleanup = linuxCleanup; ProcessId = process.Id;
        _stdoutTask = PumpAsync(preserveUtf8Preamble ? new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false) : process.StandardOutput, _stdout);
        _stderrTask = PumpAsync(process.StandardError, _stderr);
        Completion = MonitorAsync();
    }

    internal static CliOwnedProcess Start(ProcessStartInfo start, CancellationToken token, bool preserveUtf8Preamble = false)
    {
        token.ThrowIfCancellationRequested();
        if (start.UseShellExecute || !start.RedirectStandardOutput || !start.RedirectStandardError)
            throw new ArgumentException("Owned processes require redirected stdout/stderr without shell execution.");
        start.StandardOutputEncoding ??= new UTF8Encoding(false);
        start.StandardErrorEncoding ??= new UTF8Encoding(false);
        string? payload = null;
        AnonymousPipeServerStream? cleanup = null;
        try
        {
            if (OperatingSystem.IsLinux()) cleanup = new(PipeDirection.In, HandleInheritability.Inheritable);
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) (start, payload) = CliProcessWorker.Prepare(start, cleanup?.GetClientHandleAsString());
        }
        catch { cleanup?.Dispose(); throw; }
        var job = new ChildProcessJob();
        if (OperatingSystem.IsWindows() && !job.IsAvailable) { job.Dispose(); throw new InvalidOperationException("A Windows job object is required to own CLI child processes."); }
        var process = new Process { StartInfo = start };
        var assigned = false;
        try
        {
            if (!process.Start()) throw new IOException("The child process did not start.");
            cleanup?.DisposeLocalCopyOfClientHandle();
            if (OperatingSystem.IsWindows() && !job.TryAssign(process)) throw new IOException("The CLI could not assign its child to an owned job.");
            assigned = job.IsAvailable;
            if (payload != null)
            {
                token.ThrowIfCancellationRequested();
                process.StandardInput.AutoFlush = true;
                var sending = process.StandardInput.WriteAsync(OperatingSystem.IsLinux() ? payload + "\n" : payload);
                try { sending.WaitAsync(TimeSpan.FromSeconds(5), token).GetAwaiter().GetResult(); }
                catch { _ = sending.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted); throw; }
                // Linux retains this pipe as the broker's parent-lifetime lease.
                if (!OperatingSystem.IsLinux()) process.StandardInput.Close();
            }
            return new(process, job, preserveUtf8Preamble, cleanup);
        }
        catch
        {
            try
            {
                if (assigned) job.TerminateAndWaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                else if (OperatingSystem.IsLinux() && payload != null)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.StandardInput.Close();
                            if (!process.WaitForExit(5000))
                            {
                                process.Kill(entireProcessTree: true);
                                throw new IOException("The failed Linux launch did not confirm descendant cleanup.");
                            }
                        }
                    }
                    catch (InvalidOperationException) { /* Process.Start itself failed. */ }
                }
                else
                    try { if (!process.HasExited) { process.Kill(entireProcessTree: true); if (!process.WaitForExit(3000)) throw new IOException("The failed native launcher did not exit."); } }
                    catch (InvalidOperationException) { /* Process.Start itself failed. */ }
            }
            finally { cleanup?.Dispose(); job.Dispose(); process.Dispose(); }
            throw;
        }
    }

    private async Task PumpAsync(StreamReader reader, Capture capture)
    {
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), _readers.Token).ConfigureAwait(false);
                if (count == 0) return;
                capture.Append(buffer.AsSpan(0, count));
            }
        }
        catch (OperationCanceledException) when (_readers.IsCancellationRequested) { }
    }

    private async Task MonitorAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            ExitCode = _process.ExitCode;
            if (OperatingSystem.IsLinux() && _linuxCleanup != null)
            {
                try
                {
                    CliLinuxProcessWorker.ConfirmCleanup(_linuxCleanup);
                }
                catch (IOException error)
                { throw new IOException("The Linux broker did not confirm descendant cleanup. " + Stderr.Text, error); }
            }
            // A completed parent must not leave descendants holding its pipes/job alive.
            await TerminateTreeAsync().ConfigureAwait(false);
            try { await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                _readers.Cancel();
                await Task.WhenAll(_stdoutTask, _stderrTask).ConfigureAwait(false);
                throw new IOException("A descendant retained the process streams. Cleanup could not be verified on this platform.");
            }
        }
        finally { _finished = true; }
    }

    private async Task TerminateTreeAsync()
    {
        await _termination.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_finished) return;
            if (_job.IsAvailable) await _job.TerminateAndWaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            else if (!_process.HasExited)
            {
                if (OperatingSystem.IsLinux())
                {
                    _process.StandardInput.Close();
                    try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                        throw new IOException("The Linux process broker did not confirm descendant cleanup.");
                    }
                }
                else _process.Kill(entireProcessTree: true);
            }
        }
        finally { _termination.Release(); }
    }

    internal async Task StopAsync()
    {
        await TerminateTreeAsync().ConfigureAwait(false);
        await Completion.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock) return new(_dispose ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally
        {
            _readers.Cancel(); _linuxCleanup?.Dispose(); _job.Dispose();
            try { await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            finally { _process.Dispose(); _readers.Dispose(); Released?.Invoke(); }
        }
    }

    private sealed class Capture
    {
        private const int Maximum = 65536;
        private readonly object _sync = new();
        private readonly StringBuilder _text = new();
        private long _characters;
        private int _lines;
        internal void Append(ReadOnlySpan<char> text)
        {
            lock (_sync)
            {
                _characters += text.Length;
                foreach (var c in text) if (c == '\n') _lines++;
                _text.Append(text);
                if (_text.Length > Maximum) _text.Remove(0, _text.Length - Maximum);
            }
        }
        internal CliProcessOutput Snapshot()
        {
            lock (_sync)
            {
                var text = _text.ToString();
                if (text.Length > 0 && char.IsLowSurrogate(text[0])) text = text[1..];
                return new(text, _characters, _lines, _characters > Maximum);
            }
        }
    }
}
