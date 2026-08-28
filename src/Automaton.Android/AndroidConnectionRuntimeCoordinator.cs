using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Android.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Android;

public sealed class AndroidConnectionRuntimeCoordinator : IConnectionRuntimeCoordinator
{
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly SlaveConnectionService _slaveConnectionService;
    private readonly AndroidScreenViewCoordinator _screenViewCoordinator;
    private ConnectionConfig? _lastAppliedConfig;

    public AndroidConnectionRuntimeCoordinator(
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        SlaveConnectionService slaveConnectionService,
        AndroidScreenViewCoordinator screenViewCoordinator)
    {
        AutomatonDebug.LogInfo("AndroidConnectionRuntimeCoordinator: Constructor entry");

        ArgumentNullException.ThrowIfNull(connectionConfigService);
        ArgumentNullException.ThrowIfNull(connectionRuntimeStatusService);
        ArgumentNullException.ThrowIfNull(slaveConnectionService);
        ArgumentNullException.ThrowIfNull(screenViewCoordinator);

        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _slaveConnectionService = slaveConnectionService;
        _screenViewCoordinator = screenViewCoordinator;
        _screenViewCoordinator.AttachTransport(_slaveConnectionService);

        // Hand the live link to the holder, so the foreground service can keep this exact
        // pair alive rather than building a second one of its own.
        SlaveLinkHolder.Attach(_slaveConnectionService, _screenViewCoordinator);

        AutomatonDebug.LogInfo("AndroidConnectionRuntimeCoordinator: Constructor exit");
    }

    public async Task ApplyCurrentConfigAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo("AndroidConnectionRuntimeCoordinator.ApplyCurrentConfigAsync: Entry");

        _screenViewCoordinator.AttachTransport(_slaveConnectionService);
        await _slaveConnectionService.StopAsync();
        await _screenViewCoordinator.StopAsync();

        var config = _connectionConfigService.LoadOrCreate();
        if (config.Mode == ConnectionMode.Slave)
        {
            _slaveConnectionService.Start();
            _screenViewCoordinator.Start();

            // Started after the link, not before: the service's own start is a no-op
            // against a link that is already up, and this way there is never a
            // notification without a socket behind it.
            //
            // This attempt is refused when the process came up headless - the
            // accessibility service can start it with no activity anywhere - so the
            // activity asks again on its next resume, which is always foreground.
            SlaveLinkHolder.ShouldHold = true;
            SlaveLinkService.Ensure();
        }
        else
        {
            SlaveLinkHolder.ShouldHold = false;
            SlaveLinkService.Stop();
            _connectionRuntimeStatusService.Update(ConnectionMode.None, ConnectionRuntimeState.Idle, "Connection mode is disabled.");
        }

        _lastAppliedConfig = CloneConfig(config);

        AutomatonDebug.LogInfo($"AndroidConnectionRuntimeCoordinator.ApplyCurrentConfigAsync: Exit - mode={config.Mode}");
    }

    public bool HasConfigChanged()
    {
        var current = _connectionConfigService.LoadOrCreate();
        if (_lastAppliedConfig is null)
            return true;

        return !ConfigsAreEqual(_lastAppliedConfig, current);
    }

    private static bool ConfigsAreEqual(ConnectionConfig a, ConnectionConfig b)
    {
        return a.Mode == b.Mode
            && a.Auth.SharedKey == b.Auth.SharedKey
            && a.Master.ListenPort == b.Master.ListenPort
            && a.Master.CertificateThumbprint == b.Master.CertificateThumbprint
            && a.Master.CertificatePath == b.Master.CertificatePath
            && a.Slave.Server == b.Slave.Server
            && a.Slave.Port == b.Slave.Port;
    }

    private static ConnectionConfig CloneConfig(ConnectionConfig source)
    {
        return new ConnectionConfig
        {
            Mode = source.Mode,
            Auth = new SharedAuthSettings { SharedKey = source.Auth.SharedKey },
            Master = new MasterConnectionSettings
            {
                ListenPort = source.Master.ListenPort,
                CertificateThumbprint = source.Master.CertificateThumbprint,
                CertificatePath = source.Master.CertificatePath
            },
            Slave = new SlaveConnectionSettings
            {
                Server = source.Slave.Server,
                Port = source.Slave.Port
            }
        };
    }
}
