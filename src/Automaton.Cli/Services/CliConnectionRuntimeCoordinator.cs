using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

public sealed class CliConnectionRuntimeCoordinator : IConnectionRuntimeCoordinator
{
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly CliMasterServerService _masterServerService;
    private readonly SlaveConnectionService _slaveConnectionService;
    private ConnectionConfig? _lastAppliedConfig;
    private string? _lastAppliedRelayPin;

    public CliConnectionRuntimeCoordinator(
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        CliMasterServerService masterServerService,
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

        return !ConfigsAreEqual(_lastAppliedConfig, current) || _lastAppliedRelayPin != RelayPin(current);
    }

    public async Task ApplyCurrentConfigAsync(CancellationToken cancellationToken = default)
    {
        await _masterServerService.StopAsync(cancellationToken);
        await _slaveConnectionService.StopAsync();

        var config = _connectionConfigService.LoadOrCreate();
        var applied = CloneConfig(config);
        _lastAppliedRelayPin = RelayPin(config);
        switch (config.Mode)
        {
            case ConnectionMode.Master:
                await _masterServerService.StartAsync(cancellationToken);
                // Starting the listener persists its generated certificate metadata.
                // Include only that applied metadata, not unrelated concurrent edits.
                if (_masterServerService.AppliedCertificate is { } certificate)
                {
                    applied.Master.CertificatePath = certificate.Path;
                    applied.Master.CertificateThumbprint = certificate.Thumbprint;
                }
                break;
            case ConnectionMode.Slave:
                _slaveConnectionService.Start();
                break;
            default:
                _connectionRuntimeStatusService.Update(ConnectionMode.None, ConnectionRuntimeState.Idle, "Connection mode is disabled.");
                break;
        }

        _lastAppliedConfig = applied;
    }

    private static string? RelayPin(ConnectionConfig config)
    {
        if (config.Mode != ConnectionMode.Slave) return null;
        var endpoint = CliRelayCertificatePolicy.TryEndpoint(config.Slave.Server, config.Slave.Port.ToString());
        return endpoint == null ? null : CliRelayCertificatePolicy.Read(endpoint);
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
