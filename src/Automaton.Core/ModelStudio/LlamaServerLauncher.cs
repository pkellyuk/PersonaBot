using System.Diagnostics;
using System.Net.NetworkInformation;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Starts and stops one llama-server-shaped process, streaming its output.
///
/// One instance owns one process. Three run side by side inside Automaton - the model
/// server, Whisper, and the Director model - which is why stopping is scoped to the
/// process this launcher started rather than to every process of that name. A
/// name-wide sweep here would kill the user's model server the moment Director voice
/// started.
///
/// A named cross-process lock backs that up: two copies of Automaton, or Automaton and
/// the WinUI Model Studio, must not both start the same service. The second one to try
/// declines instead of racing for the port.
/// </summary>
public sealed class LlamaServerLauncher : IDisposable
{
    private readonly string _instanceName;
    private readonly object _stateLock = new();

    private Process? _process;
    private FileStream? _instanceLock;
    private bool _disposed;

    public LlamaServerLauncher(string instanceName)
    {
        AutomatonDebug.LogInfo($"LlamaServerLauncher: Constructor entry - instance='{instanceName}'");

        _instanceName = string.IsNullOrWhiteSpace(instanceName) ? "server" : instanceName;

        AutomatonDebug.LogInfo($"LlamaServerLauncher: Constructor exit - instance='{_instanceName}'");
    }

    /// <summary>Each line of stdout and stderr, as it arrives. Raised off the UI thread.</summary>
    public event Action<string>? OutputReceived;

