namespace PersonaBot.Android.Proot;

/// <summary>
/// The agent's bash tool on Android: each script runs in its own proot process as fake root,
/// bounded to 150 seconds like the QEMU serial shell, with the same "Exit code: n" ending.
/// </summary>
public sealed class ProotShell : IGuestShell
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromSeconds(150);
    private readonly ProotHost _host;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProotShell(ProotHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<string> ExecuteAsync(string script, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (System.Text.Encoding.UTF8.GetByteCount(script) > 128000)
        {
            throw new ArgumentException("Guest script exceeds the transfer limit; write smaller chunks.");
        }

        await _gate.WaitAsync(token);
        try
        {
            var (code, output) = await _host.RunAsync(script, CommandLimit, token);
            return output.TrimEnd('\n') + "\nExit code: " + code;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Waits for the running command, if any, to finish.</summary>
    public async Task SynchronizeAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        _gate.Release();
    }
}
