using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services;

public sealed class DesktopConnectionRuntimeCoordinator : IConnectionRuntimeCoordinator
{
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly MasterServerService _masterServerService;
    private readonly SlaveConnectionService _slaveConnectionService;
    private ConnectionConfig? _lastAppliedConfig;

    public DesktopConnectionRuntimeCoordinator(
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        MasterServerService masterServerService,
        SlaveConnectionService slaveConnectionService)
    {
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _masterServerService = masterServerService;
        _slaveConnectionService = slaveConnectionService;
    }

    public bool HasConfigChanged()
    {
        var current = _connectionConfigService.LoadOrCreate();
        if (_lastAppliedConfig is null)
            return true;

        return !ConfigsAreEqual(_lastAppliedConfig, current);
    }

    public async Task ApplyCurrentConfigAsync(CancellationToken cancellationToken = default)
    {
        await _masterServerService.StopAsync(cancellationToken);
        await _slaveConnectionService.StopAsync();

        var config = _connectionConfigService.LoadOrCreate();
        switch (config.Mode)
        {
            case ConnectionMode.Master:
                await _masterServerService.StartAsync(cancellationToken);
                break;
            case ConnectionMode.Slave:
                _slaveConnectionService.Start();
                break;
            default:
                _connectionRuntimeStatusService.Update(ConnectionMode.None, ConnectionRuntimeState.Idle, "Connection mode is disabled.");
                break;
        }

        _lastAppliedConfig = CloneConfig(config);
    }

    private static bool ConfigsAreEqual(ConnectionConfig a, ConnectionConfig b)
    {
        return a.Mode == b.Mode
            && a.Auth.SharedKey == b.Auth.SharedKey
            && a.Master.ListenPort == b.Master.ListenPort
            && a.Master.CertificateThumbprint == b.Master.CertificateThumbprint
            && a.Master.CertificatePath == b.Master.CertificatePath
            && a.Master.WebUiEnabled == b.Master.WebUiEnabled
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
                CertificatePath = source.Master.CertificatePath,
                WebUiEnabled = source.Master.WebUiEnabled
            },
            Slave = new SlaveConnectionSettings
            {
                Server = source.Slave.Server,
                Port = source.Slave.Port
            }
        };
    }
}
