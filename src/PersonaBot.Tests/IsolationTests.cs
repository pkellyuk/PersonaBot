using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Text;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

public sealed class IsolationTests
{
    [Fact]
    public void LaunchUsesNormalNatWithoutHostSharesOrPortForwarding()
    {
        var args = QemuRuntime.BuildArguments(new Settings { CpuCount = 16, MemoryMb = 10240 }, 1234, 1235);
        var network = args[args.ToList().IndexOf("-nic") + 1];
        Assert.Equal("user,model=e1000", network);
        Assert.DoesNotContain("hostfwd", network);
        Assert.DoesNotContain(args, x => x.Contains("virtfs") || x.Contains("9p") || x.Contains("smb=") || x.Contains("clipboard") || x.Contains("fat:"));
        Assert.Contains("tcg,thread=multi", args);
        Assert.Contains("tcp:127.0.0.1:1234,server=on,wait=off", args);
        Assert.Contains("tcp:127.0.0.1:1235,server=on,wait=off", args);
    }
    [Theory]
    [InlineData("{\"deviceId\":\"host\"}")]
    [InlineData("{\"DeviceID\":\"remote\"}")]
    [InlineData("{\"machine\":\"desktop\"}")]
    public void ToolRoutingCannotTargetHostOrRemoteDevices(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => GuestTools.ValidateArguments(doc.RootElement));
    }
    [Fact]
    public void RegistryHasOnlyGuestBackedTools()
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell);
        Assert.Contains("cu_grid", tools.Ids);
        Assert.Contains("bash", tools.Ids);
        Assert.DoesNotContain("powershell", tools.Ids);
        Assert.DoesNotContain("vps", tools.Ids);
        Assert.DoesNotContain("remote", tools.Ids);
        using var session = tools.Session;
        Assert.False(session.HasVps);
        Assert.Equal(1280, session.DesktopBounds.Width);
        session.End("test");
        Assert.Equal(1280, session.DesktopBounds.Width);
    }
    [Theory]
    [InlineData(100, 100)]
    [InlineData(0, 0)]
    [InlineData(1279, 799)]
    [InlineData(1280, 800)]
    public async Task GuestClickPublishesButtonDownAndUpInSeparateQmpUpdates(int x, int y)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<JsonElement>();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(socket.GetStream());
            using var writer = new StreamWriter(socket.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync("{\"QMP\":{}}");
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                requests.Enqueue(doc.RootElement.Clone());
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { @return = new { }, id = doc.RootElement.GetProperty("id").GetString() }));
            }
        });
        try
        {
            await using (var runtime = new QemuRuntime(Path.GetTempPath()))
            {
                await runtime.Qmp.ConnectAsync(port, timeout.Token);
                var ai = new GuestComputer(runtime);
                var human = new GuestComputer(runtime);
                ScreenPoint? click = null;
                human.PointerClicked += point => click = point;
                human.Click(new ScreenPoint(x, y));
                Assert.Equal(GuestComputer.ClampPoint(new(x, y)), click);
                Assert.Equal(new ScreenPoint(640, 400), ai.GetCursorPosition());
                var position = requests.Last(r => r.GetProperty("execute").GetString() == "input-send-event" && r.GetProperty("arguments").GetProperty("events")[0].GetProperty("type").GetString() == "abs").GetProperty("arguments").GetProperty("events");
                Assert.Equal(GuestComputer.AbsoluteCoordinate(x, 1280), position[0].GetProperty("data").GetProperty("value").GetInt32());
                Assert.Equal(GuestComputer.AbsoluteCoordinate(y, 800), position[1].GetProperty("data").GetProperty("value").GetInt32());
                var buttonUpdates = requests.Where(r => r.GetProperty("execute").GetString() == "input-send-event")
                    .Select(r => r.GetProperty("arguments").GetProperty("events"))
                    .Where(events => events.EnumerateArray().Any(e => e.GetProperty("type").GetString() == "btn")).ToArray();
                Assert.Equal(2, buttonUpdates.Length);
                Assert.True(buttonUpdates[0][0].GetProperty("data").GetProperty("down").GetBoolean());
                Assert.False(buttonUpdates[1][0].GetProperty("data").GetProperty("down").GetBoolean());
            }
            await server;
        }
        finally { listener.Stop(); }
    }
}
