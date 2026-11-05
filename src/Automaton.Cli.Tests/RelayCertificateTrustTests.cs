using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class RelayCertificateTrustTests
{
    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Import an owned key for Schannel's server credential acquisition.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
    private static string Fingerprint(X509Certificate certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    private static string Endpoint() => $"wss://{Guid.NewGuid():N}.test:8443";
    private static object? Field(object value, string name) => value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value);

    [Theory]
    [InlineData(SslPolicyErrors.None)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch)]
    public void An_unpinned_connection_accepts_the_relay_certificate_like_the_desktop(SslPolicyErrors errors)
    {
        // The RELAY relay is self-signed; the desktop and phone accept it, and so does an unpinned CLI.
        using var certificate = Certificate();
        Assert.True(CliRelayCertificatePolicy.Validate(certificate, errors, null, DateTimeOffset.UtcNow));
        Assert.True(CliRelayCertificatePolicy.Validate(certificate, errors, null, DateTimeOffset.UtcNow.AddDays(3)));
    }

    [Fact]
    public void An_exact_pin_handles_self_signed_names_but_never_another_certificate_or_invalid_dates()
    {
        using var certificate = Certificate(); using var other = Certificate();
        var pin = Fingerprint(certificate); var errors = SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch;
        Assert.True(CliRelayCertificatePolicy.Validate(certificate, errors, pin, DateTimeOffset.UtcNow));
        Assert.False(CliRelayCertificatePolicy.Validate(other, SslPolicyErrors.None, pin, DateTimeOffset.UtcNow));
        Assert.False(CliRelayCertificatePolicy.Validate(certificate, errors, pin, DateTimeOffset.UtcNow.AddDays(3)));
        Assert.False(CliRelayCertificatePolicy.Validate(certificate, errors, pin, DateTimeOffset.UtcNow.AddDays(-3)));
        Assert.False(CliRelayCertificatePolicy.Validate(certificate, SslPolicyErrors.RemoteCertificateNotAvailable, pin, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000")]
    public void Invalid_fingerprints_do_not_enable_a_trust_exception(string pin) =>
        Assert.Throws<ArgumentException>(() => CliRelayCertificatePolicy.Normalize(pin));

    [Fact]
    public void Pins_are_endpoint_scoped_and_snapshotted_for_each_reconnect()
    {
        using var certificate = Certificate(); using var other = Certificate(); var pin = Fingerprint(certificate);
        var endpoint = Endpoint(); var uri = new Uri(endpoint + "/ws"); var policy = new CliRelayCertificatePolicy();
        var unpinned = policy.CreateValidator(uri);
        CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(endpoint) with { Edited = pin.ToLowerInvariant() });
        var pinned = policy.CreateValidator(uri);
        // Taken before the pin was saved: still accepts any relay certificate, as the desktop does.
        Assert.True(unpinned(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(pinned(this, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(pinned(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        // The pin belongs to its endpoint only; another port or host stays unpinned.
        Assert.True(policy.CreateValidator(new Uri(endpoint.Replace(":8443", ":8444")))(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(policy.CreateValidator(new Uri(Endpoint()))(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(endpoint) with { Edited = "" });
        // A validator is a snapshot: clearing the pin does not loosen one already taken.
        Assert.True(pinned(this, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(pinned(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(policy.CreateValidator(uri)(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(new string('A', 64), CliRelayCertificatePolicy.Normalize(string.Join(":", Enumerable.Repeat("aa", 32))));
        Assert.Equal("wss://example.test:8443", CliRelayCertificatePolicy.TryEndpoint("EXAMPLE.test", "8443"));
        Assert.Equal("wss://[::1]:8443", CliRelayCertificatePolicy.TryEndpoint("[::1]", "8443"));
        Assert.Null(CliRelayCertificatePolicy.TryEndpoint("https://example.test", "8443"));
        Assert.Null(CliRelayCertificatePolicy.TryEndpoint("user:pass@example.test", "8443"));
        Assert.Null(CliRelayCertificatePolicy.TryEndpoint("example.test/path", "8443"));
    }

    [Fact]
    public void Pin_edits_detect_conflicts_preserve_noops_and_roll_back_with_connection_settings()
    {
        var endpoint = Endpoint(); var edit = CliRelayCertificatePolicy.BeginEdit(endpoint);
        CliRelayCertificatePolicy.Save(edit with { Edited = new string('A', 64) });
        CliRelayCertificatePolicy.Save(edit); // A no-op must preserve a concurrent edit.
        Assert.Equal(new string('A', 64), CliRelayCertificatePolicy.Read(endpoint));
        Assert.Throws<InvalidOperationException>(() => CliRelayCertificatePolicy.Save(edit with { Edited = new string('B', 64) }));
        var service = new ConnectionConfigService(); var original = service.LoadOrCreate();
        var uri = new Uri(endpoint);
        var config = new ConnectionConfig { Mode = ConnectionMode.Slave, Slave = new() { Server = uri.Host, Port = uri.Port } };
        var changed = CliRelayCertificatePolicy.BeginEdit(endpoint) with { Edited = new string('B', 64) };
        var trigger = "trust_rollback_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON Config WHEN NEW.Key='connection_config' BEGIN SELECT RAISE(ABORT,'fixture connection save failure'); END");
        try
        {
            Assert.ThrowsAny<Exception>(() => CliRelayCertificatePolicy.SaveConnection(service, config, changed));
            Assert.Equal(new string('A', 64), CliRelayCertificatePolicy.Read(endpoint));
            Assert.Equal(original.Mode, service.LoadOrCreate().Mode);
        }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
        config.Slave.Port++;
        Assert.Throws<InvalidOperationException>(() => CliRelayCertificatePolicy.SaveConnection(service, config, changed));
    }

    [Fact]
    public void A_corrupt_saved_pin_fails_closed_and_can_be_explicitly_repaired()
    {
        var endpoint = Endpoint();
        ConfigDatabase.Instance.Execute("INSERT INTO Settings (Key,Value,UpdatedAt) VALUES (@key,'broken',@at)",
            new Microsoft.Data.Sqlite.SqliteParameter("@key", "cli_relay_certificate_pin:" + endpoint),
            new Microsoft.Data.Sqlite.SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
        Assert.Throws<ArgumentException>(() => new CliRelayCertificatePolicy().CreateValidator(new Uri(endpoint)));
        var edit = CliRelayCertificatePolicy.BeginEdit(endpoint);
        CliRelayCertificatePolicy.Save(edit with { Edited = new string('A', 64) });
        Assert.Equal(new string('A', 64), CliRelayCertificatePolicy.Read(endpoint));
    }

    [Fact]
    public async Task Only_CLI_composition_selects_the_new_policy_and_legacy_constructors_remain_opt_out()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)Field(app, "_serviceProvider")!;
        Assert.IsType<CliRelayCertificatePolicy>(Field(services.GetRequiredService<SlaveConnectionService>(), "_certificatePolicy"));
        using var legacy = new SlaveConnectionService(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(),
            services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(), services.GetRequiredService<RemoteSessionService>(), null);
        Assert.Null(Field(legacy, "_certificatePolicy"));
    }

    [Theory]
    [InlineData("unpinned", true)]
    [InlineData("wrong-pin", false)]
    [InlineData("verified-pin", true)]
    public async Task Actual_slave_TLS_accepts_an_unpinned_self_signed_relay_refuses_a_wrong_pin_and_accepts_an_exact_pin(string trust, bool expected)
    {
        using var certificate = Certificate(); using var other = Certificate();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        await using var server = builder.Build(); server.UseWebSockets();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrations = 0;
        server.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[8192];
            try
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                if (frame.Count > 0) { Interlocked.Increment(ref registrations); received.TrySetResult(System.Text.Encoding.UTF8.GetString(buffer, 0, frame.Count)); }
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        });
        await server.StartAsync();
        var endpoint = new Uri(server.Urls.Single().Replace("https:", "wss:"));
        var configService = new ConnectionConfigService(); var original = configService.LoadOrCreate();
        var config = new ConnectionConfig { Mode = ConnectionMode.Slave, Slave = new() { Server = endpoint.Host, Port = endpoint.Port }, Auth = new() { SharedKey = "local-fixture-key" } };
        configService.Save(config);
        if (trust != "unpinned") CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(endpoint.GetLeftPart(UriPartial.Authority)) with { Edited = Fingerprint(trust == "verified-pin" ? certificate : other) });
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)Field(app, "_serviceProvider")!;
        var slave = services.GetRequiredService<SlaveConnectionService>(); var status = services.GetRequiredService<ConnectionRuntimeStatusService>();
        var coordinator = services.GetRequiredService<IConnectionRuntimeCoordinator>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        status.StatusChanged += (_, _) => { if (status.Current.State == ConnectionRuntimeState.Error) failed.TrySetResult(); };
        try
        {
            await coordinator.ApplyCurrentConfigAsync();
            if (expected)
            {
                var completed = await Task.WhenAny(received.Task, failed.Task).WaitAsync(TimeSpan.FromSeconds(8));
                Assert.True(completed == received.Task, status.Current.Message);
                var frame = await received.Task;
                Assert.Equal(ConnectionMessageTypes.RegisterHello, ConnectionMessageSerializer.DeserializeEnvelope(frame)!.Type);
                Assert.False(coordinator.HasConfigChanged());
                typeof(Automaton.Cli.Services.Application).GetField("_connectionCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, coordinator);
                var connectedSocket = Field(slave, "_client");
                using (var chat = new Automaton.Cli.Pages.ChatPage())
                {
                    await (Task<bool>)app.GetType().GetMethod("ApplySettingsResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(app, [chat, new SettingsDialogResult(true, null, config, null), null])!;
                }
                Assert.Same(connectedSocket, Field(slave, "_client"));
                Assert.Equal(1, Volatile.Read(ref registrations));
                CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(endpoint.GetLeftPart(UriPartial.Authority)) with { Edited = Fingerprint(other) });
                Assert.True(coordinator.HasConfigChanged());
                await coordinator.ApplyCurrentConfigAsync();
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal(1, Volatile.Read(ref registrations));
            }
            else
            {
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.False(received.Task.IsCompleted);
            }
        }
        finally
        {
            await slave.StopAsync(); configService.Save(original);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await server.StopAsync(stop.Token);
        }
    }

    [Fact]
    public async Task Generated_master_certificate_does_not_make_an_unrelated_settings_save_restart_the_listener()
    {
        var service = new ConnectionConfigService(); var original = service.LoadOrCreate();
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        service.Save(new ConnectionConfig { Mode = ConnectionMode.Master, Master = new() { ListenPort = port }, Auth = new() { SharedKey = Guid.NewGuid().ToString("N") } });
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)Field(app, "_serviceProvider")!;
        var master = services.GetRequiredService<CliMasterServerService>();
        var coordinator = services.GetRequiredService<IConnectionRuntimeCoordinator>();
        try
        {
            await coordinator.ApplyCurrentConfigAsync();
            var applied = service.LoadOrCreate();
            Assert.False(string.IsNullOrWhiteSpace(applied.Master.CertificateThumbprint));
            Assert.False(coordinator.HasConfigChanged());
            var runningHost = Field(master, "_host"); Assert.NotNull(runningHost);
            app.GetType().GetField("_connectionCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, coordinator);
            using var chat = new Automaton.Cli.Pages.ChatPage();
            await (Task<bool>)app.GetType().GetMethod("ApplySettingsResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(app, [chat, new SettingsDialogResult(true, null, applied, null), null])!;
            Assert.Same(runningHost, Field(master, "_host"));
            Assert.False(coordinator.HasConfigChanged());
            applied.Auth.SharedKey += "-changed"; service.Save(applied);
            Assert.True(coordinator.HasConfigChanged());
        }
        finally { await master.StopAsync(); service.Save(original); }
    }

    [Fact]
    public void Connection_settings_bind_the_pin_to_the_displayed_endpoint_and_validate_before_save()
    {
        var previous = SynchronizationContext.Current;
        Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(previous);
        try
        {
            var first = Endpoint(); var second = Endpoint();
            CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(first) with { Edited = new string('A', 64) });
            CliRelayCertificatePolicy.Save(CliRelayCertificatePolicy.BeginEdit(second) with { Edited = new string('B', 64) });
            var config = new ConnectionConfig { Mode = ConnectionMode.Slave, Slave = new() { Server = new Uri(first).Host, Port = 8443 }, Auth = new() { SharedKey = "fixture-key" } };
            var form = new SettingsDialog(CliConfigurationEditTests.Configuration(), config, new(), "test.db");
            var view = form.BuildView(); Tui.Top.Add(view); Tui.Top.LayoutSubviews();
            var pin = (TextField)Field(form, "_relayPinField")!;
            Assert.Equal(new string('A', 64), pin.Text.ToString());
            pin.Text = new string('C', 64);
            ((TextField)Field(form, "_remoteServerField")!).Text = new Uri(second).Host;
            Assert.Equal(new string('B', 64), pin.Text.ToString());
            Assert.Contains(second, ((Label)Field(form, "_relayTrustLabel")!).Text.ToString());
            pin.Text = "invalid";
            void ClickSave() => typeof(SettingsDialog).GetMethod("SaveAndClose", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
            ClickSave(); Assert.Null(form.Result);
            Assert.Contains("64", ((Label)Field(form, "_mainStatusLabel")!).Text.ToString());
            pin.Text = new string('D', 64); ClickSave();
            Assert.True(form.Result!.Saved); Assert.Equal(second, form.Result.RelayPinEdit!.Endpoint);
            Assert.Equal(new string('D', 64), form.Result.RelayPinEdit.Edited);
            Assert.Equal(new string('B', 64), CliRelayCertificatePolicy.Read(second)); // Draft only until application commit.
            Assert.Equal(new string('A', 64), CliRelayCertificatePolicy.Read(first));
        }
        finally { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
