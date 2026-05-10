using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Automaton.Core.Interfaces;

namespace Automaton.Tools.Services;

public sealed class BackgroundProcessManager
{
    private readonly ConcurrentDictionary<string, BackgroundProcessJob> _jobs = new();

    public BackgroundProcessSnapshot Start(
        string toolName,
        string description,
        string command,
        ProcessStartInfo startInfo,
        Action<UIMessage>? uiMessageCallback)
    {
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var job = new BackgroundProcessJob(
            Guid.NewGuid().ToString("n"),
            toolName,
            description,
            command,
            startInfo.WorkingDirectory,
            process,
            uiMessageCallback);

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start background process");
        }

        job.SetStarted(process.Id);
        _jobs[job.JobId] = job;
        job.RunCaptureLoop();

        uiMessageCallback?.Invoke(new UIMessage
        {
            Type = UIMessageType.StatusUpdate,
            Content = $"Background job started: {job.Description} [{job.JobId}] (pid {job.ProcessId})",
            ToolName = toolName,
            Role = "tool"
        });

        return job.CreateSnapshot();
    }

    public BackgroundProcessSnapshot GetSnapshot(string jobId)
    {
        return GetJob(jobId).CreateSnapshot();
    }

    public async Task<BackgroundProcessSnapshot> WaitAsync(string jobId, int timeoutMs, CancellationToken cancellationToken)
    {
        var job = GetJob(jobId);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await job.Completion.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return job.CreateSnapshot();
    }

    public BackgroundProcessSnapshot Cancel(string jobId)
    {
        var job = GetJob(jobId);
        job.Cancel();
        return job.CreateSnapshot();
    }

    private BackgroundProcessJob GetJob(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var job))
        {
            return job;
        }

        throw new KeyNotFoundException($"Background job not found: {jobId}");
    }

    public sealed record BackgroundProcessSnapshot(
        string JobId,
        string ToolName,
        string Description,
        string Command,
        string WorkingDirectory,
        bool IsRunning,
        int? ProcessId,
        int? ExitCode,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        int StdoutLineCount,
        int StderrLineCount,
        string RecentStdout,
        string RecentStderr);

    private sealed class BackgroundProcessJob
    {
        private const int MaxBufferChars = 32000;
        private readonly object _lock = new();
        private readonly Process _process;
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<UIMessage>? _uiMessageCallback;
        private bool _isRunning = true;
        private int? _exitCode;
        private DateTimeOffset? _endedAt;

        public BackgroundProcessJob(
            string jobId,
            string toolName,
            string description,
            string command,
            string workingDirectory,
            Process process,
            Action<UIMessage>? uiMessageCallback)
        {
            JobId = jobId;
            ToolName = toolName;
            Description = description;
            Command = command;
            WorkingDirectory = workingDirectory;
            _process = process;
            _uiMessageCallback = uiMessageCallback;
        }

        public string JobId { get; }
        public string ToolName { get; }
        public string Description { get; }
        public string Command { get; }
        public string WorkingDirectory { get; }
        public int? ProcessId { get; private set; }
        public DateTimeOffset StartedAt { get; private set; }
        public int StdoutLineCount { get; private set; }
        public int StderrLineCount { get; private set; }
        public Task Completion => _completion.Task;

        public void SetStarted(int processId)
        {
            ProcessId = processId;
            StartedAt = DateTimeOffset.UtcNow;
        }

        public void RunCaptureLoop()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var stdoutTask = PumpAsync(_process.StandardOutput, isError: false);
                    var stderrTask = PumpAsync(_process.StandardError, isError: true);
                    await _process.WaitForExitAsync();
                    await Task.WhenAll(stdoutTask, stderrTask);
                    Complete(_process.ExitCode);
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
            });
        }

        public void Cancel()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            Complete(_process.HasExited ? _process.ExitCode : -1);
        }

        public BackgroundProcessSnapshot CreateSnapshot()
        {
            lock (_lock)
            {
                return new BackgroundProcessSnapshot(
                    JobId,
                    ToolName,
                    Description,
                    Command,
                    WorkingDirectory,
                    _isRunning,
                    ProcessId,
                    _exitCode,
                    StartedAt,
                    _endedAt,
                    StdoutLineCount,
                    StderrLineCount,
                    _stdout.ToString(),
                    _stderr.ToString());
            }
        }

        private async Task PumpAsync(StreamReader reader, bool isError)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null)
                {
                    break;
                }

                lock (_lock)
                {
                    AppendBounded(isError ? _stderr : _stdout, line + Environment.NewLine);
                    if (isError)
                    {
                        StderrLineCount++;
                    }
                    else
                    {
                        StdoutLineCount++;
                    }
                }
            }
        }

        private void Complete(int exitCode)
        {
            lock (_lock)
            {
                if (!_isRunning)
                {
                    return;
                }

                _isRunning = false;
                _exitCode = exitCode;
                _endedAt = DateTimeOffset.UtcNow;
            }

            _uiMessageCallback?.Invoke(new UIMessage
            {
                Type = UIMessageType.StatusUpdate,
                Content = $"Background job finished: {Description} [{JobId}] with exit code {exitCode}",
                ToolName = ToolName,
                Role = "tool",
                IsError = exitCode != 0
            });

            _completion.TrySetResult();
        }

        private void Fail(Exception ex)
        {
            lock (_lock)
            {
                if (!_isRunning)
                {
                    return;
                }

                _isRunning = false;
                _exitCode = -1;
                _endedAt = DateTimeOffset.UtcNow;
                AppendBounded(_stderr, ex.Message + Environment.NewLine);
                StderrLineCount++;
            }

            _uiMessageCallback?.Invoke(new UIMessage
            {
                Type = UIMessageType.StatusUpdate,
                Content = $"Background job failed: {Description} [{JobId}] - {ex.Message}",
                ToolName = ToolName,
                Role = "tool",
                IsError = true
            });

            _completion.TrySetException(ex);
        }

        private static void AppendBounded(StringBuilder builder, string text)
        {
            builder.Append(text);
            if (builder.Length > MaxBufferChars)
            {
                builder.Remove(0, builder.Length - MaxBufferChars);
            }
        }
    }
}
