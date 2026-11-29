using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>XMEETING.md §3: a bot's own display takes its mouse and keyboard over RFB.</summary>
public sealed class RfbInputTests
{
    [Fact]
    public void ModifiedWheelPressesAndReleasesControlAroundTheWheel()
    {
        var sent = new MemoryStream();
        new RfbInput(sent).Wheel(true, false, GuestKeyModifiers.Control);
        Assert.Equal(new byte[]
        {
            4, 1, 0, 0, 0, 0, 0xff, 0xe3, // Control down
            5, 8, 0, 0, 0, 0,             // Wheel press
            5, 0, 0, 0, 0, 0,             // Wheel release
            4, 0, 0, 0, 0, 0, 0xff, 0xe3  // Control up
        }, sent.ToArray());
    }

    [Fact]
    public void PointerMessagesCarryThePositionAndTheButtonsHeld()
    {
        var sent = new MemoryStream();
        var input = new RfbInput(sent);

        input.MoveTo(new(300, 200));
        input.Button(MouseButton.Left, true);
        input.MoveTo(new(301, 200));
        input.Button(MouseButton.Right, true);
        input.Button(MouseButton.Left, false);
        input.Button(MouseButton.Right, false);

        Assert.Equal(new[] { (0, 300, 200), (1, 300, 200), (1, 301, 200), (5, 301, 200), (4, 301, 200), (0, 301, 200) }, Pointers(sent));
    }

