using Android.Content;
using Android.OS;

namespace PersonaBot.AndroidProbe;

/// <summary>
/// The probe's actions, chosen by intent extras (see README.md):
///   env      device, SDK, ABI and native-library facts
///   exec     can proot run from the native library dir, and is exec from app data refused?
///   extract  unpack files/&lt;archive&gt; (gzip tar) into files/rootfs
///   sh       run files/scripts/&lt;script&gt; with the device's /system/bin/sh, as this app
///   proot    run files/scripts/&lt;script&gt; inside files/rootfs under proot, as fake root
/// Every run logs to logcat and to files/out/&lt;run&gt;.log, and ends with a PROBE_DONE line.
/// </summary>
public sealed class ProbeCommands
{
    private readonly Context _context;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProbeCommands(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    private string NativeDir => _context.ApplicationInfo?.NativeLibraryDir ?? throw new InvalidOperationException("No native library directory.");
    private string FilesDir => _context.FilesDir?.AbsolutePath ?? throw new InvalidOperationException("No files directory.");
    private string CacheDir => _context.CacheDir?.AbsolutePath ?? throw new InvalidOperationException("No cache directory.");
    private string RootfsDir => Path.Combine(FilesDir, "rootfs");
    private string ScriptsDir => Path.Combine(FilesDir, "scripts");

    public async Task RunAsync(Intent? intent)
    {
        var action = intent?.GetStringExtra("action");
        if (string.IsNullOrWhiteSpace(action))
        {
            ProbeLog.Info("ProbeCommands.RunAsync: no action extra; nothing to do.");
            return;
        }

        var run = intent!.GetStringExtra("run");
        if (string.IsNullOrWhiteSpace(run))
        {
            run = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + "-" + action;
        }
        var timeout = TimeSpan.FromSeconds(Math.Clamp(intent.GetIntExtra("timeout", 1800), 1, 6 * 3600));

        await _gate.WaitAsync();
        var exitCode = -1;
        try
        {
            ProbeLog.Open(Path.Combine(FilesDir, "out", run + ".log"));
            ProbeLog.Info($"ProbeCommands.RunAsync enter: run={run} action={action} timeout={timeout.TotalSeconds:0}s");
            exitCode = action switch
            {
                "env" => Environment(),
                "exec" => await ExecAsync(),
                "extract" => Extract(intent.GetStringExtra("archive") ?? "rootfs.tar.gz"),
                "sh" => await ShellAsync(intent.GetStringExtra("script"), timeout),
                "proot" => await ProotAsync(intent.GetStringExtra("script"), timeout),
                _ => Unknown(action)
            };
        }
        catch (Exception ex)
        {
            ProbeLog.Error($"ProbeCommands.RunAsync failed: {ex}");
            exitCode = -3;
        }
        finally
        {
            ProbeLog.Info($"PROBE_DONE run={run} action={action} exit={exitCode}");
            ProbeLog.Close();
            _gate.Release();
        }
    }

    private static int Unknown(string action)
    {
        ProbeLog.Error("Unknown action: " + action);
        return -4;
    }

    private int Environment()
    {
        ProbeLog.Info("Environment enter");
        ProbeLog.Info($"device={Build.Manufacturer} {Build.Model} android={Build.VERSION.Release} sdk={(int)Build.VERSION.SdkInt}");
        ProbeLog.Info($"targetSdk={(int)(_context.ApplicationInfo?.TargetSdkVersion ?? 0)} abis={string.Join(',', Build.SupportedAbis ?? [])}");
        ProbeLog.Info($"processors={System.Environment.ProcessorCount} nativeDir={NativeDir}");
        ProbeLog.Info($"filesDir={FilesDir} cacheDir={CacheDir}");
        var stat = new StatFs(FilesDir);
        ProbeLog.Info($"freeBytes={stat.AvailableBytes} totalBytes={stat.TotalBytes}");
        if (_context.GetSystemService(Context.ActivityService) is Android.App.ActivityManager activity)
        {
            var memory = new Android.App.ActivityManager.MemoryInfo();
            activity.GetMemoryInfo(memory);
            ProbeLog.Info($"memTotal={memory.TotalMem} memAvail={memory.AvailMem} lowMemory={memory.LowMemory} memoryClass={activity.MemoryClass} largeMemoryClass={activity.LargeMemoryClass}");
        }
        // Only the probe's own binaries; the .NET runtime's lib_*.dll.so files are noise here.
        foreach (var file in Directory.EnumerateFiles(NativeDir).Where(f => !Path.GetFileName(f).StartsWith("lib_", StringComparison.Ordinal)))
        {
            var info = new FileInfo(file);
            ProbeLog.Info($"  native {info.Name} {info.Length} bytes mode={File.GetUnixFileMode(file)}");
        }
        ProbeLog.Info("Environment exit");
        return 0;
    }

    private Dictionary<string, string> ProotEnvironment()
    {
        var tmp = Path.Combine(CacheDir, "proot-tmp");
        Directory.CreateDirectory(tmp);
        return new Dictionary<string, string>
        {
            ["LD_LIBRARY_PATH"] = NativeDir,
            ["PROOT_LOADER"] = Path.Combine(NativeDir, "libproot-loader.so"),
            ["PROOT_TMP_DIR"] = tmp
        };
    }

    private async Task<int> ExecAsync()
    {
        ProbeLog.Info("ExecAsync enter");
        var proot = Path.Combine(NativeDir, "libproot.so");

        ProbeLog.Info("-- 1. proot --version from the native library directory");
        var version = await ProcessRunner.RunAsync(proot, ["--version"], ProotEnvironment(), FilesDir, TimeSpan.FromSeconds(30));

        ProbeLog.Info("-- 2. app identity and SELinux context");
        await ProcessRunner.RunAsync("/system/bin/sh", ["-c", "id; uname -a; cat /proc/self/attr/current; echo; getprop ro.build.version.sdk"], new Dictionary<string, string>(), FilesDir, TimeSpan.FromSeconds(30));

        ProbeLog.Info("-- 3. exec of a copy in the app data directory (expected to be refused when targetSdk >= 29)");
        var copy = Path.Combine(FilesDir, "exec-test");
        File.Copy(proot, copy, overwrite: true);
        File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var dataExec = await ProcessRunner.RunAsync(copy, ["--version"], ProotEnvironment(), FilesDir, TimeSpan.FromSeconds(30));
        ProbeLog.Info($"RESULT exec-from-data exit={dataExec.ExitCode}");

        ProbeLog.Info($"RESULT proot-version exit={version.ExitCode}");
        ProbeLog.Info("ExecAsync exit");
        return version.ExitCode;
    }

    private int Extract(string archive)
    {
        if (string.IsNullOrWhiteSpace(archive) || archive.Contains('/') || archive.Contains(".."))
        {
            ProbeLog.Error("Extract: archive must be a plain file name inside files/.");
            return -5;
        }
        ProbeLog.Info("Extract enter: " + archive);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var summary = RootfsExtractor.Extract(Path.Combine(FilesDir, archive), RootfsDir);
        ProbeLog.Info($"RESULT extract seconds={watch.Elapsed.TotalSeconds:0.0} {summary}");
        ProbeLog.Info("Extract exit");
        return summary.Skipped > 0 && summary.Files == 0 ? 1 : 0;
    }

    private string? ScriptPath(string? script)
    {
        if (string.IsNullOrWhiteSpace(script) || script.Contains('/') || script.Contains(".."))
        {
            ProbeLog.Error("A script extra naming a file in files/scripts is required.");
            return null;
        }
        var path = Path.Combine(ScriptsDir, script);
        if (!File.Exists(path))
        {
            ProbeLog.Error("Script not found: " + path);
            return null;
        }
        return path;
    }

    private async Task<int> ShellAsync(string? script, TimeSpan timeout)
    {
        ProbeLog.Info("ShellAsync enter: " + script);
        var path = ScriptPath(script);
        if (path == null)
        {
            return -5;
        }
        var env = ProotEnvironment();
        env["PERSONABOT_FILES"] = FilesDir;
        env["PERSONABOT_NATIVE"] = NativeDir;
        var outcome = await ProcessRunner.RunAsync("/system/bin/sh", [path], env, FilesDir, timeout);
        ProbeLog.Info("ShellAsync exit");
        return outcome.ExitCode;
    }

    private async Task<int> ProotAsync(string? script, TimeSpan timeout)
    {
        ProbeLog.Info("ProotAsync enter: " + script);
        var path = ScriptPath(script);
        if (path == null)
        {
            return -5;
        }
        if (!Directory.Exists(Path.Combine(RootfsDir, "usr")))
        {
            ProbeLog.Error("No rootfs yet; run the extract action first.");
            return -6;
        }

        Directory.CreateDirectory(Path.Combine(RootfsDir, "tmp"));
        // Only the rootfs, the kernel interfaces and the scripts folder are visible inside.
        // Nothing from shared storage (/sdcard, /storage) or the rest of the app's files is bound.
        string[] arguments =
        [
            "--kill-on-exit", "--link2symlink", "-0",
            "-r", RootfsDir,
            "-b", "/dev", "-b", "/proc", "-b", "/sys",
            "-b", Path.Combine(RootfsDir, "tmp") + ":/dev/shm",
            "-b", ScriptsDir + ":/personabot-scripts",
            "-w", "/root",
            "/usr/bin/env", "-i",
            "HOME=/root", "USER=root", "TERM=xterm", "LANG=C.UTF-8",
            "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            "/bin/sh", "/personabot-scripts/" + Path.GetFileName(path)
        ];
        var outcome = await ProcessRunner.RunAsync(Path.Combine(NativeDir, "libproot.so"), arguments, ProotEnvironment(), FilesDir, timeout);
        ProbeLog.Info("ProotAsync exit");
        return outcome.ExitCode;
    }
}
