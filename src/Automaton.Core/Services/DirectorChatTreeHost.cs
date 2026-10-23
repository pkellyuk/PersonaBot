using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Answers a Director client's "send me your chats" (director_chat_trees, XADVPS.md §2) with this
/// device's projects and chats (director_chat_tree) - the same snapshot tree_snapshot carries when
/// they change - and its "make me a new chat" (director_chat_new, §2.2) with the chat made in the
/// client's own "Phone - &lt;name&gt;" project (director_chat_created). Listens on every Director
/// transport the device has, whether or not its Director is running.
/// </summary>
public sealed class DirectorChatTreeHost
{
    private readonly object _gate = new();
    private readonly List<IDirectorRemoteTransport> _transports = new();
    private long _sequence;

    /// <summary>
    /// Makes a chat in the project whose folder is the first argument (made the first time), named
    /// the second; answers with what it made. Set by the app that owns the project tree - the
    /// desktop's tree is held in memory and its next save deletes rows it does not hold, so a chat
    /// cannot just be written to the database. Null: this device cannot make chats for a client.
    /// </summary>
    public Func<string, string, Task<DirectorChatCreatedBody>>? CreateChatInFolder { get; set; }

    /// <summary>Where a client's project lives: ~/.automaton/phone/Phone - Galaxy S24.</summary>
    public static string ClientProjectFolder(string? clientName)
    {
        var name = DirectorChatNaming.ProjectName(clientName);
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return Path.Combine(AutomatonPaths.HomeDirectory, "phone", safe);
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
        AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.AddTransport: listening on {transport.GetType().Name}");
    }

    private void OnMessage(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        if (envelope?.Type != DirectorChatMessageTypes.TreesRequest && envelope?.Type != DirectorChatMessageTypes.NewChat)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            AutomatonDebug.LogWarning($"[CHATTREE] DirectorChatTreeHost.OnMessage: a {envelope.Type} with no source device; dropped");
            return;
        }

        if (envelope.Type == DirectorChatMessageTypes.NewChat)
        {
            _ = Task.Run(() => CreateAsync(transport, envelope));
            return;
        }

        _ = Task.Run(() => AnswerAsync(transport, envelope));
    }

    private async Task CreateAsync(IDirectorRemoteTransport transport, ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.CreateAsync: Entry - {envelope.SourceDeviceId} asks for a new chat");
        DirectorChatCreatedBody answer;
        try
        {
            var body = ConnectionMessageSerializer.DeserializeBody<DirectorChatNewBody>(envelope);
            var create = CreateChatInFolder;
            if (body == null)
            {
                answer = new DirectorChatCreatedBody { Ok = false, Error = "The request was unreadable." };
            }
            else if (create == null)
            {
                answer = new DirectorChatCreatedBody { Ok = false, Error = "This device cannot make chats for a client." };
            }
            else
            {
                var folder = ClientProjectFolder(body.ClientName);
                var name = DirectorChatNaming.ThreadName(body.FirstMessage);
                AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.CreateAsync: '{name}' for '{body.ClientName}' in '{folder}'");
                answer = await create(folder, name).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CHATTREE] DirectorChatTreeHost.CreateAsync: could not make the chat: {ex.GetType().Name}: {ex.Message}");
            answer = new DirectorChatCreatedBody { Ok = false, Error = ex.Message };
        }

        try
        {
            await transport.SendAsync(DirectorChatMessageTypes.Created, answer, envelope.SourceDeviceId, envelope.Id);
            AutomatonDebug.Log($"[CHATTREE] DirectorChatTreeHost.CreateAsync: Exit - ok={answer.Ok}, chat='{answer.Name}' ({answer.ThreadId}) in '{answer.ProjectName}', error='{answer.Error}'");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CHATTREE] DirectorChatTreeHost.CreateAsync: could not answer {envelope.SourceDeviceId}: {ex.GetType().Name}: {ex.Message}");
        }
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
