using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PersonaBot;

/// <summary>A private connection directly to this VM's adbd; no host-wide ADB server or device selector.</summary>
internal sealed class AndroidAdbShell(int port) : IGuestShell
{
    private readonly SemaphoreSlim _gate = new(1);

    public async Task<string> ExecuteAsync(string script, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        await _gate.WaitAsync(token);
        try
        {
            var command = "sh -c " + GuestShellText.Quote(script.Replace("\r\n", "\n")) + "; pb_rc=$?; printf '\\nExit code: %s\\n' \"$pb_rc\"";
            return await ServiceAsync("shell:" + command, token);
        }
        finally { _gate.Release(); }
    }

    internal async Task<string> RootAsync(CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"AndroidAdbShell.RootAsync enter: adbd on port {port}");
        var result = await ServiceAsync("root:", token);
        System.Diagnostics.Trace.WriteLine($"AndroidAdbShell.RootAsync exit: {result.Trim()}");
        return result;
    }

    public async Task SynchronizeAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        _gate.Release();
    }

    private async Task<string> ServiceAsync(string service, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        token = timeout.Token;
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        await using var stream = client.GetStream();
        await WriteAsync(stream, "CNXN", 0x01000001, 1024 * 1024, Encoding.UTF8.GetBytes("host::\0"), token);
        var hello = await ReadAsync(stream, token);
        if (hello.Command == "AUTH")
        {
            System.Diagnostics.Trace.TraceError($"AndroidAdbShell.ServiceAsync: adbd on port {port} asked for ADB authentication; the image isn't the prepared userdebug one");
            throw new IOException("The Android image requires ADB authentication; this runtime needs its prepared userdebug image.");
        }
        if (hello.Command != "CNXN")
        {
            System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ServiceAsync: adbd on port {port} answered '{hello.Command}' instead of CNXN");
            throw new IOException("Android's debug connection did not initialize.");
        }
        const uint local = 1;
        await WriteAsync(stream, "OPEN", local, 0, Encoding.UTF8.GetBytes(service + '\0'), token);
        using var output = new MemoryStream();
        while (true)
        {
            var packet = await ReadAsync(stream, token);
            if (packet.Arg1 != local)
            {
                System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ServiceAsync: {packet.Command} packet for stream {packet.Arg1}, expected {local}");
                throw new IOException("Android sent data for another debug stream.");
            }
            if (packet.Command == "OKAY") continue;
            if (packet.Command == "WRTE")
            {
                if (output.Length + packet.Payload.Length > 16 * 1024 * 1024)
                {
                    System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ServiceAsync: shell output passed 16 MB ({output.Length} bytes so far)");
                    throw new IOException("Android shell output exceeds 16 MB.");
                }
                output.Write(packet.Payload);
                await WriteAsync(stream, "OKAY", local, packet.Arg0, [], token);
            }
            else if (packet.Command == "CLSE")
            {
                await WriteAsync(stream, "CLSE", local, packet.Arg0, [], token);
                return Encoding.UTF8.GetString(output.ToArray()).Replace("\r\n", "\n");
            }
            else
            {
                System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ServiceAsync: unexpected packet '{packet.Command}' from adbd on port {port}");
                throw new IOException("Unexpected Android debug packet: " + packet.Command);
            }
        }
    }

    private sealed record Packet(string Command, uint Arg0, uint Arg1, byte[] Payload);

    private static async Task<Packet> ReadAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[24];
        await stream.ReadExactlyAsync(header, token);
        var command = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20)) != (command ^ uint.MaxValue))
        {
            System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ReadAsync: packet magic doesn't match command 0x{command:X8}");
            throw new IOException("Invalid Android debug packet.");
        }
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (length > 1024 * 1024)
        {
            System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ReadAsync: packet payload of {length} bytes is too large");
            throw new IOException("Android debug packet is too large.");
        }
        var payload = new byte[(int)length];
        await stream.ReadExactlyAsync(payload, token);
        var checksum = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        if (checksum != 0 && checksum != Sum(payload))
        {
            System.Diagnostics.Trace.TraceWarning($"AndroidAdbShell.ReadAsync: checksum mismatch on a {length}-byte payload");
            throw new IOException("Android debug packet checksum mismatch.");
        }
        return new(Encoding.ASCII.GetString(header, 0, 4), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)), payload);
    }

    private static uint Sum(byte[] payload)
    {
        uint sum = 0;
        foreach (var value in payload) sum += value;
        return sum;
    }

    private static async Task WriteAsync(NetworkStream stream, string command, uint arg0, uint arg1, byte[] payload, CancellationToken token)
    {
        var header = new byte[24];
        Encoding.ASCII.GetBytes(command).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), arg1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), Sum(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), BinaryPrimitives.ReadUInt32LittleEndian(header) ^ uint.MaxValue);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(payload, token);
    }
}