    /// <summary>Raised once when the process exits, with its exit code.</summary>
    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                try
                {
                    return _process is not null && !_process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    // The process was never started, or has already been cleaned up.
                    return false;
                }
            }
        }
    }

    /// <summary>
    /// Starts the process. Returns false when it declined to start for an expected
    /// reason - the port is already serving, or another instance owns this service -
    /// and throws only when the start itself failed. <paramref name="environment"/> sets
    /// variables for the child only (a Python server's CUDA_VISIBLE_DEVICES, for one).
    /// </summary>
    public bool Start(
        string exePath,
        IReadOnlyList<string> args,
        string workingDir,
        string cudaBin,
        int? exclusivePort = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        AutomatonDebug.LogInfo($"LlamaServerLauncher.Start: Entry - instance='{_instanceName}', exe='{exePath}'");

        if (string.IsNullOrWhiteSpace(exePath))
        {
            AutomatonDebug.LogError("LlamaServerLauncher.Start: exePath is null or empty");
            throw new ArgumentException("An executable path is required.", nameof(exePath));
        }

        if (args == null)
        {
            AutomatonDebug.LogError("LlamaServerLauncher.Start: args is null");
            throw new ArgumentNullException(nameof(args));
        }

        // Restarting means replacing this launcher's own process, and nothing else.
        Stop();

        if (!TryAcquireInstanceLock())
        {
            AutomatonDebug.LogWarning($"LlamaServerLauncher.Start: Exit - another process owns '{_instanceName}'");
            return false;
        }

        if (exclusivePort.HasValue && IsPortInUse(exclusivePort.Value))
        {
            AutomatonDebug.LogWarning($"LlamaServerLauncher.Start: Exit - port {exclusivePort.Value} is already listening");
            ReleaseInstanceLock();
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = string.IsNullOrEmpty(workingDir)
                ? Path.GetDirectoryName(exePath) ?? string.Empty
                : workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        // llama-server loads its CUDA DLLs from PATH, and the CUDA bin directory is not on
        // it for a GUI-launched process the way it is in a developer shell.
        if (!string.IsNullOrEmpty(cudaBin) && Directory.Exists(cudaBin))
        {
            var existing = startInfo.Environment.TryGetValue("PATH", out var path)
                ? path ?? string.Empty
                : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

            startInfo.Environment["PATH"] = cudaBin + Path.PathSeparator + existing;
            AutomatonDebug.Log($"LlamaServerLauncher.Start: prepended CUDA bin '{cudaBin}' to PATH");
        }

        if (environment != null)
        {
            foreach (var (name, value) in environment)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                startInfo.Environment[name] = value;
                AutomatonDebug.Log($"LlamaServerLauncher.Start: set {name}={value}");
            }
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += OnOutputData;
        process.ErrorDataReceived += OnOutputData;
        process.Exited += OnProcessExited;

        try
        {
            lock (_stateLock)
            {
                _process = process;
            }

            process.Start();

            // Tied to this process's life, so a hard kill of the app - Task Manager, a crash -
            // takes the server with it rather than leaving it holding its port and its VRAM.
            ChildProcessJob.Shared.TryAssign(process);

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            AutomatonDebug.LogInfo($"LlamaServerLauncher.Start: Exit - started pid {process.Id}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"LlamaServerLauncher.Start: {ex.GetType().Name}: {ex.Message}");

            lock (_stateLock)
            {
                _process = null;
            }

            ReleaseInstanceLock();
            throw;
        }
    }

    /// <summary>
    /// Stops this launcher's process and its children. Idempotent.
    ///
    /// The whole tree, because llama-server spawns workers that keep the port bound after
    /// the parent has gone, which would make the next start decline as "already listening".
    /// </summary>
    public void Stop()
    {
        Process? process;
        lock (_stateLock)
        {
            process = _process;
        }

        if (process == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"LlamaServerLauncher.Stop: Entry - instance='{_instanceName}'");

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                AutomatonDebug.LogInfo($"LlamaServerLauncher.Stop: stopped '{_instanceName}'");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"LlamaServerLauncher.Stop: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_stateLock)
            {
                _process = null;
            }

            ReleaseInstanceLock();
        }

        AutomatonDebug.LogInfo("LlamaServerLauncher.Stop: Exit");
    }

    private void OnOutputData(object sender, DataReceivedEventArgs e)
    {
        if (e?.Data == null)
        {
            return;
        }

        try
        {
            OutputReceived?.Invoke(e.Data);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"LlamaServerLauncher.OnOutputData: handler threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var code = -1;
        try
        {
            code = _process?.ExitCode ?? -1;
        }
        catch (InvalidOperationException)
        {
            code = -1;
        }

        AutomatonDebug.LogInfo($"LlamaServerLauncher: '{_instanceName}' exited with code {code}");
        ReleaseInstanceLock();

        try
        {
            Exited?.Invoke(code);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"LlamaServerLauncher.OnProcessExited: handler threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Takes an exclusive file lock naming this service. Held open for the process's
    /// lifetime; the OS releases it if Automaton dies, which is what makes it safe.
    /// </summary>
    private bool TryAcquireInstanceLock()
    {
        try
        {
            var lockDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Automaton",
                "ModelStudio",
                "process-locks");

            Directory.CreateDirectory(lockDir);

            var safeName = new string(_instanceName
                .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)
                .ToArray());

            _instanceLock = new FileStream(
                Path.Combine(lockDir, safeName + ".lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            return true;
        }
        catch (IOException)
        {
            // Someone else holds it. That is the answer, not an error.
            _instanceLock = null;
            return false;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"LlamaServerLauncher.TryAcquireInstanceLock: {ex.GetType().Name}: {ex.Message}");
            _instanceLock = null;

            // A lock we could not take for an unexpected reason must not block launching;
            // the port check below is the real safeguard.
            return true;
        }
    }

    private void ReleaseInstanceLock()
    {
        try
        {
            _instanceLock?.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"LlamaServerLauncher.ReleaseInstanceLock: {ex.Message}");
        }
        finally
        {
            _instanceLock = null;
        }
    }

    /// <summary>True when something is already listening on the port.</summary>
    public static bool IsPortInUse(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == port);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"LlamaServerLauncher.IsPortInUse: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
