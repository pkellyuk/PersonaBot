using Automaton.Core.Models;
using Automaton.Core.Services;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly HashSet<Guid> _companionMessages = [];
    private readonly Queue<Guid> _companionMessageOrder = new();
    private readonly Dictionary<string, long> _companionStreaming = new(StringComparer.Ordinal);

    public CompanionMachine? CompanionMachineInfo() => _machine is { } machine
        ? new(machine.Id, machine.Name, MachineState, _vm?.CpuCount, _vm?.MemoryMb,
            _vm is { } vm ? $"{vm.ScreenBounds.Width} × {vm.ScreenBounds.Height}" : null)
        : null;

    public IReadOnlyList<CompanionChat> CompanionChats()
    {
        if (_machine == null || _personas == null) return [];
        return Household.SelectMany(persona =>
        {
            var project = CompanionProjectId(persona);
            return ChatStore.ListExisting(project).Select(chat =>
            {
                var run = CompanionRun(project, chat.Id);
                return new CompanionChat(new(_machine.Id, persona.Id, chat.Id), _machine.Name, persona.Name, chat.Title,
                    persona.Colour, chat.Updated, run == null ? null : RunStatus(run).Label, chat.Pinned);
            });
        }).ToArray();
    }

    public CompanionReply CompanionHistory(CompanionChatKey key, int? before, bool streamReplies = false)
    {
        var project = ExistingCompanionProject(key);
        var run = CompanionRun(project, key.ChatId);
        var wantsStream = streamReplies && !before.HasValue;
        if (wantsStream) NoteCompanionStreaming(key.ChatId, run);
        var open = IsCompanionChatOpen(project, key.ChatId);
        var entries = run is { InBackground: true } ? run.Entries : open ? _entries : null;
        var queue = before.HasValue ? null : CompanionQueue(key.ChatId, open, run);
        if (entries == null) return ChatStore.ReadCompanionHistory(key.ChatId, before) with
        {
            Queue = queue, SupportsChatCommands = true, HumanSpeech = UsesHumanSpeech, SupportsQueueImmediate = true
        };
        var end = Math.Clamp(before ?? entries.Count, 0, entries.Count);
        var start = Math.Max(0, end - 40);
        return new(Messages: entries.Skip(start).Take(end - start)
            .Select((entry, index) => new CompanionMessage(entry.Role,
                entry.Text.Length > CompanionMessage.MaxTextLength ? entry.Text[..CompanionMessage.MaxTextLength] + "…" : entry.Text, entry.Time,
                entry.Image is { Length: > 0 and <= CompanionMessage.MaxImageBytes } ? start + index : null))
            .ToArray(), RunStatus: run == null ? null : RunStatus(run).Label, Earlier: start > 0 ? start : null, Queue: queue,
            SupportsChatCommands: true, Activity: run?.Activity, HumanSpeech: UsesHumanSpeech, SupportsQueueImmediate: true,
            PartialReply: wantsStream && run is { Cancel.IsCancellationRequested: false, Chat.Control.IsPaused: false }
                ? run.Chat.PartialReply : null);
    }

    private void NoteCompanionStreaming(string chatId, ChatRun? run = null)
    {
        var now = Environment.TickCount64;
        foreach (var id in _companionStreaming.Where(item => now >= item.Value).Select(item => item.Key).ToArray())
            _companionStreaming.Remove(id);
        // The phone renews the request with its history poll. A closed or offline viewer stops requesting it.
        var expires = now + 10_000;
        _companionStreaming[chatId] = expires;
        run?.StreamRepliesUntil(expires);
    }

    public async Task<CompanionReply> CompanionSpokenReplyAsync(CompanionChatKey key, DateTimeOffset time, CancellationToken token)
    {
        var project = ExistingCompanionProject(key);
        if (_preview) return new();
        var run = CompanionRun(project, key.ChatId);
        var entries = run is { InBackground: true } ? run.Entries : IsCompanionChatOpen(project, key.ChatId) ? _entries : null;
        var reply = entries == null ? ChatStore.ReadCompanionBotReply(key.ChatId, time) :
            entries.LastOrDefault(entry => entry.Role == "PersonaBot" && entry.Time == time)?.Text;
        return new(SpokenReply: reply == null ? null : await ReplySpeech.SummarizeAsync(_settings, reply, token));
    }

    public CompanionChat CreateCompanionChat(string machineId, string personaId, Guid requestId)
    {
        if (_closing || _vmChanging || _switchingChat)
            throw new InvalidOperationException(Loc.Text("This VM is busy changing state."));
        var machine = _machine ?? throw new InvalidOperationException(Loc.Text("Open this VM on the PC first."));
        var key = new CompanionChatKey(machineId, personaId, requestId.ToString("N"));
        var persona = CompanionPersona(key);
        var project = CompanionProjectId(persona);
        var chat = ChatStore.CreateFromCompanion(project, _machineTabs ? $"{persona.Name} · {machine.Name}" : persona.Name, requestId);
        if (_chatStore?.ProjectId == project) RefreshChatList();
        var run = CompanionRun(project, chat.Id);
        return new(key, machine.Name, persona.Name, chat.Title, persona.Colour, chat.Updated,
            run == null ? null : RunStatus(run).Label, chat.Pinned);
    }

    public CompanionReply CancelCompanionQueueItem(CompanionChatKey key, string id)
    {
        if (_switchingChat || _vmChanging || _closing)
            throw new InvalidOperationException(Loc.Text("The PC is switching chats or VMs. Try again."));
        var project = ExistingCompanionProject(key);
        var run = CompanionRun(project, key.ChatId);
        var open = IsCompanionChatOpen(project, key.ChatId);
        bool removed;
        if (run is { InBackground: true })
            removed = run.Queue?.RemoveAll(item => item.Id == id) > 0;
        else if (open)
        {
            removed = _queue.Cancel(id);
            if (removed) SaveQueueQuietly();
        }
        else removed = ChatStore.CancelCompanionQueueItem(key.ChatId, id);
        return new(Error: removed ? null : Loc.Text("That message is no longer waiting in the queue."),
            Queue: CompanionQueue(key.ChatId, open, run));
    }

    public async Task<CompanionReply> MakeCompanionQueueItemImmediateAsync(CompanionChatKey key, string id,
        CancellationToken token)
    {
        var project = ExistingCompanionProject(key);
        if (!CompanionQueue(key.ChatId, IsCompanionChatOpen(project, key.ChatId), CompanionRun(project, key.ChatId))
            .Any(item => item.Id == id))
            return new(Error: Loc.Text("That message is no longer waiting in the queue."));

        await OpenCompanionChatAsync(key, token);
        var started = StartQueuedImmediately(id);
        return new(Error: started == null ? Loc.Text("That message is no longer waiting in the queue.") : null,
            Queue: CompanionQueue(key.ChatId, open: true, CompanionRun(project, key.ChatId)));
    }

    private IReadOnlyList<CompanionQueuedMessage> CompanionQueue(string chatId, bool open, ChatRun? run)
    {
        IReadOnlyList<QueuedMessage>? queue = run is { InBackground: true } ? run.Queue ?? [] : open ? _queue.Snapshot() : null;
        return queue == null ? ChatStore.ReadCompanionQueue(chatId) : queue.Select(item => new CompanionQueuedMessage(
            item.Id, ChatQueue.Preview(item.Text, 110), item.Image != null || item.Files is { Count: > 0 })).ToArray();
    }

    public byte[]? CompanionMessageImage(CompanionChatKey key, int position, DateTimeOffset time)
    {
        var project = ExistingCompanionProject(key);
        var run = CompanionRun(project, key.ChatId);
        var entries = run is { InBackground: true } ? run.Entries : IsCompanionChatOpen(project, key.ChatId) ? _entries : null;
        if (entries == null) return ChatStore.ReadCompanionImage(key.ChatId, position, time);
        if (position < 0 || position >= entries.Count || entries[position].Time != time) return null;
        return entries[position].Image is { Length: > 0 and <= CompanionMessage.MaxImageBytes } image ? image : null;
    }

    public async Task SendFromCompanionAsync(CompanionChatKey key, string text, Guid messageId, CancellationToken token,
        CompanionUpload? upload = null, bool fromVoice = false, bool streamReplies = false)
    {
        if (_companionMessages.Contains(messageId)) return;
        ChatAttachment? attachment = null;
        if (upload != null)
        {
            if (upload.Name is not { Length: > 0 and <= 160 } name || string.IsNullOrWhiteSpace(name) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\') ||
                name is "." or ".." || upload.Data is not { Length: > 0 and <= CompanionUpload.MaximumBytes })
                throw new InvalidOperationException(Loc.Text("The attachment has an invalid name or is over 3 MB."));
            attachment = await Task.Run(() => AttachmentPreparer.Prepare(name, upload.Data), token);
            if (attachment.Error is { Length: > 0 } error) throw new InvalidOperationException(error);
        }
        await OpenCompanionChatAsync(key, token);
        if (_companionMessages.Contains(messageId)) return;
        if (streamReplies) NoteCompanionStreaming(key.ChatId, _current);
        RememberCompanionMessage(messageId);
        var files = attachment == null ? null : new[] { attachment };
        if (_run != null) _queue.Enqueue(text, files: files);
        else _ = StartRunAsync(text, null, files, fromVoice: fromVoice);
    }

    private async Task<ChatStore> OpenCompanionChatAsync(CompanionChatKey key, CancellationToken token)
    {
        var persona = CompanionPersona(key);
        if (!ComposerReady || _vmChanging || _pausePending) throw new InvalidOperationException(Loc.Text("This VM is busy changing state."));
        var project = ExistingCompanionProject(key);
        if (!IsCompanionChatOpen(project, key.ChatId))
        {
            if (_current is { } current && !CanRunInBackground(current, null, false))
                throw new InvalidOperationException(Loc.Text("The open chat must finish or resume before the PC can switch chats."));
            await OpenBotChatAsync(persona, key.ChatId);
        }
        token.ThrowIfCancellationRequested();
        if (!IsCompanionChatOpen(project, key.ChatId) || !ComposerReady || _chatStore == null)
            throw new InvalidOperationException(Loc.Text("The requested chat could not be opened."));
        return _chatStore;
    }

    private void RememberCompanionMessage(Guid messageId)
    {
        _companionMessages.Add(messageId);
        _companionMessageOrder.Enqueue(messageId);
        if (_companionMessageOrder.Count > 512) _companionMessages.Remove(_companionMessageOrder.Dequeue());
    }

    public void StopFromCompanion(CompanionChatKey key)
    {
        var persona = CompanionPersona(key);
        if (CompanionRun(CompanionProjectId(persona), key.ChatId) is not { } run) return;
        if (ReferenceEquals(_current, run)) StopCurrentRun();
        else StopBackground(run);
    }

    public IGuestScreen? CompanionScreen(CompanionChatKey? key)
    {
        if (_booting || _vmChanging || _closing || _vm == null) return null;
        if (key == null) return _vm;
        var persona = CompanionPersona(key);
        if (!ChatStore.ExistingChat(CompanionProjectId(persona), key.ChatId))
            throw new InvalidOperationException(Loc.Text("This chat is no longer available."));
        var account = GuestAccount.For(persona, CurrentProfile).ForChat(key.ChatId);
        if (_vm is IBotDisplayHost host && _tools?.UsesOwnScreen(account) == true) return host.FindBotDisplay(account);
        return _vm;
    }

    public CompanionScreenIdentity CompanionScreenOwner(IGuestScreen screen, CompanionChatKey? key) =>
        key != null && !ReferenceEquals(screen, _vm)
            ? new(CompanionPersona(key).Name, true)
            : new(CurrentProfile.DesktopUser, false);

    private Persona CompanionPersona(CompanionChatKey key) =>
        _machine?.Id == key.MachineId && Household.FirstOrDefault(persona => persona.Id == key.PersonaId) is { } persona
            ? persona : throw new InvalidOperationException(Loc.Text("This persona is no longer available."));

    private string CompanionProjectId(Persona persona) =>
        _machineTabs && _machine != null ? MachineSessions.ProjectId(_machine.Id, persona) : persona.ProjectId;

    private string ExistingCompanionProject(CompanionChatKey key)
    {
        var project = CompanionProjectId(CompanionPersona(key));
        if (!ChatStore.ExistingChat(project, key.ChatId))
            throw new InvalidOperationException(Loc.Text("This chat is no longer available."));
        return project;
    }

    private bool IsCompanionChatOpen(string project, string chatId) =>
        _chatStore?.ProjectId == project && _chatStore.ActiveId == chatId;

    private ChatRun? CompanionRun(string project, string chatId) =>
        LiveChatRuns().FirstOrDefault(run => run.Store.ProjectId == project && run.ChatId == chatId);
}
