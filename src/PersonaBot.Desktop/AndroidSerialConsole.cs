using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace PersonaBot;

/// <summary>
/// The x86-64 Android guest's serial console, used once per boot. Nothing in that image brings its network card up
/// (PersonaBot has no Cuttlefish host services), and its sensor service waits for a host simulator that isn't
/// there, which stops Android finishing its boot. A userdebug image runs a shell on the console, so the fix is
/// typed there as root: an empty sensor list, and the address QEMU's user network expects. The debug shell
/// (<see cref="AndroidAdbShell"/>) works from then on. A guest that reboots itself loses this until its tab restarts.
/// </summary>
internal sealed partial class AndroidSerialConsole(int port) : IAsyncDisposable
{
    /// <summary>One line for the console shell; safe to run more than once. Prints PB_SETUP_0_OK when everything worked.</summary>
    internal const string Setup =
        "su 0 sh -c 'if [ ! -e /dev/pb-setup ]; then : > /dev/pb-empty && chmod 644 /dev/pb-empty && " +
        "mount --bind /dev/pb-empty /vendor/etc/sensors/hals.conf && : > /dev/pb-setup || exit 1; " +
        "if [ \"$(getprop init.svc.vendor.sensors-hal-multihal)\" = running ]; then stop vendor.sensors-hal-multihal; start vendor.sensors-hal-multihal; fi; fi; " +
        "ip addr add 10.0.2.15/24 dev eth0 2>/dev/null; ip link set eth0 up'; echo PB_SETUP_$?_OK";

    private TcpClient? _client;
    private bool _done;

    [GeneratedRegex(@"PB_SETUP_(\d+)_OK")]
    private static partial Regex Result();

    /// <summary>True when the console's reply reports that the setup line succeeded (the echoed command itself never matches).</summary>
    internal static bool Succeeded(string output) => Result().Matches(output).Any(match => match.Groups[1].Value == "0");

    /// <summary>
    /// Types the setup line and listens briefly for its result. False while the shell isn't up yet or the network
    /// card hasn't appeared; call again. The connection closes once it has worked, so the console never fills up.
    /// </summary>
    public async Task<bool> TrySetupAsync(CancellationToken token)
    {
        if (_done) return true;
        try
        {
            if (_client == null)
            {
                _client = new TcpClient();
                await _client.ConnectAsync("127.0.0.1", port, token);
            }
            var stream = _client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("\n" + Setup + "\n"), token);
            using var listen = CancellationTokenSource.CreateLinkedTokenSource(token);
            listen.CancelAfter(TimeSpan.FromSeconds(3));
            var output = new StringBuilder();
            var buffer = new byte[8192];
            try
            {
                while (!Succeeded(output.ToString()))
                {
                    var read = await stream.ReadAsync(buffer, listen.Token);
                    if (read == 0) throw new IOException(Loc.Text("Android's console closed."));
                    output.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    if (output.Length > 65536) output.Remove(0, output.Length - 4096);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            _done = true;
            _client.Dispose();
            _client = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            // QEMU isn't listening yet, or it went away: the caller's own checks report a stopped QEMU.
            _client?.Dispose();
            _client = null;
            return false;
        }
    }

    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        return ValueTask.CompletedTask;
    }
}