    /// <summary>A connection that stays open (reads wait) until it is told to break, then refuses writes.</summary>
    private sealed class Connection : MemoryStream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Broken { get; private set; }
        public void Break() { Broken = true; _closed.TrySetResult(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await _closed.Task.WaitAsync(token);
            return 0;
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Broken) throw new IOException("An established connection was aborted by the software in your host machine.");
            base.Write(buffer);
        }
    }

    [Fact]
    public async Task ABrokenConnectionIsOpenedAgainAndTheMessageSent()
    {
        var connections = new List<Connection>();
        Task<(Stream, IAsyncDisposable?)> Open(CancellationToken _)
        {
            var connection = new Connection();
            connections.Add(connection);
            return Task.FromResult<(Stream, IAsyncDisposable?)>((connection, null));
        }
        var input = await RfbInput.ConnectAsync(Open, CancellationToken.None);
        input.MoveTo(new(10, 20));
        // The display's server restarted: the write fails, so the input connects again and sends it there.
        connections[0].Break();
        input.Button(MouseButton.Left, true);
        Assert.Equal(2, connections.Count);
        Assert.Equal(new[] { (0, 10, 20) }, Pointers(connections[0]));
        Assert.Equal(new[] { (1, 10, 20) }, Pointers(connections[1]));
        // The server closing its end is noticed by the reader, so the next message goes straight to a new connection.
        connections[1].Break();
        for (var i = 0; i < 50 && connections.Count < 3; i++)
        {
            await Task.Delay(20);
            input.Button(MouseButton.Left, false);
        }
        Assert.Equal(3, connections.Count);
        await input.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => input.MoveTo(new(1, 1)));
    }

    [Fact]
    public void WithoutAWayToReconnectABrokenConnectionIsAnError()
    {
        var connection = new Connection();
        var input = new RfbInput(connection);
        connection.Break();
        Assert.Throws<IOException>(() => input.MoveTo(new(1, 1)));
    }

    [Fact]
    public void TheWheelIsAPressAndReleaseOfItsOwnButtonWithoutDroppingAHeldOne()
    {
        var sent = new MemoryStream();
        var input = new RfbInput(sent);
        input.MoveTo(new(10, 10));
        input.Button(MouseButton.Middle, true);
        sent.SetLength(0);

        input.Wheel(positive: true, horizontal: false);
        input.Wheel(positive: false, horizontal: false);
        input.Wheel(positive: true, horizontal: true);
        input.Wheel(positive: false, horizontal: true);

        Assert.Equal(new[] { 2 | 8, 2, 2 | 16, 2, 2 | 32, 2, 2 | 64, 2 }, Pointers(sent).Select(p => p.Buttons));
    }

    [Fact]
    public void APositionOffTheWireFormatIsClamped()
    {
        var sent = new MemoryStream();
        new RfbInput(sent).MoveTo(new(-5, 70000));
        Assert.Equal(new[] { (0, 0, 65535) }, Pointers(sent));
    }

    [Fact]
    public void ACombinationPressesInOrderAndReleasesInReverse()
    {
        var sent = new MemoryStream();
        new RfbInput(sent).PressKeys("Ctrl + shift+L");
        Assert.Equal(new[] { (true, 0xffe3u), (true, 0xffe1u), (true, (uint)'l'), (false, (uint)'l'), (false, 0xffe1u), (false, 0xffe3u) }, Keys(sent));
    }

    [Theory]
    [InlineData("enter", 0xff0du)]
    [InlineData("Escape", 0xff1bu)]
    [InlineData("f1", 0xffbeu)]
    [InlineData("F12", 0xffc9u)]
    [InlineData("pagedown", 0xff56u)]
    [InlineData("space", 0x20u)]
    [InlineData("7", 0x37u)]
    public void KeyNamesAreXKeysyms(string name, uint symbol) => Assert.Equal(symbol, RfbInput.KeySymbol(name));

    [Theory]
    [InlineData("f13")]
    [InlineData("hyper")]
    [InlineData("!")]
    public void UnknownKeyNamesAreRefused(string name) => Assert.Throws<ArgumentException>(() => RfbInput.KeySymbol(name));

    [Fact]
    public void TooManyOrNoKeysAreRefused()
    {
        var input = new RfbInput(new MemoryStream());
        Assert.Throws<ArgumentException>(() => input.PressKeys(" + "));
        Assert.Throws<ArgumentException>(() => input.PressKeys("a+b+c+d+e+f+g"));
    }

    [Fact]
    public void TextIsTypedAsKeysymsIncludingBeyondAscii()
    {
        var sent = new MemoryStream();
        new RfbInput(sent).TypeText("A£\n€😀", null);
        var expected = new uint[] { 'A', 0xa3, 0xff0d, 0x010020ac, 0x0101f600 };
        Assert.Equal(expected.SelectMany(symbol => new[] { (true, symbol), (false, symbol) }), Keys(sent));
    }

    [Fact]
    public void TypingStopsWhenAsked()
    {
        var sent = new MemoryStream();
        var typed = 0;
        new RfbInput(sent).TypeText("abcdef", () => typed++ == 2);
        Assert.Equal(new[] { (true, (uint)'a'), (false, (uint)'a'), (true, (uint)'b'), (false, (uint)'b') }, Keys(sent));
    }

    [Fact]
    public void AControlCharacterInTextIsRefused() =>
        Assert.Throws<ArgumentException>(() => new RfbInput(new MemoryStream()).TypeText("\u0007", null));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsAPressAndReleaseToTheSameConnection(bool sharedDesktop)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), token);
            await stream.ReadExactlyAsync(new byte[12], token);
            await stream.WriteAsync(new byte[] { 1, 1 }, token);
            await stream.ReadExactlyAsync(new byte[1], token);
            await stream.WriteAsync(new byte[4], token);
            await stream.ReadExactlyAsync(new byte[1], token);
            var init = new byte[24];
            BinaryPrimitives.WriteUInt16BigEndian(init, 1280);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 800);
            await stream.WriteAsync(init, token);
            await stream.ReadExactlyAsync(new byte[32], token); // Pixel format and encodings.
            var message = new byte[18];
            await stream.ReadExactlyAsync(message, token);
            return message;
        }, token);

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (sharedDesktop)
        {
            var persona = DefaultPersonas.All.Single(p => p.Id == "researcher");
            var account = GuestAccount.For(persona, GuestProfile.QemuTinyCore);
            await using var screen = new BotDisplayScreen(account, 1, port, GuestResolution.Default);
            var operatorInput = screen.CreateInput();
            var botInput = screen.CreateInput();
            Assert.Same(operatorInput, botInput);
            operatorInput.MoveTo(new(640, 400));
            operatorInput.Button(MouseButton.Left, true);
            botInput.Button(MouseButton.Left, false);
            AssertPackets(await server);
        }
        else
        {
            await using var input = await RfbInput.ConnectAsync(port, token);
            input.MoveTo(new(640, 400));
            input.Button(MouseButton.Left, true);
            input.Button(MouseButton.Left, false);
            AssertPackets(await server);
        }

        static void AssertPackets(byte[] messages) =>
            Assert.Equal(new byte[] { 5, 0, 2, 128, 1, 144, 5, 1, 2, 128, 1, 144, 5, 0, 2, 128, 1, 144 }, messages);
    }

    private static (int Buttons, int X, int Y)[] Pointers(MemoryStream sent)
    {
        var bytes = sent.ToArray();
        Assert.Equal(0, bytes.Length % 6);
        return bytes.Chunk(6).Select(m =>
        {
            Assert.Equal(5, m[0]);
            return ((int)m[1], (int)BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(2)), (int)BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(4)));
        }).ToArray();
    }

    private static (bool Down, uint Symbol)[] Keys(MemoryStream sent)
    {
        var bytes = sent.ToArray();
        Assert.Equal(0, bytes.Length % 8);
        return bytes.Chunk(8).Select(m =>
        {
            Assert.Equal(4, m[0]);
            Assert.Equal(0, m[2] | m[3]);
            return (m[1] == 1, BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(4)));
        }).ToArray();
    }
}
