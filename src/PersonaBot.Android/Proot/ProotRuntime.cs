using System.Diagnostics;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot.Android.Proot;

/// <summary>
/// PersonaBot's Android guest: Debian under proot with an Xvfb desktop. Three guest processes run for
/// the session — the desktop itself, a shell for input and a shell for screenshots — and each bash
/// tool call gets its own process. There is no RAM checkpoint; on reopen the desktop starts afresh.
/// </summary>
public sealed class ProotRuntime : IGuestRuntime
{
    private readonly ProotHost _host;
    private readonly Func<IReadOnlyList<string>> _dnsServers;
    private readonly RootfsInstaller _installer;
    private Process? _desktop;
    private ProotControl? _input;
    private ProotControl? _capture;
    private ProotControl? _ocr;

    public ProotRuntime(ProotHost host, RootfsInstaller installer, Func<IReadOnlyList<string>> dnsServers, int memoryMb)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _installer = installer ?? throw new ArgumentNullException(nameof(installer));
        _dnsServers = dnsServers ?? throw new ArgumentNullException(nameof(dnsServers));
        Shell = new ProotShell(host);
        MemoryMb = memoryMb;
    }

    public string Description => "Debian under proot on Android";

    public bool Restored => false;

    public ScreenRect ScreenBounds { get; } = new(0, 0, 1280, 800);

    public IGuestShell Shell { get; }

    public ITextRecognizer? TextRecognizer => _ocr == null ? null : new TesseractRecognizer(_host, _ocr);

    public bool SupportsCheckpoints => false;

    public int CpuCount => Environment.ProcessorCount;

    public int MemoryMb { get; }

    public event Action? DisplayReady;

    public async Task StartAsync(Settings settings, CancellationToken token, SessionState? resume = null)
    {
        PersonaBotLog.Info("ProotRuntime.StartAsync enter");
        if (!_host.IsInstalled)
        {
            throw new InvalidOperationException(Loc.Text("The Linux desktop is not installed yet."));
        }
        _installer.WriteResolver(_dnsServers());
        _input = new ProotControl(_host, "input");
        _capture = new ProotControl(_host, "capture");
        _ocr = new ProotControl(_host, "ocr");

        _desktop = Process.Start(_host.StartInfo("/bin/sh", GuestNames.StateFolder + "/desktop.sh")) ?? throw new IOException(Loc.Text("proot could not start the desktop."));
        _desktop.StandardInput.Close();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            while (await _desktop.StandardOutput.ReadLineAsync() is { } line)
            {
                PersonaBotLog.Info("desktop: " + line);
                if (line.Contains("PERSONABOT_DESKTOP_READY", StringComparison.Ordinal))
                {
                    ready.TrySetResult();
                }
                if (line.Contains("PERSONABOT_DESKTOP_FAILED", StringComparison.Ordinal))
                {
                    ready.TrySetException(new IOException(Loc.Format("The Linux desktop could not start: {0}", line)));
                }
            }
            ready.TrySetException(new IOException(Loc.Text("The Linux desktop stopped while starting.")));
        }, CancellationToken.None);
        _ = Task.Run(async () =>
        {
            while (await _desktop.StandardError.ReadLineAsync() is { } line)
            {
                PersonaBotLog.Warn("desktop: " + line);
            }
        }, CancellationToken.None);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        await ready.Task.WaitAsync(limit.Token);
        DisplayReady?.Invoke();
        PersonaBotLog.Info("ProotRuntime.StartAsync exit: desktop ready");
    }

    public async Task<byte[]> CaptureAsync(CancellationToken token)
    {
        var capture = _capture ?? throw new InvalidOperationException(Loc.Text("The desktop has not started."));
        var name = "/tmp/personabot-frame-" + Guid.NewGuid().ToString("N") + ".png";
        var (code, output) = await capture.RunAsync("xwd -root -silent -display :0 | convert xwd:- png:" + name, TimeSpan.FromSeconds(20), token);
        var path = _host.HostPath(name);
        try
        {
            if (code != 0 || !File.Exists(path))
            {
                throw new IOException(Loc.Format("The guest screenshot failed: {0}", output));
            }
            return await File.ReadAllBytesAsync(path, token);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public IGuestInput CreateInput() => new XdotoolInput(_input ?? throw new InvalidOperationException(Loc.Text("The desktop has not started.")));

    public Task SuspendAsync(string tag, CancellationToken token) =>
        throw new NotSupportedException(Loc.Text("proot has no RAM checkpoint; PersonaBot on Android saves the chat and restarts the desktop."));

    public Task ResumeAsync() => Task.CompletedTask;

    public Task DeleteCheckpointAsync(string tag) => Task.CompletedTask;

    public Task<IReadOnlyList<GuestCheckpoint>> ListCheckpointsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<GuestCheckpoint>>([]);

    public Task RestoreCheckpointAsync(string tag, CancellationToken token) =>
        throw new NotSupportedException(Loc.Text("proot has no RAM checkpoint; there are no desktop snapshots on Android."));

    public ValueTask DisposeAsync()
    {
        PersonaBotLog.Info("ProotRuntime.DisposeAsync enter");
        _input?.Dispose();
        _capture?.Dispose();
        _ocr?.Dispose();
        if (_desktop is { HasExited: false })
        {
            try
            {
                // proot --kill-on-exit takes Xvfb, IceWM and Firefox with it.
                _desktop.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                PersonaBotLog.Warn("ProotRuntime.DisposeAsync: " + ex.Message);
            }
        }
        _desktop?.Dispose();
        PersonaBotLog.Info("ProotRuntime.DisposeAsync exit");
        return ValueTask.CompletedTask;
    }
}
