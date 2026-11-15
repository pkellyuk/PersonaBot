using System.Net.Sockets;
using System.Text;

namespace PersonaBot;

/// <summary>Shell commands go exclusively to the VM's second emulated serial port.</summary>
public sealed class GuestShell : IGuestShell, IAsyncDisposable
{
    private TcpClient _socket = new();
    private readonly SemaphoreSlim _gate = new(1);
    private StreamReader? _reader;
    private StreamWriter? _writer;
    public async Task ConnectAsync(int port, CancellationToken token)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Use a valid loopback port.");
        System.Diagnostics.Trace.WriteLine($"GuestShell.ConnectAsync enter: port={port}, reconnect={_reader != null}");
        await _gate.WaitAsync(token);
        try
        {
            // A QEMU started again (after the guest rebooted under WHPX) needs a new connection.
            if (_reader != null)
            {
                _socket.Dispose();
                _socket = new TcpClient();
            }
            await _socket.ConnectAsync("127.0.0.1", port, token);
            _reader = new StreamReader(_socket.GetStream(), Encoding.UTF8, false, leaveOpen: true);
            _writer = new StreamWriter(_socket.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        }
        finally { _gate.Release(); }
        await _writer.WriteLineAsync("stty -echo; export PS1=''\n".AsMemory(), token);
        await ExecuteAsync("echo PERSONABOT_GUEST_READY", token);
    }
    public async Task<string> ExecuteAsync(string script, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var id = Guid.NewGuid().ToString("N");
            var bytes = Encoding.UTF8.GetBytes("export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin LANG=C LC_ALL=C\nunset http_proxy https_proxy HTTP_PROXY HTTPS_PROXY\n" + script.Replace("\r\n", "\n") + "\n");
            if (bytes.Length > 128000) throw new ArgumentException("Guest script exceeds the transfer limit; write smaller chunks.");
            async Task TransferLine(string command)
            {
                var ack = "ACK_" + Guid.NewGuid().ToString("N");
                await _writer!.WriteLineAsync((command + "; printf '\\n" + ack + "\\n'").AsMemory(), timeout.Token);
                while (true)
                {
                    var response = await _reader!.ReadLineAsync(timeout.Token) ?? throw new IOException("Guest disconnected during transfer.");
                    if (response.Trim() == ack) break;
                }
            }
            await TransferLine($": > /tmp/personabot-{id}.sh");
            foreach (var chunk in bytes.Chunk(128))
            {
                await TransferLine($"printf '%b' '{Octal(chunk)}' >> /tmp/personabot-{id}.sh");
            }
            var line = $"printf '\\nSTART_{id}\\n'; timeout -s KILL 150 sh /tmp/personabot-{id}.sh 2>&1; r=$?; printf '\\nEND_{id}:%s\\n' \"$r\"; rm -f /tmp/personabot-{id}.sh";
            await _writer!.WriteLineAsync(line.AsMemory(), timeout.Token);
            var result = new StringBuilder();
            var started = false;
            while (true)
            {
                var output = await _reader!.ReadLineAsync(timeout.Token) ?? throw new IOException("Guest serial shell disconnected.");
                if (output.Trim() == "START_" + id) { started = true; continue; }
                if (!started) continue;
                if (output.StartsWith("END_" + id + ":")) return result + "\nExit code: " + output.Split(':').Last();
                if (result.Length < 64000) result.AppendLine(output);
            }
        }
        catch (OperationCanceledException)
        {
            if (_writer != null)
            {
                try { await _writer.WriteAsync("\u0003"); await _writer.FlushAsync(); } catch (IOException) { }
            }
            throw;
        }
        finally { _gate.Release(); }
    }
    public async Task SynchronizeAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var marker = "PERSONABOT_SYNC_" + Guid.NewGuid().ToString("N");
            // Confirm the serial shell has handled a cancelled foreground command before
            // checkpointing. The acknowledgement must come from the shell, not just QMP.
            await _writer!.WriteAsync("\u0003\n".AsMemory(), timeout.Token);
            await _writer.WriteLineAsync(("printf '\\n" + marker + "\\n'").AsMemory(), timeout.Token);
            while (true)
            {
                var line = await _reader!.ReadLineAsync(timeout.Token) ?? throw new IOException("Guest disconnected while preparing its checkpoint.");
                if (line.Trim() == marker) return;
            }
        }
        finally { _gate.Release(); }
    }
    public ValueTask DisposeAsync() { _socket.Dispose(); return ValueTask.CompletedTask; }
    public static string Quote(string text) => GuestShellText.Quote(text);
    public static string Octal(byte[] bytes) => GuestShellText.Octal(bytes);
}
