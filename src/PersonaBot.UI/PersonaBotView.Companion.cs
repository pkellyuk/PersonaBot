namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly HashSet<Guid> _companionMessages = [];
    private readonly Queue<Guid> _companionMessageOrder = new();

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

    public CompanionReply CompanionHistory(CompanionChatKey key, int? before)
    {
        var persona = CompanionPersona(key);
        var project = CompanionProjectId(persona);
        if (!ChatStore.ExistingChat(project, key.ChatId))
            throw new InvalidOperationException("This chat is no longer available.");
        var run = CompanionRun(project, key.ChatId);
        var entries = IsCompanionChatOpen(project, key.ChatId) ? _entries : run?.Entries;
        if (entries == null) return ChatStore.ReadCompanionHistory(key.ChatId, before);
        var end = Math.Clamp(before ?? entries.Count, 0, entries.Count);
        var start = Math.Max(0, end - 40);
        return new(Messages: entries.Skip(start).Take(end - start)
            .Select(entry => new CompanionMessage(entry.Role, entry.Text.Length > 12_000 ? entry.Text[..12_000] + "…" : entry.Text, entry.Time))
            .ToArray(), RunStatus: run == null ? null : RunStatus(run).Label, Earlier: start > 0 ? start : null);
    }

    public async Task SendFromCompanionAsync(CompanionChatKey key, string text, Guid messageId, CancellationToken token)
    {
        var persona = CompanionPersona(key);
        if (_companionMessages.Contains(messageId)) return;
        if (!ComposerReady || _vmChanging || _pausePending) throw new InvalidOperationException("This VM is busy changing state.");
        var project = CompanionProjectId(persona);
        if (!ChatStore.ExistingChat(project, key.ChatId))
            throw new InvalidOperationException("This chat is no longer available.");
        if (!IsCompanionChatOpen(project, key.ChatId))
        {
            if (_current is { } current && !CanRunInBackground(current, null, false))
                throw new InvalidOperationException("The open chat must finish or resume before the PC can switch chats.");
            await OpenBotChatAsync(persona, key.ChatId);
        }
        token.ThrowIfCancellationRequested();
        if (_companionMessages.Contains(messageId)) return;
        if (!IsCompanionChatOpen(project, key.ChatId) || !ComposerReady)
            throw new InvalidOperationException("The requested chat could not be opened.");
        _companionMessages.Add(messageId);
        _companionMessageOrder.Enqueue(messageId);
        if (_companionMessageOrder.Count > 512) _companionMessages.Remove(_companionMessageOrder.Dequeue());
        if (_run != null) _queue.Enqueue(text);
        else _ = StartRunAsync(text, null);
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
            throw new InvalidOperationException("This chat is no longer available.");
        var account = GuestAccount.For(persona, CurrentProfile).ForChat(key.ChatId);
        if (_vm is IBotDisplayHost host && _tools?.UsesOwnScreen(account) == true) return host.FindBotDisplay(account);
        return _vm;
    }

    private Persona CompanionPersona(CompanionChatKey key) =>
        _machine?.Id == key.MachineId && Household.FirstOrDefault(persona => persona.Id == key.PersonaId) is { } persona
            ? persona : throw new InvalidOperationException("This persona is no longer available.");

    private string CompanionProjectId(Persona persona) =>
        _machineTabs && _machine != null ? MachineSessions.ProjectId(_machine.Id, persona) : persona.ProjectId;

    private bool IsCompanionChatOpen(string project, string chatId) =>
        _chatStore?.ProjectId == project && _chatStore.ActiveId == chatId;

    private ChatRun? CompanionRun(string project, string chatId) =>
        LiveChatRuns().FirstOrDefault(run => run.Store.ProjectId == project && run.ChatId == chatId);
}
