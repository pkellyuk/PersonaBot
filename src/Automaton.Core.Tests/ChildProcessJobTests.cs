using System;
using System.Diagnostics;
using System.Threading;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A child assigned to the job dies when the job goes, which is what happens to the job when
/// the owning process is killed. Windows only; elsewhere the job is a no-op and says so.
/// </summary>
public sealed class ChildProcessJobTests
{
    [Fact]
    public async System.Threading.Tasks.Task ExplicitTermination_WaitsForTheAssignedJobAndLeavesOtherProcessesAlone()
    {
        using var job = new ChildProcessJob();
        if (!OperatingSystem.IsWindows()) { Assert.False(await job.TerminateAndWaitAsync(TimeSpan.FromSeconds(1))); return; }
        using var owned = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true })!;
        using var unrelated = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            Assert.True(job.TryAssign(owned));
            Assert.True(await job.TerminateAndWaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(owned.HasExited); Assert.False(unrelated.HasExited);
            Assert.True(await job.TerminateAndWaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            if (!owned.HasExited) owned.Kill(entireProcessTree: true);
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            await owned.WaitForExitAsync(); await unrelated.WaitForExitAsync();
        }
    }
    [Fact]
    public void ClosingTheJob_EndsTheChildrenInIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(new ChildProcessJob().IsAvailable);
            return;
        }

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        try
        {
            var job = new ChildProcessJob();
            Assert.True(job.IsAvailable);
            Assert.True(job.TryAssign(child));

            job.Dispose();

            Assert.True(child.WaitForExit(5000), "the child outlived the job");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public void AnUnassignedChild_IsUntouchedByTheJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        try
        {
            var job = new ChildProcessJob();
            job.Dispose();
            Thread.Sleep(300);

            Assert.False(child.HasExited);
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void TryAssign_RejectsANullProcess()
    {
        using var job = new ChildProcessJob();

        Assert.Throws<ArgumentNullException>(() => job.TryAssign(null!));
    }
}
