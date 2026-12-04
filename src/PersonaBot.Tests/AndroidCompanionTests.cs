using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading.Channels;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

public sealed class AndroidCompanionTests
{
    [Theory]
    [InlineData("", null)]
    [InlineData(",\"SafeModeEnabled\":true", true)]
    [InlineData(",\"SafeModeEnabled\":false", false)]
    public void ChatPreferencesExposeSafeModeOnlyWhenTheHostReportsIt(string safeMode, bool? expected)
    {
        var json = """{"Model":"Test","Verbosity":"human","Effort":null,"VerbosityOptions":[],"EffortLevels":[]""" + safeMode + "}";
        var preferences = Assert.IsType<CompanionChatPreferences>(JsonSerializer.Deserialize<CompanionChatPreferences>(json));
        Assert.Equal(expected, preferences.SafeModeEnabled);
    }

    [Theory]
    [InlineData("Done. I **fixed the spacing** above the chat.", "I fixed the spacing above the chat.")]
    [InlineData("## Update\n\n- Rebuilt the Android app\n- Checked the install", "Rebuilt the Android app")]
    [InlineData("Done.", "Done.")]
    [InlineData("```sh\ndotnet build\n```", null)]
    public void ReplyNotificationUsesTheLatestReplyWithoutPreambleOrCode(string reply, string? expected)
    {
        Assert.Equal(expected, ReplySpeechText.NotificationPreview(reply));
    }

    [Fact]
    public void ReplyNotificationKeepsLongRepliesShort()
    {
        const string reply = "I rebuilt the Android app and installed the updated version on your phone over the wireless connection.";

        var preview = Assert.IsType<string>(ReplySpeechText.NotificationPreview(reply));

        Assert.EndsWith("…", preview);
        Assert.InRange(preview.Length, 1, 72);
        Assert.StartsWith(preview[..^1] + " ", reply);
    }

