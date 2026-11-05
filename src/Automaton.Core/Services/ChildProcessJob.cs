using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Automaton.Core.Services;

/// <summary>
/// Ties child processes to this process's life on Windows.
/// </summary>
/// <remarks>
/// <para>
/// A clean exit disposes the launchers and they stop what they started. A hard kill - Task
/// Manager, a crash, the debugger's stop button - runs none of that, and a llama-server left
/// behind holds its port and its VRAM with nobody to stop it. A Windows job object with
/// <c>KILL_ON_JOB_CLOSE</c> closes that gap: children are assigned to a job this process owns,
/// and when the last handle to the job goes - which the kernel does for us when this process
/// dies however it dies - every process in it is terminated.
/// </para>
/// <para>
/// Windows only; elsewhere every method is a quiet no-op. Assignment is best effort and never
/// fails a launch: a process that could not be assigned (an unusual job configuration on the
/// parent) is logged and behaves as it did before.
/// </para>
/// </remarks>
public sealed class ChildProcessJob : IDisposable
{
    private static readonly object SharedLock = new();
    private static ChildProcessJob? _shared;

    private readonly SafeJobHandle? _job;
    private bool _disposed;

    /// <summary>The job every launcher in this process assigns its children to.</summary>
    public static ChildProcessJob Shared
    {
        get
        {
            lock (SharedLock)
            {
                return _shared ??= new ChildProcessJob();
            }
        }
    }

    public ChildProcessJob()
    {
        AutomatonDebug.Log("ChildProcessJob: Entry - creating job object");

        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.Log("ChildProcessJob: Exit - not Windows; children are not tied to this process");
            return;
        }

        try
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                AutomatonDebug.LogWarning($"ChildProcessJob: Exit - CreateJobObject failed ({Marshal.GetLastWin32Error()})");
                return;
            }

            _job = new SafeJobHandle(handle);

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE }
            };
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, buffer, (uint)size))
                {
                    AutomatonDebug.LogWarning($"ChildProcessJob: Exit - SetInformationJobObject failed ({Marshal.GetLastWin32Error()})");
                    _job.Dispose();
                    _job = null;
                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            AutomatonDebug.Log("ChildProcessJob: Exit - job created; children will die with this process");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChildProcessJob: Exit - could not create a job object: {ex.Message}");
            _job = null;
        }
    }

    /// <summary>True when children can be tied to this process here.</summary>
    public bool IsAvailable => _job != null && !_disposed;

    /// <summary>Explicitly terminates this job and waits for its assigned process count to reach zero.</summary>
    public async Task<bool> TerminateAndWaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return false;
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (!TerminateJobObject(_job!, 1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var started = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QueryInformationJobObject(_job!, 1, out var info, (uint)Marshal.SizeOf<JobAccounting>(), out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (info.ActiveProcesses == 0) return true;
            if (started.Elapsed >= timeout) throw new TimeoutException("Assigned child processes did not exit before the job deadline.");
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle job, int infoClass, out JobAccounting info, uint infoLength, out uint returnedLength);

    /// <summary>
    /// Puts <paramref name="process"/> in the job, so it ends when this process does. Returns
    /// false, with the reason logged, when that is not possible; the process runs regardless.
    /// </summary>
    public bool TryAssign(Process process)
    {
        if (process == null)
        {
            throw new ArgumentNullException(nameof(process));
        }

        if (!IsAvailable)
        {
            AutomatonDebug.Log("ChildProcessJob.TryAssign: Exit - no job on this platform; child is not tied to this process");
            return false;
        }

        try
        {
            AutomatonDebug.Log($"ChildProcessJob.TryAssign: Entry - pid={process.Id}");

            if (!AssignProcessToJobObject(_job!, process.Handle))
            {
                AutomatonDebug.LogWarning($"ChildProcessJob.TryAssign: Exit - could not assign pid {process.Id} ({Marshal.GetLastWin32Error()}); it will outlive this process if this process is killed");
                return false;
            }

            AutomatonDebug.Log($"ChildProcessJob.TryAssign: Exit - pid {process.Id} tied to this process");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChildProcessJob.TryAssign: Exit - {ex.Message}");
            return false;
        }
    }

    /// <summary>Closes the job, which on Windows terminates everything still in it.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _job?.Dispose();
        AutomatonDebug.Log("ChildProcessJob: disposed");
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private sealed class SafeJobHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle(IntPtr handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
