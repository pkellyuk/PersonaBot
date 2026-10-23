using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Answers a Director client's "send me your chats" (director_chat_trees, XADVPS.md §2) with this
/// device's projects and chats (director_chat_tree) - the same snapshot tree_snapshot carries when
/// they change. Listens on every Director transport the device has, whether or not its Director
/// is running.
/// </summary>
public sealed class DirectorChatTreeHost
{
    private readonly object _gate = new();
    private readonly List<IDirectorRemoteTransport> _transports = new();
    private long _sequence;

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
        AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.AddTransport: listening on {transport.GetType().Name}");
    }

    private void OnMessage(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        if (envelope?.Type != DirectorChatMessageTypes.TreesRequest)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            AutomatonDebug.LogWarning("[CHATTREE] DirectorChatTreeHost.OnMessage: a request with no source device; dropped");
            return;
        }

        _ = Task.Run(() => AnswerAsync(transport, envelope));
    }

    private async Task AnswerAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.AnswerAsync: Entry - {envelope.SourceDeviceId} asks for this device's chats");
        try
        {
            var snapshot = RemoteSessionService.BuildCurrentTreeSnapshot();
            var body = new { sequence = Interlocked.Increment(ref _sequence), snapshot };
            await transport.SendAsync(DirectorChatMessageTypes.Tree, body, envelope.SourceDeviceId, envelope.Id);
            AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.AnswerAsync: Exit - sent {snapshot.Projects.Count} project(s), {snapshot.Threads.Count} chat(s)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CHATTREE] DirectorChatTreeHost.AnswerAsync: could not answer {envelope.SourceDeviceId}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