    [Fact]
    public async Task SavedPairingsCanSwitchBetweenTwoPcsAndKeepTheirCredentialsSeparate()
    {
        var folder = Directory.CreateTempSubdirectory("personabot-multiple-pcs-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var vault = new DpapiKeyStore();
        try
        {
            AndroidCompanionHost Host(string name) => new(IPAddress.Loopback, 0, Path.Combine(folder.FullName, name), vault,
                (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(new AndroidCompanionHost.Response(new(Pc: name))));
            async Task<SavedPc> PairAsync(AndroidCompanionHost host, string name, string directory)
            {
                var reply = await new CompanionClient(host.Offer()).RequestAsync(new("pair", DeviceName: "Test phone"), token);
                var code = Assert.IsType<string>(reply.DeviceCode);
                return new(SavedPc.IdFor(code), name, vault.Protect(code), vault.Protect(directory));
            }

            await using var office = Host("Office");
            await using var home = Host("Home");
            var officePc = await PairAsync(office, "Office", "Office directory");
            var homePc = await PairAsync(home, "Home", "Home directory");
            Assert.NotEqual(officePc.Id, homePc.Id);
            Assert.NotEqual(SavedPcPairings.ChatPreference(officePc.Id, "last-open-chat"),
                SavedPcPairings.ChatPreference(homePc.Id, "last-open-chat"));
            var pairings = new SavedPcPairings([officePc], officePc.Id).SavePc(homePc, activate: true);
            var reloaded = Assert.IsType<SavedPcPairings>(JsonSerializer.Deserialize<SavedPcPairings>(JsonSerializer.Serialize(pairings)));
            Assert.Equal(2, reloaded.Pcs.Length);

            foreach (var pc in new[] { homePc, officePc, homePc })
            {
                reloaded = reloaded with { ActiveId = pc.Id };
                var active = Assert.IsType<SavedPc>(reloaded.Active);
                Assert.Equal(pc.Name + " directory", vault.Unprotect(active.Directory!));
                var reply = await new CompanionClient(vault.Unprotect(active.Device)).RequestAsync(new("overview"), token);
                Assert.Equal(pc.Name, reply.Pc);
            }

            var refreshed = await PairAsync(office, "Office", "New directory");
            Assert.Equal(officePc.Id, refreshed.Id);
            reloaded = reloaded.SavePc(refreshed, activate: true);
            Assert.Equal(2, reloaded.Pcs.Length);
            Assert.Equal(refreshed, reloaded.Active);
            Assert.Contains(homePc, reloaded.Pcs);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task AiPointerStreamsOverAnIdleDisplayForClientsThatRequestIt()
    {
        var folder = Directory.CreateTempSubdirectory("personabot-android-pointer-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var screen = new IdleScreen();
        var identity = new CompanionScreenIdentity("Researcher", true);
        var click = new CompanionPointer(.48f, .72f, .48f, .72f, 3);
        var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var host = new AndroidCompanionHost(IPAddress.Loopback, 0, folder.FullName, new DpapiKeyStore(),
                (_, _) => Task.FromResult(true), (request, _) => Task.FromResult(new AndroidCompanionHost.Response(new(ScreenIdentity: identity), screen,
                    Pointer: request.Value == CompanionPointer.Mode ? () => clicked.Task.IsCompletedSuccessfully ? click : null : null)));
            var pair = await new CompanionClient(host.Offer()).RequestAsync(new("pair", DeviceName: "Test phone"), token);
            var client = new CompanionClient(Assert.IsType<string>(pair.DeviceCode));
            CompanionScreenIdentity? announced = null;
            await using var frames = client.FramesAsync(new("screen", Value: CompanionPointer.Mode), token,
                value => announced = value).GetAsyncEnumerator();
            Assert.True(await frames.MoveNextAsync());
            Assert.Equal(identity, announced);
            Assert.False(CompanionPointer.IsPacket(frames.Current));
            clicked.SetResult();
            Assert.True(await frames.MoveNextAsync());
            Assert.True(CompanionPointer.IsPacket(frames.Current));
            Assert.Equal(click, CompanionPointer.Decode(frames.Current));

            await using var legacy = client.FramesAsync(new("screen"), token).GetAsyncEnumerator();
            Assert.True(await legacy.MoveNextAsync());
            Assert.False(CompanionPointer.IsPacket(legacy.Current));
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class IdleScreen : IGuestScreen, IGuestDisplayStream
    {
        public ScreenRect ScreenBounds => new(0, 0, 16, 16);
        public Task<byte[]> CaptureAsync(CancellationToken token) => throw new NotSupportedException();
        public IGuestInput CreateInput() => throw new NotSupportedException();

        public async IAsyncEnumerable<GuestDisplayFrame> StreamDisplayAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new(16, 16, new byte[16 * 16 * 4]);
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PairedScreenControlReleasesPressedButtonsWhenPhoneDisconnectsOrIsRevoked(bool revoke)
    {
        var folder = Directory.CreateTempSubdirectory("personabot-android-control-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var phone = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        var screen = new ControlScreen();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var host = new AndroidCompanionHost(IPAddress.Loopback, 0, folder.FullName, new DpapiKeyStore(),
                (_, _) => Task.FromResult(true),
                (_, _) => Task.FromResult(new AndroidCompanionHost.Response(new(), Control: new(screen,
                    CancellationToken.None, () => Task.FromResult(true), () => { released.TrySetResult(); return Task.CompletedTask; }))));
            var offer = new CompanionClient(host.Offer());
            Assert.NotNull((await offer.RequestAsync(new("take-control"), token)).Error);
            var paired = await new CompanionClient(host.Offer()).RequestAsync(new("pair", DeviceName: "Test phone"), token);
            var client = new CompanionClient(Assert.IsType<string>(paired.DeviceCode));
            var inputs = Channel.CreateBounded<CompanionInput>(8);
            var control = client.ControlAsync(new("take-control"), inputs.Reader, () => acquired.TrySetResult(), phone.Token);
            await acquired.Task.WaitAsync(token);
            await inputs.Writer.WriteAsync(new("pointer", .5, .5, Buttons: 1), token);
            await screen.Pressed.Task.WaitAsync(token);
            Assert.Equal(new ScreenPoint(60, 70), screen.Pointer);
            if (revoke) host.Revoke(Assert.Single(host.Phones()).KeyHash);
            else await phone.CancelAsync();
            await released.Task.WaitAsync(token);
            Assert.True(screen.Up);
            if (revoke) await Assert.ThrowsAsync<CompanionConnectionException>(() => control);
            else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => control);
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class ControlScreen : IGuestScreen, IGuestInput
    {
        public ScreenRect ScreenBounds => new(10, 20, 101, 101);
        public TaskCompletionSource Pressed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ScreenPoint Pointer { get; private set; }
        public bool Up { get; private set; }
        public Task<byte[]> CaptureAsync(CancellationToken token) => throw new NotSupportedException();
        public IGuestInput CreateInput() => this;
        public void MoveTo(ScreenPoint point) => Pointer = point;
        public void Button(MouseButton button, bool down)
        {
            Assert.Equal(MouseButton.Left, button);
            if (down) Pressed.TrySetResult();
            else Up = true;
        }
        public void Wheel(bool positive, bool horizontal) { }
        public void PressKeys(string keys) { }
        public void TypeText(string text, Func<bool>? shouldStop) { }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("1.1.1.1", false)]
    public void PairingQrRoundTripsLocalCodesOnly(string address, bool accepted)
    {
        var code = $"{address}:38145/{new string('a', 96)}";
        var pixels = CompanionPairingQr.Encode(code, 232);
        var luma = new byte[pixels.Width * pixels.Height];
        for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
                luma[y * pixels.Width + x] = pixels[x, y] ? (byte)0 : (byte)255;
        Assert.Equal(accepted ? code : null, CompanionPairingQr.Decode(luma, pixels.Width, pixels.Height));
    }

    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("100.64.12.3", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.2", false)]
    [InlineData("203.0.113.5", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    public void DirectoryOnlyAdvertisesPublicIpv4(string address, bool expected)
    {
        Assert.Equal(expected, CompanionDirectoryProtocol.IsPublicAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public void DirectoryRequiresHttpsWithoutInlineCredentials()
    {
        Assert.Null(CompanionDirectoryProtocol.Normalize("http://directory.example"));
        Assert.Null(CompanionDirectoryProtocol.Normalize("https://user:password@directory.example"));
        Assert.Null(CompanionDirectoryProtocol.Normalize("https://directory.example/?token=secret"));
        var root = Assert.IsType<Uri>(CompanionDirectoryProtocol.Normalize("https://directory.example/personabot"));
        var id = CompanionDirectoryProtocol.HashKey(CompanionDirectoryProtocol.NewKey());
        Assert.Equal($"/personabot/v1/endpoints/{id}", CompanionDirectoryProtocol.RecordUri(root, id).AbsolutePath);
    }

    [Fact]
    public async Task PhoneFallsBackToTheDirectoryAndStillAuthenticatesThePairedPc()
    {
        var folder = Directory.CreateTempSubdirectory("personabot-android-route-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            await using var host = new AndroidCompanionHost(IPAddress.Loopback, 0, folder.FullName, new DpapiKeyStore(),
                (_, _) => Task.FromResult(true),
                (_, _) => Task.FromResult(new AndroidCompanionHost.Response(new(Pc: "Paired PC"))));
            var pair = await new CompanionClient(host.Offer()).RequestAsync(new("pair", DeviceName: "Test phone"), token);
            var code = Assert.IsType<string>(pair.DeviceCode);
            var access = new CompanionDirectoryAccess("https://directory.invalid/", CompanionDirectoryProtocol.NewKey(),
                CompanionDirectoryProtocol.NewKey());
            var router = new AddressLookup(access);
            using var directory = new HttpClient(router);
            var lanAvailable = true;
            var remoteAvailable = true;
            var cachedAddress = IPAddress.Parse("1.1.1.1");
            var newAddress = IPAddress.Parse("8.8.8.8");
            var hostPort = IPEndPoint.Parse(host.Endpoint).Port;
            async Task Dial(TcpClient tcp, IPEndPoint target, CancellationToken ct)
            {
                if (IPAddress.IsLoopback(target.Address) ? !lanAvailable :
                    !remoteAvailable || !target.Address.Equals(IPAddress.Parse(router.Address)))
                    throw new SocketException((int)SocketError.ConnectionRefused);
                Assert.Equal(IPAddress.IsLoopback(target.Address) ? hostPort : router.Port, target.Port);
                await tcp.ConnectAsync(IPAddress.Loopback, hostPort, ct);
            }

            var client = new CompanionClient(code, access, directory, Dial);
            var overview = new CompanionRequest("overview");
            Assert.Equal("Paired PC", (await client.RequestAsync(overview, token)).Pc);
            Assert.False(client.DirectRemote);
            Assert.Equal(0, router.Calls);

            lanAvailable = false;
            router.Address = cachedAddress.ToString();
            Assert.Equal("Paired PC", (await client.RequestAsync(overview, token)).Pc);
            Assert.True(client.DirectRemote);
            Assert.Equal(1, router.Calls);
            Assert.Equal("Paired PC", (await client.RequestAsync(overview, token)).Pc);
            Assert.Equal(1, router.Calls);

            router.Address = newAddress.ToString();
            router.Port++;
            Assert.Equal("Paired PC", (await client.RequestAsync(overview, token)).Pc);
            Assert.Equal(2, router.Calls);

            remoteAvailable = false;
            var unreachable = await Assert.ThrowsAsync<CompanionConnectionException>(() => client.RequestAsync(overview, token));
            Assert.Contains("unreachable", unreachable.Message);
            remoteAvailable = true;

            var digit = code.IndexOf('/') + 1;
            var altered = code[..digit] + (code[digit] == '0' ? '1' : '0') + code[(digit + 1)..];
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                new CompanionClient(altered, access, directory, Dial).RequestAsync(overview, token));

            host.Revoke(Assert.Single(host.Phones()).KeyHash);
            await Assert.ThrowsAsync<EndOfStreamException>(() => client.RequestAsync(overview, token));
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class AddressLookup(CompanionDirectoryAccess access) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string Address { get; set; } = "1.1.1.1";
        public int Port { get; set; } = 38145;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"{access.Url}v1/endpoints/{access.Id}", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(access.ReadKey, request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new CompanionDirectoryRecord(Address, Port, DateTimeOffset.UtcNow.AddMinutes(1)))
            });
        }
    }

    [Fact]
    public async Task PairingRequiresApprovalAndCredentialsSurviveRestartUntilRevoked()
    {
        var folder = Directory.CreateTempSubdirectory("personabot-android-companion-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var approved = "";
        var calls = 0;
        bool allow = false;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protection = new DpapiKeyStore();
        var token = deadline.Token;

        AndroidCompanionHost Start() =>
            new(IPAddress.Loopback, 0, folder.FullName, protection,
                (name, _) => { approved = name; return Task.FromResult(allow); },
                async (request, ct) =>
                {
                    if (request.Action == "history")
                    {
                        reading.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            cancelled.TrySetResult();
                            throw;
                        }
                    }
                    Interlocked.Increment(ref calls);
                    return new AndroidCompanionHost.Response(new(Pc: request.Action));
                });

        async Task<CompanionReply> Request(string code, CompanionRequest request)
        {
            using var client = new TcpClient();
            using var stream = await ScreenPreviewProtocol.ConnectAsync(client, ScreenPreviewProtocol.ParseCode(code), token);
            await AndroidCompanionProtocol.WriteAsync(stream, request, AndroidCompanionProtocol.MaxRequestBytes, token);
            return await AndroidCompanionProtocol.ReadAsync<CompanionReply>(stream, AndroidCompanionProtocol.MaxReplyBytes, token);
        }

        try
        {
            string device;
            await using (var host = Start())
            {
                var offer = host.Offer();
                Assert.NotNull((await Request(offer, new("overview"))).Error);
                var rejected = await Request(offer, new("pair", DeviceName: "Test phone"));
                Assert.Null(rejected.DeviceCode);
                Assert.Empty(host.Phones());
                Assert.Equal("Test phone", approved);
                Assert.Equal(0, Volatile.Read(ref calls));

                allow = true;
                offer = host.Offer();
                var paired = await Request(offer, new("pair", DeviceName: "Test phone"));
                device = Assert.IsType<string>(paired.DeviceCode);
                Assert.Single(host.Phones());
                Assert.Equal("overview", (await Request(device, new("overview"))).Pc);
                var digit = device.IndexOf('/') + 1;
                var differentPc = device[..digit] + (device[digit] == '0' ? '1' : '0') + device[(digit + 1)..];
                await Assert.ThrowsAsync<AuthenticationException>(() => Request(differentPc, new("overview")));
                await Assert.ThrowsAsync<EndOfStreamException>(() => Request(offer, new("pair", DeviceName: "Replay")));
            }
            await using (var restarted = Start())
            {
                device = restarted.Endpoint + device[device.IndexOf('/')..];
                Assert.Equal("overview", (await Request(device, new("overview"))).Pc);
                var active = Request(device, new("history"));
                await reading.Task.WaitAsync(token);
                restarted.Revoke(Assert.Single(restarted.Phones()).KeyHash);
                await cancelled.Task.WaitAsync(token);
                await Assert.ThrowsAsync<EndOfStreamException>(() => active);
                await Assert.ThrowsAsync<EndOfStreamException>(() => Request(device, new("overview")));
            }
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally { folder.Delete(recursive: true); }
    }
}
