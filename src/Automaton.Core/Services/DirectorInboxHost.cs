using System.Globalization;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// This device's Inbox for Director clients (XADVPS.md §0f): answers director_inbox_list with the
/// items not archived, carries out director_inbox_mark (read or archive) and answers with the list
/// as it then stands, and sends the list unasked to every client that has listed it when an item is
/// added, read or archived. Listens on every Director transport the device has.
/// </summary>
public sealed class DirectorInboxHost : IDisposable
{
    /// <summary>The newest this many items go to a client; an Inbox is read from the top.</summary>
    private const int MaxItems = 100;

    private readonly InboxService _inbox;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly List<IDirectorRemoteTransport> _transports = new();

    // Clients that have listed the Inbox, and the transport each came in on: told when an item is added.
    private readonly Dictionary<string, IDirectorRemoteTransport> _listeners = new(StringComparer.Ordinal);

    public DirectorInboxHost(InboxService inbox)
    {
        _inbox = inbox ?? throw new ArgumentNullException(nameof(inbox));
        SystemEvents.OnInboxItemAdded += OnItemAdded;
        SystemEvents.OnInboxStatusChanged += OnStatusChanged;
    }

    /// <summary>Listens on one more Director transport (the desktop has one as master, one as slave).</summary>
    public void AddTransport(IDirectorRemoteTransport transport)
    {
        if (transport == null)
        {
            throw new ArgumentNullException(nameof(transport));
        }

        lock (_gate)
        {
            if (_transports.Contains(transport))
            {
                return;
            }

            _transports.Add(transport);
        }

        transport.DirectorMessageReceived += (envelope, _) => OnMessage(transport, envelope);
        AutomatonDebug.Log($"[INBOX] DirectorInboxHost.AddTransport: listening on {transport.GetType().Name}");
    }

    public void Dispose()
    {
        SystemEvents.OnInboxItemAdded -= OnItemAdded;
        SystemEvents.OnInboxStatusChanged -= OnStatusChanged;
    }

    private void OnMessage(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        if (envelope?.Type != DirectorInboxMessageTypes.ListRequest && envelope?.Type != DirectorInboxMessageTypes.Mark)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            AutomatonDebug.LogWarning($"[INBOX] DirectorInboxHost.OnMessage: a {envelope.Type} with no source device; dropped");
            return;
        }

        lock (_gate)
        {
            _listeners[envelope.SourceDeviceId] = transport;
        }

        _ = Task.Run(() => HandleAsync(transport, envelope));
    }

    private async Task HandleAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"[INBOX] DirectorInboxHost.HandleAsync: Entry - {envelope.Type} from {envelope.SourceDeviceId}");
        try
        {
            if (envelope.Type == DirectorInboxMessageTypes.Mark)
            {
                var mark = ConnectionMessageSerializer.DeserializeBody<DirectorInboxMarkBody>(envelope);
                if (mark == null || string.IsNullOrWhiteSpace(mark.Id))
                {
                    AutomatonDebug.LogWarning("[INBOX] DirectorInboxHost.HandleAsync: a mark with no item; answering with the list");
                }
                else if (string.Equals(mark.Action, DirectorInboxActions.Archive, StringComparison.OrdinalIgnoreCase))
                {
                    await _inbox.ArchiveAsync(mark.Id).ConfigureAwait(false);
                    AutomatonDebug.Log($"[INBOX] DirectorInboxHost.HandleAsync: archived {mark.Id}");
                }
                else
                {
                    await _inbox.MarkReadAsync(mark.Id).ConfigureAwait(false);
                    AutomatonDebug.Log($"[INBOX] DirectorInboxHost.HandleAsync: marked {mark.Id} read");
                }
            }

            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var body = await BuildAsync().ConfigureAwait(false);
                await transport.SendAsync(DirectorInboxMessageTypes.Inbox, body, envelope.SourceDeviceId, envelope.Id).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[INBOX] DirectorInboxHost.HandleAsync: {envelope.Type} from {envelope.SourceDeviceId} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnItemAdded(InboxItem item)
    {
        OnStatusChanged();
    }

    private void OnStatusChanged()
    {
        List<KeyValuePair<string, IDirectorRemoteTransport>> listeners;
        lock (_gate)
        {
            listeners = _listeners.ToList();
        }

        AutomatonDebug.Log($"[INBOX] DirectorInboxHost: telling {listeners.Count} client(s)");
        if (listeners.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var body = await BuildAsync().ConfigureAwait(false);
                foreach (var (device, transport) in listeners)
                {
                    try
                    {
                        await transport.SendAsync(DirectorInboxMessageTypes.Inbox, body, device).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // A client that has gone is told nothing; the next list puts it right.
                        AutomatonDebug.LogWarning($"[INBOX] DirectorInboxHost.OnItemAdded: could not tell {device}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[INBOX] DirectorInboxHost.OnItemAdded: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _sendGate.Release();
            }
        });
    }

    /// <summary>The items not archived, newest first, each with the chat it came from when it has one.</summary>
    private async Task<DirectorInboxBody> BuildAsync()
    {
        var items = await _inbox.ListAsync().ConfigureAwait(false);
        var kept = items
            .Where(i => i.Status != InboxItemStatus.Archived)
            .OrderByDescending(i => i.CreatedAt)
            .Take(MaxItems)
            .ToList();

        var body = new DirectorInboxBody { Unread = kept.Count(i => i.Status == InboxItemStatus.Unread) };
        foreach (var item in kept)
        {
            var (chatId, chatName) = ChatOf(item.SourceSessionId);
            body.Items.Add(new DirectorInboxEntry
            {
                Id = item.Id,
                Title = item.Title,
                Message = item.Message,
                Options = item.Options ?? [],
                Status = item.Status.ToString(),
                CreatedAt = DateTime.SpecifyKind(item.CreatedAt, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
                ChatId = chatId,
                ChatName = chatName
            });
        }

        return body;
    }

    /// <summary>The chat (thread id and name) an item's source session is, when it is one in this device's tree.</summary>
    private static (string? ChatId, string? ChatName) ChatOf(string? sourceSessionId)
    {
        if (string.IsNullOrWhiteSpace(sourceSessionId))
        {
            return (null, null);
        }

        // A desktop chat key ("project:<id>:thread:<id>") names its thread directly.
        const string threadMarker = ":thread:";
        var marker = sourceSessionId.IndexOf(threadMarker, StringComparison.Ordinal);
        if (marker >= 0)
        {
            sourceSessionId = sourceSessionId[(marker + threadMarker.Length)..];
        }

        try
        {
            var row = ConfigDatabase.Instance.Query(
                    "SELECT Id, Name FROM Threads WHERE StateFilePath = @Source OR Id = @Source LIMIT 1",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Source", sourceSessionId))
                .FirstOrDefault();
            return (row?["Id"] as string, row?["Name"] as string);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[INBOX] DirectorInboxHost.ChatOf: '{sourceSessionId}' could not be looked up: {ex.Message}");
            return (null, null);
        }
    }
}
