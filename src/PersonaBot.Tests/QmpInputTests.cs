using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

public sealed class QmpInputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShiftedKeyIsReleasedEvenIfThePressFails(bool failPress)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ReadInputAsync(listener, failPress, deadline.Token);
        await using var qmp = new QmpClient();
        await qmp.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);

        var typing = Task.Run(() => new QemuInput(new Runtime(qmp)).TypeText("N", null), deadline.Token);
        if (failPress) await Assert.ThrowsAsync<IOException>(() => typing);
        else await typing;

        var commands = await server;
        Assert.Equal(new[] { ("shift", true), ("n", true), ("n", false), ("shift", false) }, commands);
    }

    private static async Task<List<(string Code, bool Down)>> ReadInputAsync(
        TcpListener listener, bool failPress, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync("""{"QMP":{"version":{},"capabilities":[]}}""");
        var keys = new List<(string, bool)>();
        for (var command = 0; command < 3; command++)
        {
            using var request = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
            var root = request.RootElement;
            Assert.Equal(command == 0 ? "qmp_capabilities" : "input-send-event", root.GetProperty("execute").GetString());
            if (command > 0)
                foreach (var input in root.GetProperty("arguments").GetProperty("events").EnumerateArray())
                {
                    var data = input.GetProperty("data");
                    keys.Add((data.GetProperty("key").GetProperty("data").GetString()!, data.GetProperty("down").GetBoolean()));
                }
            var id = root.GetProperty("id").GetString();
            object reply = command == 1 && failPress
                ? new { error = new { @class = "GenericError", desc = "Test press failed" }, id }
                : new { @return = new { }, id };
            await writer.WriteLineAsync(JsonSerializer.Serialize(reply));
        }
        return keys;
    }

    private sealed record Runtime(QmpClient Qmp) : IQmpRuntime
    {
        public ScreenRect ScreenBounds => new(0, 0, 1280, 800);
    }
}
