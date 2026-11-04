using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.IO.Pipes;

namespace Automaton.Cli.Services;

/// <summary>A per-tool Linux subreaper. Its parent's pipe, rather than a PID or creating thread, owns its lifetime.</summary>
[SupportedOSPlatform("linux")]
internal static class CliLinuxProcessWorker
{
    internal const string Argument = "--cli-linux-process-worker-v1";
    internal const string CleanupAcknowledgement = "CLI1DONE";
    private const int Maximum = 1_000_000;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor { internal int Descriptor; internal short Events, Returned; }
    [DllImport("libc", SetLastError = true)] private static extern int poll(ref PollDescriptor descriptor, nuint count, int timeout);

    internal static void ConfirmCleanup(AnonymousPipeServerStream pipe)
    {
        // The broker has already exited. Its complete acknowledgement must be
        // buffered now. Never wait for EOF: a killed broker could have left a
        // descendant holding an inherited writer open.
        var handle = pipe.SafePipeHandle; var retained = false;
        try
        {
            handle.DangerousAddRef(ref retained);
            var descriptor = new PollDescriptor { Descriptor = checked((int)handle.DangerousGetHandle()), Events = 1 };
            var bytes = new byte[8]; var offset = 0; var watch = Stopwatch.StartNew();
            while (offset < bytes.Length)
            {
                var available = poll(ref descriptor, 1, 0);
                if (available < 0 && Marshal.GetLastPInvokeError() == 4 && watch.Elapsed < TimeSpan.FromSeconds(3)) continue;
                if (available <= 0 || (descriptor.Returned & 1) == 0) throw new IOException("The Linux cleanup acknowledgement is missing.");
                var read = pipe.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) throw new IOException("The Linux cleanup acknowledgement is incomplete.");
                offset += read;
            }
            if (Encoding.ASCII.GetString(bytes) != CleanupAcknowledgement) throw new IOException("The Linux cleanup acknowledgement is invalid.");
        }
        finally { if (retained) handle.DangerousRelease(); }
    }

    internal static async Task<int> RunAsync(string cleanupPipe)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var input = Console.OpenStandardInput();
        using var cleanup = new AnonymousPipeClientStream(PipeDirection.Out, cleanupPipe);
        Process? target = null; Task? exited = null;
        try
        {
            var request = await ReadRequestAsync(input).ConfigureAwait(false);
            LinuxChildren.Initialize();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stopped.TrySetResult(); });
            ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; stopped.TrySetResult(); };
            Console.CancelKeyPress += cancel;
            try
            {
                var start = new ProcessStartInfo(request.FileName)
                { Arguments = request.Arguments, WorkingDirectory = request.Directory, UseShellExecute = false, RedirectStandardInput = true };
                foreach (var argument in request.ArgumentList) start.ArgumentList.Add(argument);
                start.Environment.Clear(); foreach (var pair in request.Environment) start.Environment[pair.Key] = pair.Value;
                target = Process.Start(start) ?? throw new IOException("Native command did not start.");
                target.StandardInput.Close();
                exited = target.WaitForExitAsync();
                // A synchronous pipe read gets its own background task. Main must
                // still observe target exit when the parent keeps its lease open.
                var parentEnded = Task.Run(() => { try { input.ReadByte(); } catch (IOException) { } });
                var completed = await Task.WhenAny(exited, parentEnded, stopped.Task).ConfigureAwait(false);
                var cancelled = completed != exited;
                await LinuxChildren.DrainAsync(exited).ConfigureAwait(false);
                await cleanup.WriteAsync(Encoding.ASCII.GetBytes(CleanupAcknowledgement)).ConfigureAwait(false);
                await cleanup.FlushAsync().ConfigureAwait(false);
                return cancelled ? 130 : target.ExitCode;
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
        catch (Exception error)
        {
            if (exited != null)
            {
                try { await LinuxChildren.DrainAsync(exited).ConfigureAwait(false); }
                catch (Exception cleanupError) { Console.Error.WriteLine("CLI descendant cleanup failed: " + cleanupError.Message); }
            }
            Console.Error.WriteLine("CLI Linux launch failed: " + error.Message); return 127;
        }
        finally { target?.Dispose(); }
    }

    private static async Task<CliProcessWorker.Request> ReadRequestAsync(Stream input)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var text = new MemoryStream(); var buffer = new byte[4096];
        while (true)
        {
            var count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0) throw new IOException("The native launcher closed before providing its request.");
            var end = Array.IndexOf(buffer, (byte)'\n', 0, count);
            var length = end < 0 ? count : end;
            if (text.Length + length > Maximum) throw new ArgumentException("Native launch configuration is too large.");
            text.Write(buffer, 0, length);
            if (end < 0) continue;
            if (end != count - 1) throw new ArgumentException("Unexpected data after native launch configuration.");
            return JsonSerializer.Deserialize<CliProcessWorker.Request>(text.ToArray()) ?? throw new ArgumentException("Native launch configuration is missing.");
        }
    }

    private static class LinuxChildren
    {
        // x86-64 Linux syscall table; the CLI publishes linux-x64 only.
        private const int PidfdOpen = 434, PidfdSendSignal = 424;
        [DllImport("libc", SetLastError = true)] private static extern int prctl(int option, nuint a2, nuint a3, nuint a4, nuint a5);
        [DllImport("libc", SetLastError = true)] private static extern nint syscall(nint number, nint a1, nint a2, nint a3, nint a4);
        [DllImport("libc", SetLastError = true)] private static extern int close(int descriptor);
        [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);

        internal static void Initialize()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("CLI native process ownership requires Linux x64.");
            // Fail before launching user code if this kernel lacks PID handles.
            int handle;
            try { handle = Open(Environment.ProcessId); }
            catch (Win32Exception error) when (error.NativeErrorCode is 38 or 22)
            { throw new PlatformNotSupportedException("CLI native process ownership requires Linux x64 with kernel PID handles (Linux 5.3 or newer).", error); }
            try { if (syscall(PidfdSendSignal, handle, 0, 0, 0) != 0) throw NativeError(); }
            finally { close(handle); }
            // Orphaned descendants, including double-forked/setsid children,
            // become children of this dedicated broker, never of the main CLI.
            // https://man7.org/linux/man-pages/man2/PR_SET_CHILD_SUBREAPER.2const.html
            if (prctl(36, 1, 0, 0, 0) != 0) throw NativeError();
        }

        internal static async Task DrainAsync(Task rootExited)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                foreach (var child in Children()) Kill(child);
                // Process owns its root's wait status. Reap adopted children only
                // after .NET has finished observing that root's exit code.
                if (rootExited.IsCompleted)
                {
                    await rootExited.ConfigureAwait(false);
                    int waited;
                    do { waited = waitpid(-1, out _, 1); } while (waited > 0);
                    if (waited < 0 && Marshal.GetLastPInvokeError() == 4) continue; // EINTR
                    if (waited < 0 && Marshal.GetLastPInvokeError() != 10) throw NativeError(); // ECHILD
                    if (waited < 0 && Children().Count == 0) return;
                }
                if (watch.Elapsed > TimeSpan.FromSeconds(3)) throw new IOException("Owned Linux descendants did not finish within the cleanup deadline.");
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        private static HashSet<int> Children()
        {
            var children = new HashSet<int>();
            // Process.Start can run on any managed thread. Read every task's
            // child list, rather than only the thread-group leader's list.
            foreach (var thread in Directory.EnumerateDirectories("/proc/self/task"))
            {
                string text;
                try { text = File.ReadAllText(Path.Combine(thread, "children")); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                foreach (var value in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(value.Trim(), out var pid) && pid > 1) children.Add(pid);
            }
            return children;
        }

        private static void Kill(int pid)
        {
            int handle;
            try { handle = Open(pid); }
            catch (Win32Exception error) when (error.NativeErrorCode == 3) { return; } // ESRCH
            try
            {
                string stat;
                try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || !int.TryParse(fields[1], out var parent) || parent != Environment.ProcessId) return;
                // The handle retains the process identity even if the PID is
                // recycled after this ownership check. Never signal by PID.
                // https://man7.org/linux/man-pages/man2/pidfd_send_signal.2.html
                if (syscall(PidfdSendSignal, handle, 9, 0, 0) != 0 && Marshal.GetLastPInvokeError() != 3) throw NativeError();
            }
            finally { close(handle); }
        }

        private static int Open(int pid)
        {
            var value = syscall(PidfdOpen, pid, 0, 0, 0);
            if (value < 0) throw NativeError();
            return checked((int)value);
        }
        private static Win32Exception NativeError() => new(Marshal.GetLastPInvokeError());
    }
}
