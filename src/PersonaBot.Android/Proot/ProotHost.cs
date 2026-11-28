using System.Diagnostics;

namespace PersonaBot.Android.Proot;

/// <summary>
/// Where the Linux userland lives and how a process is started inside it. Every guest process
/// goes through <see cref="StartInfo"/>, so the binds below are the whole of what the guest can
/// see of the device: its own rootfs, /dev, /proc and /sys. Shared storage (/sdcard, /storage)
/// and the rest of the app's files are never bound (ANDROID.md §5 Phase 3).
/// </summary>
public sealed class ProotHost
{
    /// <summary>Environment every guest process starts with (proot runs them under env -i).</summary>
    public static readonly IReadOnlyList<string> GuestEnvironment =
    [
        "HOME=/root", "USER=root", "LOGNAME=root", "TERM=xterm", "LANG=C.UTF-8", "DISPLAY=:0",
        "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        // Firefox's own seccomp/namespace sandbox cannot start under proot (ptrace) and its
        // content processes die with SIGSEGV; the Android app sandbox and proot stay the boundary.
        "MOZ_DISABLE_CONTENT_SANDBOX=1", "MOZ_DISABLE_GMP_SANDBOX=1", "MOZ_DISABLE_RDD_SANDBOX=1",
        "MOZ_DISABLE_SOCKET_PROCESS_SANDBOX=1", "MOZ_DISABLE_UTILITY_SANDBOX=1", "MOZ_FAKE_NO_SANDBOX=1"
    ];

    public ProotHost(string nativeLibraryDirectory, string filesDirectory, string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(nativeLibraryDirectory))
        {
            throw new ArgumentException("The native library directory is required.", nameof(nativeLibraryDirectory));
        }
        if (string.IsNullOrWhiteSpace(filesDirectory))
        {
            throw new ArgumentException("The files directory is required.", nameof(filesDirectory));
        }
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("The cache directory is required.", nameof(cacheDirectory));
        }

        NativeDirectory = nativeLibraryDirectory;
        LinuxDirectory = Path.Combine(filesDirectory, "linux");
        RootfsDirectory = Path.Combine(LinuxDirectory, "rootfs");
        ProotTempDirectory = Path.Combine(cacheDirectory, "proot-tmp");
    }

    public string NativeDirectory { get; }

    public string LinuxDirectory { get; }

    public string RootfsDirectory { get; }

    public string ProotTempDirectory { get; }

    /// <summary>Written by the installer once packages and scripts are in place.</summary>
    public string ReadyMarker => Path.Combine(LinuxDirectory, "ready-v1");

    public bool IsInstalled => File.Exists(ReadyMarker) && Directory.Exists(Path.Combine(RootfsDirectory, "usr"));

    /// <summary>A path inside the guest ("/tmp/x.png") as a path the app can open.</summary>
    public string HostPath(string guestPath)
    {
        if (string.IsNullOrEmpty(guestPath) || guestPath[0] != '/' || guestPath.Contains(".."))
        {
            throw new ArgumentException("Use an absolute guest path without '..'.", nameof(guestPath));
        }
        return RootfsDirectory + guestPath;
    }

    /// <summary>proot's command line up to the guest program, with the binds that define the boundary.</summary>
    public IReadOnlyList<string> Arguments()
    {
        var tmp = Path.Combine(RootfsDirectory, "tmp");
        return
        [
            "--kill-on-exit", "--link2symlink", "-0",
            "-r", RootfsDirectory,
            "-b", "/dev", "-b", "/proc", "-b", "/sys",
            "-b", tmp + ":/dev/shm",
            "-w", "/root",
            "/usr/bin/env", "-i", .. GuestEnvironment
        ];
    }

    /// <summary>A process running <paramref name="program"/> inside the guest, with redirected streams.</summary>
    public ProcessStartInfo StartInfo(params string[] program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Length == 0)
        {
            throw new ArgumentException("A guest program is required.", nameof(program));
        }

        Directory.CreateDirectory(ProotTempDirectory);
        Directory.CreateDirectory(Path.Combine(RootfsDirectory, "tmp"));
        var info = new ProcessStartInfo(Path.Combine(NativeDirectory, "libproot.so"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = LinuxDirectory
        };
        foreach (var argument in Arguments())
        {
            info.ArgumentList.Add(argument);
        }
        foreach (var argument in program)
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment["LD_LIBRARY_PATH"] = NativeDirectory;
        info.Environment["PROOT_LOADER"] = Path.Combine(NativeDirectory, "libproot-loader.so");
        info.Environment["PROOT_TMP_DIR"] = ProotTempDirectory;
        return info;
    }

    /// <summary>Runs one script to completion with a time limit; output capped at 64 KB.</summary>
    public async Task<(int ExitCode, string Output)> RunAsync(string script, TimeSpan timeout, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(script);
        PersonaBotLog.Info($"ProotHost.RunAsync enter: {script.Length} chars, timeout={timeout.TotalSeconds:0}s");
        using var process = Process.Start(StartInfo("/bin/sh", "-c", script)) ?? throw new IOException(Loc.Text("proot could not start."));
        process.StandardInput.Close();
        var output = new System.Text.StringBuilder();
        var sync = new object();
        async Task Pump(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (sync)
                {
                    // Keep the most recent 64 KB: a command's result and errors come at the end.
                    output.AppendLine(line);
                    if (output.Length > 64000)
                    {
                        output.Remove(0, output.Length - 48000);
                    }
                }
            }
        }
        var pumps = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                PersonaBotLog.Warn("ProotHost.RunAsync: kill failed: " + ex.Message);
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await pumps;
            if (token.IsCancellationRequested)
            {
                PersonaBotLog.Info("ProotHost.RunAsync exit: cancelled");
                throw;
            }
            PersonaBotLog.Info($"ProotHost.RunAsync exit: killed after {timeout.TotalSeconds:0}s");
            return (137, output + $"\n(Stopped after {timeout.TotalSeconds:0} seconds.)");
        }
        await pumps;
        PersonaBotLog.Info($"ProotHost.RunAsync exit: code={process.ExitCode}, {output.Length} chars");
        return (process.ExitCode, output.ToString());
    }
}
