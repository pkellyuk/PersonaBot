using System.Globalization;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>An Inbox item as the Inbox screen shows it: the item, and the device it is on.</summary>
public sealed class DirectorInboxItem
{
    public required string DeviceId { get; init; }

    public required string DeviceName { get; init; }

    public required DirectorInboxEntry Entry { get; init; }

    /// <summary>When it arrived, UTC; the minimum when the device's time could not be read.</summary>
    public DateTime CreatedUtc =>
        DateTime.TryParse(Entry.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when)
            ? when
            : DateTime.MinValue;

    public bool IsUnread => string.Equals(Entry.Status, "Unread", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Every desktop's Inbox on a Director client (XADVPS.md §0f): asks each device that hosts a
/// Director for its list (director_inbox_list), keeps the latest from each - they also come unasked
/// when an item is added - and merges them newest first. Marks (read, archive) go to the item's own
/// device, which answers with its list as it then stands.
/// </summary>
public sealed class DirectorInboxClient : IDisposable
{
    private readonly IDirectorTransport _client;
    private readonly object _gate = new();
    private readonly Dictionary<string, DirectorInboxBody> _byDevice = new(StringComparer.Ordinal);

    public DirectorInboxClient(IDirectorTransport client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _client.EnvelopeReceived += OnEnvelopeReceived;
        _client.StatusChanged += OnStatusChanged;
        _client.TopologyChanged += OnTopologyChanged;
    }

    /// <summary>The merged list changed.</summary>
    public event Action? Changed;

    /// <summary>A complete snapshot from one device, including an empty inbox.</summary>
    public event Action<string, IReadOnlyList<DirectorInboxEntry>>? SnapshotReceived;

    /// <summary>Every device's items, newest first.</summary>
    public IReadOnlyList<DirectorInboxItem> Items
    {
        get
        {
            List<KeyValuePair<string, DirectorInboxBody>> lists;
            lock (_gate)
            {
                lists = _byDevice.ToList();
            }

            return lists
                .SelectMany(pair => pair.Value.Items.Select(entry => new DirectorInboxItem
                {
                    DeviceId = pair.Key,
                    DeviceName = DeviceName(pair.Key),
                    Entry = entry
                }))
                .OrderByDescending(item => item.CreatedUtc)
                .ToList();
        }
    }

    /// <summary>Unread items across every device.</summary>
    public int Unread
    {
        get
        {
            lock (_gate)
            {
                return _byDevice.Values.Sum(body => body.Unread);
            }
        }
    }

    /// <summary>Asks every device that hosts a Director for its Inbox.</summary>
    public async Task RequestAsync()
    {
        if (!_client.IsConnected)
        {
            AutomatonDebug.LogInfo("DirectorInboxClient.RequestAsync: not connected yet");
            return;
        }

        var hosts = _client.Devices
            .Where(d => d.Capabilities != null && d.Capabilities.Contains(DirectorProtocol.Capability, StringComparer.OrdinalIgnoreCase))
            .ToList();
        AutomatonDebug.LogInfo($"DirectorInboxClient.RequestAsync: asking {hosts.Count} device(s) for their Inbox");
        foreach (var host in hosts)
        {
            try
            {
                await _client.SendAsync(DirectorInboxMessageTypes.ListRequest, new { }, host.DeviceId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"DirectorInboxClient.RequestAsync: asking '{host.DeviceName}' failed: {ex.Message}");
            }
        }
    }

    /// <summary>Marks an item read, or archives it, on its own device.</summary>
    public async Task MarkAsync(DirectorInboxItem item, string action)
    {
        if (item == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"DirectorInboxClient.MarkAsync: {action} '{item.Entry.Title}' ({item.Entry.Id}) on {item.DeviceName}");
        try
        {
            await _client.SendAsync(
                DirectorInboxMessageTypes.Mark,
                new DirectorInboxMarkBody { Id = item.Entry.Id, Action = action },
                item.DeviceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorInboxClient.MarkAsync: could not send: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _client.EnvelopeReceived -= OnEnvelopeReceived;
        _client.StatusChanged -= OnStatusChanged;
        _client.TopologyChanged -= OnTopologyChanged;
    }

    /// <summary>
    /// Connected comes before the list of devices does, so the first ask reaches nobody; a device that
    /// hosts a Director and has not sent its Inbox yet is asked when it appears.
    /// </summary>
    private void OnTopologyChanged(IReadOnlyList<ConnectedDeviceInfo> devices)
    {
        bool unheard;
        lock (_gate)
        {
            unheard = (devices ?? [])
                .Where(d => d.Capabilities != null && d.Capabilities.Contains(DirectorProtocol.Capability, StringComparer.OrdinalIgnoreCase))
                .Any(d => !_byDevice.ContainsKey(d.DeviceId));
        }

        if (unheard)
        {
            AutomatonDebug.LogInfo("DirectorInboxClient.OnTopologyChanged: a device has not sent its Inbox yet; asking");
            _ = RequestAsync();
        }
    }

    private void OnStatusChanged(DirectorConnectionState state, string message)
    {
        if (state == DirectorConnectionState.Connected)
        {
            _ = RequestAsync();
        }
    }

    private void OnEnvelopeReceived(ConnectionEnvelope envelope)
    {
        if (envelope?.Type != DirectorInboxMessageTypes.Inbox || string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            return;
        }

        try
        {
            var body = ConnectionMessageSerializer.DeserializeBody<DirectorInboxBody>(envelope) ?? new DirectorInboxBody();
            lock (_gate)
            {
                _byDevice[envelope.SourceDeviceId] = body;
            }

            AutomatonDebug.LogInfo($"DirectorInboxClient: '{DeviceName(envelope.SourceDeviceId)}' has {body.Items.Count} item(s), {body.Unread} unread");
            Changed?.Invoke();
            SnapshotReceived?.Invoke(envelope.SourceDeviceId, body.Items);
        }
        catch (Exception ex)
        {
            // Never into the connection's receive loop.
            AutomatonDebug.LogError($"DirectorInboxClient.OnEnvelopeReceived: {envelope.Id} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private string DeviceName(string deviceId) =>
        _client.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal))?.DeviceName is { Length: > 0 } name
            ? name
            : deviceId;
}
