using System.Threading;
using System.Threading.Tasks;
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
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _slaveConnectionService = slaveConnectionService;
        _screenViewCoordinator = screenViewCoordinator;
        _screenViewCoordinator.AttachTransport(_slaveConnectionService);
    }

    public async Task ApplyCurrentConfigAsync(CancellationToken cancellationToken = default)
    {
        _screenViewCoordinator.AttachTransport(_slaveConnectionService);
        await _slaveConnectionService.StopAsync();
        await _screenViewCoordinator.StopAsync();

        var config = _connectionConfigService.LoadOrCreate();
        if (config.Mode == ConnectionMode.Slave)
        {
            _slaveConnectionService.Start();
            _screenViewCoordinator.Start();
        }
        else
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.None, ConnectionRuntimeState.Idle, "Connection mode is disabled.");
        }

        _lastAppliedConfig = CloneConfig(config);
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
