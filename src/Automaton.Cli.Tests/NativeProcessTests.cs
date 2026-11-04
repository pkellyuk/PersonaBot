using System.Diagnostics;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class NativeProcessTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "native-process", Guid.NewGuid().ToString("N"))).FullName;
    private ProcessStartInfo Start(string mode, string name = "owned")
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _folder };
        foreach (var arg in new[] { McpFixtures.AssemblyPath, "process", mode, Path.Combine(_folder, name + ".log") }) start.ArgumentList.Add(arg);
        return start;
    }
    private async Task Records(int count, string name = "owned")
    {
        var path = Path.Combine(_folder, name + ".log"); var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            try { if (File.Exists(path) && McpFixtures.Records(_folder, name).Length >= count) return; } catch (IOException) { }
            await Task.Delay(10);
        }
        Assert.Fail("The controlled child did not record its startup in time.");
    }

    [Fact]
    public async Task Capture_is_bounded_even_without_newlines_and_normal_output_retains_Unicode()
    {
        await using var host = new CliProcessHost();
        await using (var process = host.Start(Start("normal"), default))
        { await process.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Contains("α+😀", process.Stdout.Text); Assert.Contains("α+😀", process.Stderr.Text); Assert.Equal(0, process.ExitCode); }
        await using (var process = host.Start(Start("flood", "flood"), default))
        {
            await process.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(0, process.ExitCode);
            Assert.InRange(process.Stdout.Text.Length, 1, 65536); Assert.True(process.Stdout.Truncated); Assert.Equal(200003, process.Stdout.Characters); Assert.EndsWith("END", process.Stderr.Text);
        }
        McpFixtures.AssertExited(_folder, "owned"); McpFixtures.AssertExited(_folder, "flood");
    }

    [Fact]
    public async Task Stopping_one_owned_tree_reaps_descendants_and_leaves_an_unrelated_process_alive()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var unrelated = Process.Start(Start("hang", "unrelated"))!;
        try
        {
            await using var host = new CliProcessHost(); await using var process = host.Start(Start("tree"), default); await Records(2);
            await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(6)); Assert.True(process.Completion.IsCompleted); McpFixtures.AssertExited(_folder, "owned"); Assert.False(unrelated.HasExited);
        }
        finally { if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true); await unrelated.WaitForExitAsync(); }
    }

    [Fact]
    public async Task A_parent_exit_does_not_leave_its_child_holding_capture_open()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        await using var host = new CliProcessHost(); await using var process = host.Start(Start("parent-exit"), default);
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(6)); Assert.Equal(0, process.ExitCode); await Records(2); McpFixtures.AssertExited(_folder, "owned");
    }

    [Fact]
    public async Task Fast_exits_and_immediately_spawned_descendants_cannot_escape_Windows_job_assignment()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var host = new CliProcessHost();
        for (var i = 0; i < 12; i++)
        {
            await using var process = host.Start(CliShellTool.StartInfo("exit /b 0", "cmd.exe", _folder), default);
            await process.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(0, process.ExitCode);
        }
        await using var early = host.Start(Start("early-parent-exit"), default);
        await early.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(0, early.ExitCode);
        await Records(2); McpFixtures.AssertExited(_folder, "owned");
    }

    [Fact]
    public async Task Linux_detached_child_is_reaped_after_its_parent_exits()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var host = new CliProcessHost();
        await using var process = host.Start(Start("detached-parent-exit"), default);
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(0, process.ExitCode); await Records(2); McpFixtures.AssertExited(_folder, "owned");
    }

    [Fact]
    public async Task Host_shutdown_rejects_new_launches_and_waits_for_every_owned_process()
    {
        var host = new CliProcessHost(); host.Start(Start("hang", "one"), default); host.Start(Start("hang", "two"), default);
        await Records(1, "one"); await Records(1, "two"); await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6));
        McpFixtures.AssertExited(_folder, "one"); McpFixtures.AssertExited(_folder, "two");
        Assert.Throws<ObjectDisposedException>(() => host.Start(Start("normal", "late"), default)); Assert.False(File.Exists(Path.Combine(_folder, "late.log")));
    }

    [Fact]
    public async Task CLI_shell_cancellation_and_timeout_wait_for_cleanup_in_the_selected_folder()
    {
        await using var host = new CliProcessHost(); await using var jobs = new CliBackgroundProcesses(host); var tool = new CliShellTool(host, jobs);
        var command = $"dotnet \"{McpFixtures.AssemblyPath}\" process tree \"{Path.Combine(_folder, "owned.log")}\"";
        using var stop = new CancellationTokenSource();
        var turn = tool.ExecuteAsync(JsonSerializer.Serialize(new { command, description = "Controlled process tree", timeout = 10000 }), new() { Directory = _folder, AskPermissionCallback = _ => Task.CompletedTask, CancellationToken = stop.Token });
        await Records(OperatingSystem.IsWindows() ? 2 : 1); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(TimeSpan.FromSeconds(6))); McpFixtures.AssertExited(_folder, "owned");
        await Assert.ThrowsAsync<TimeoutException>(() => tool.ExecuteAsync(JsonSerializer.Serialize(new { command = "dotnet --version", description = "Timeout before output", timeout = 1 }), new() { Directory = _folder, AskPermissionCallback = _ => Task.CompletedTask }));
    }

    [Fact]
    public async Task Background_cancellation_waits_for_capture_and_wait_cancellation_does_not_stop_the_job()
    {
        await using var host = new CliProcessHost(); await using var jobs = new CliBackgroundProcesses(host);
        var started = jobs.Start(Start("hang"), "Controlled job", "fixture", 10000, null, default); await Records(1);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jobs.WaitAsync(started.JobId, 1000, stop.Token)); Assert.True(jobs.Status(started.JobId).IsRunning);
        var ended = await jobs.CancelAsync(started.JobId, default); Assert.False(ended.IsRunning); Assert.Equal("cancelled", ended.Status); McpFixtures.AssertExited(_folder, "owned");
    }
}
