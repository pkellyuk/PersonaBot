using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// One request to change a chat's settings: only the fields that were sent. A null field means
/// "leave it as it is", the same contract <see cref="SessionInputBody"/> already has on the wire.
/// </summary>
public sealed class ConversationSettingsChange
{
    public bool? UseRolesEnabled { get; set; }

    public bool? ShowThinkingEnabled { get; set; }

    public bool? ShowToolCallsEnabled { get; set; }

    // Sent by the desktop but never applied by the host, before this change as after it. They
    // are carried only so a change made of nothing else is not mistaken for an empty one.
    public bool? CollapseThinkingEnabled { get; set; }

    public bool? CollapseToolCallsEnabled { get; set; }

    public string? SelectedProviderKey { get; set; }

    public string? SelectedModelId { get; set; }

    public string? ReasoningEffort { get; set; }

    public string? Verbosity { get; set; }

    public string? SystemPrompt { get; set; }

    public bool IsEmpty =>
        UseRolesEnabled is null &&
        ShowThinkingEnabled is null &&
        ShowToolCallsEnabled is null &&
        CollapseThinkingEnabled is null &&
        CollapseToolCallsEnabled is null &&
        SelectedProviderKey is null &&
        SelectedModelId is null &&
        ReasoningEffort is null &&
        Verbosity is null &&
        SystemPrompt is null;

    public static ConversationSettingsChange FromInput(SessionInputBody input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new ConversationSettingsChange
        {
            UseRolesEnabled = input.UseRolesEnabled,
            ShowThinkingEnabled = input.ShowThinkingEnabled,
            ShowToolCallsEnabled = input.ShowToolCallsEnabled,
            CollapseThinkingEnabled = input.CollapseThinkingEnabled,
            CollapseToolCallsEnabled = input.CollapseToolCallsEnabled,
            SelectedProviderKey = input.SelectedProviderKey,
            SelectedModelId = input.SelectedModelId,
            ReasoningEffort = input.ReasoningEffort,
            Verbosity = input.Verbosity,
            SystemPrompt = input.SystemPrompt
        };
    }

    /// <summary>A copy of this change with every field <paramref name="newer"/> sets taken from it.</summary>
    public ConversationSettingsChange OverlaidWith(ConversationSettingsChange newer)
    {
        ArgumentNullException.ThrowIfNull(newer);
        return new ConversationSettingsChange
        {
            UseRolesEnabled = newer.UseRolesEnabled ?? UseRolesEnabled,
            ShowThinkingEnabled = newer.ShowThinkingEnabled ?? ShowThinkingEnabled,
            ShowToolCallsEnabled = newer.ShowToolCallsEnabled ?? ShowToolCallsEnabled,
            CollapseThinkingEnabled = newer.CollapseThinkingEnabled ?? CollapseThinkingEnabled,
            CollapseToolCallsEnabled = newer.CollapseToolCallsEnabled ?? CollapseToolCallsEnabled,
            SelectedProviderKey = newer.SelectedProviderKey ?? SelectedProviderKey,
            SelectedModelId = newer.SelectedModelId ?? SelectedModelId,
            ReasoningEffort = newer.ReasoningEffort ?? ReasoningEffort,
            Verbosity = newer.Verbosity ?? Verbosity,
            SystemPrompt = newer.SystemPrompt ?? SystemPrompt
        };
    }

    /// <summary>A copy of this change without the fields <paramref name="newer"/> sets; null when nothing is left.</summary>
    public ConversationSettingsChange? Without(ConversationSettingsChange newer)
    {
        ArgumentNullException.ThrowIfNull(newer);
        var left = new ConversationSettingsChange
        {
            UseRolesEnabled = newer.UseRolesEnabled is null ? UseRolesEnabled : null,
            ShowThinkingEnabled = newer.ShowThinkingEnabled is null ? ShowThinkingEnabled : null,
            ShowToolCallsEnabled = newer.ShowToolCallsEnabled is null ? ShowToolCallsEnabled : null,
            CollapseThinkingEnabled = newer.CollapseThinkingEnabled is null ? CollapseThinkingEnabled : null,
            CollapseToolCallsEnabled = newer.CollapseToolCallsEnabled is null ? CollapseToolCallsEnabled : null,
            SelectedProviderKey = newer.SelectedProviderKey is null ? SelectedProviderKey : null,
            SelectedModelId = newer.SelectedModelId is null ? SelectedModelId : null,
            ReasoningEffort = newer.ReasoningEffort is null ? ReasoningEffort : null,
            Verbosity = newer.Verbosity is null ? Verbosity : null,
            SystemPrompt = newer.SystemPrompt is null ? SystemPrompt : null
        };
        return left.IsEmpty ? null : left;
    }

    /// <summary>
    /// Writes the change onto a loaded state, exactly as the host's configure request always has:
    /// blank strings clear a choice, the collapse flags are not applied, and a new system prompt
    /// keeps the compaction summary the old one carried.
    /// </summary>
    public void ApplyTo(ConversationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Messages ??= [];

        if (UseRolesEnabled.HasValue)
        {
            state.UseRolesEnabled = UseRolesEnabled.Value;
        }

        if (ShowThinkingEnabled.HasValue)
        {
            state.ShowThinkingEnabled = ShowThinkingEnabled.Value;
        }

        if (ShowToolCallsEnabled.HasValue)
        {
            state.ShowToolCallsEnabled = ShowToolCallsEnabled.Value;
        }

        if (SelectedProviderKey != null)
        {
            state.SelectedProviderKey = string.IsNullOrWhiteSpace(SelectedProviderKey) ? null : SelectedProviderKey.Trim();
        }

        if (SelectedModelId != null)
        {
            state.SelectedModelId = string.IsNullOrWhiteSpace(SelectedModelId) ? null : SelectedModelId.Trim();
        }

        if (ReasoningEffort != null)
        {
            state.ReasoningEffort = string.IsNullOrWhiteSpace(ReasoningEffort) ? null : ReasoningEffort.Trim().ToLowerInvariant();
        }

        if (Verbosity != null)
        {
            state.Verbosity = ResponseVerbosity.Normalize(Verbosity);
        }

        if (SystemPrompt != null)
        {
            UpsertSystemPrompt(state.Messages, SystemPrompt);
        }
    }

    /// <summary>
    /// Shows the change on a transcript built from the saved state, so a peer reading the chat while
    /// the change waits for the turn sees the value it chose rather than the one about to be replaced.
    /// </summary>
    public void OverlayOn(RemoteConversationTranscript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var preview = new ConversationState
        {
            UseRolesEnabled = transcript.UseRolesEnabled,
            ShowThinkingEnabled = transcript.ShowThinkingEnabled,
            ShowToolCallsEnabled = transcript.ShowToolCallsEnabled,
            SelectedProviderKey = transcript.SelectedProviderKey,
            SelectedModelId = transcript.SelectedModelId,
            ReasoningEffort = transcript.ReasoningEffort,
            Verbosity = transcript.Verbosity
        };
        // A copy without the system prompt: the transcript does not carry one.
        var settingsOnly = OverlaidWith(new ConversationSettingsChange());
        settingsOnly.SystemPrompt = null;
        settingsOnly.ApplyTo(preview);

        transcript.UseRolesEnabled = preview.UseRolesEnabled;
        transcript.ShowThinkingEnabled = preview.ShowThinkingEnabled;
        transcript.ShowToolCallsEnabled = preview.ShowToolCallsEnabled;
        transcript.SelectedProviderKey = preview.SelectedProviderKey;
        transcript.SelectedModelId = preview.SelectedModelId;
        transcript.ReasoningEffort = preview.ReasoningEffort;
        transcript.Verbosity = preview.Verbosity;
    }

    public override string ToString()
    {
        var fields = new List<string>();
        if (UseRolesEnabled.HasValue) fields.Add($"useRoles={UseRolesEnabled}");
        if (ShowThinkingEnabled.HasValue) fields.Add($"showThinking={ShowThinkingEnabled}");
        if (ShowToolCallsEnabled.HasValue) fields.Add($"showToolCalls={ShowToolCallsEnabled}");
        if (CollapseThinkingEnabled.HasValue) fields.Add($"collapseThinking={CollapseThinkingEnabled}");
        if (CollapseToolCallsEnabled.HasValue) fields.Add($"collapseToolCalls={CollapseToolCallsEnabled}");
        if (SelectedProviderKey != null) fields.Add($"provider='{SelectedProviderKey}'");
        if (SelectedModelId != null) fields.Add($"model='{SelectedModelId}'");
        if (ReasoningEffort != null) fields.Add($"effort='{ReasoningEffort}'");
        if (Verbosity != null) fields.Add($"verbosity='{Verbosity}'");
        if (SystemPrompt != null) fields.Add($"systemPromptChars={SystemPrompt.Length}");
        return fields.Count == 0 ? "(nothing)" : string.Join(' ', fields);
    }

    private static void UpsertSystemPrompt(List<Message> messages, string systemPrompt)
    {
        // The compaction summary is merged into the system message, and this runs on every
        // send. Replacing the message outright deleted the summary a turn after it was
        // written; it is carried onto the new prompt instead.
        var replaced = messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(message => message.Content)
            .ToList();
        var content = CompressionSupport.AdoptSummary(systemPrompt, replaced);
        if (replaced.Any(text => CompressionSupport.ExtractSummaryBlock(text) != null))
        {
            AutomatonDebug.Log("ConversationSettingsChange.UpsertSystemPrompt: carried the compaction summary onto the new system prompt");
        }

        messages.RemoveAll(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        messages.Insert(0, new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "system",
            Content = content
        });
    }
}

/// <summary>
/// Settings changes that arrived while a turn owned the chat. A turn holds the whole state in memory
/// and saves it when it ends, so writing a change to disk mid-turn was overwritten by that save, and
/// refusing it (the first attempt at a fix) lost it just the same, because the desktop does not retry.
/// A change made mid-turn is held here instead: the turn writes it into its own final save, and
/// whatever no turn picks up is written as soon as the chat's gate is free.
/// </summary>
public static class ConversationSettingsDuringTurn
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, ConversationSettingsChange> Pending = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Waiting = new(StringComparer.Ordinal);

    /// <summary>
    /// Holds a change for the turn to save. Returns true when nothing is yet waiting to write held
    /// changes for this chat, so the caller should start that writer.
    /// </summary>
    public static bool Hold(string stateId, ConversationSettingsChange change)
    {
        if (string.IsNullOrWhiteSpace(stateId)) throw new ArgumentException("stateId is required", nameof(stateId));
        ArgumentNullException.ThrowIfNull(change);

        lock (Sync)
        {
            Pending[stateId] = Pending.TryGetValue(stateId, out var earlier) ? earlier.OverlaidWith(change) : change;
            var startWriter = Waiting.Add(stateId);
            AutomatonDebug.Log($"ConversationSettingsDuringTurn.Hold: stateId='{stateId}' held={Pending[stateId]} startWriter={startWriter}");
            return startWriter;
        }
    }

    /// <summary>
    /// Puts back a change that was taken but could not be saved, under anything held since. With
    /// <paramref name="callerStartsWriter"/> the caller is told (true) to start a writer when none is
    /// waiting; without it the change simply waits for the next turn's save or the next writer.
    /// </summary>
    public static bool Restore(string stateId, ConversationSettingsChange change, bool callerStartsWriter = true)
    {
        if (string.IsNullOrWhiteSpace(stateId)) throw new ArgumentException("stateId is required", nameof(stateId));
        ArgumentNullException.ThrowIfNull(change);

        lock (Sync)
        {
            Pending[stateId] = Pending.TryGetValue(stateId, out var later) ? change.OverlaidWith(later) : change;
            var startWriter = callerStartsWriter ? Waiting.Add(stateId) : !Waiting.Contains(stateId);
            AutomatonDebug.LogWarning($"ConversationSettingsDuringTurn.Restore: stateId='{stateId}' held={Pending[stateId]} startWriter={startWriter}");
            return startWriter;
        }
    }

    /// <summary>Removes and returns what is held for the chat, or null when nothing is.</summary>
    public static ConversationSettingsChange? Take(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        lock (Sync)
        {
            if (!Pending.Remove(stateId, out var change))
            {
                return null;
            }

            AutomatonDebug.Log($"ConversationSettingsDuringTurn.Take: stateId='{stateId}' took={change}");
            return change;
        }
    }

    /// <summary>
    /// Called by the writer once it owns the chat: it stops being the chat's writer and takes what
    /// is held, in one step, so a change held after this starts a new writer rather than being missed.
    /// </summary>
    public static ConversationSettingsChange? TakeAsWriter(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        lock (Sync)
        {
            Waiting.Remove(stateId);
            Pending.Remove(stateId, out var change);
            AutomatonDebug.Log($"ConversationSettingsDuringTurn.TakeAsWriter: stateId='{stateId}' took={(change == null ? "(nothing, a turn saved it)" : change.ToString())}");
            return change;
        }
    }

    /// <summary>What is held for the chat, without taking it.</summary>
    public static ConversationSettingsChange? Peek(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        lock (Sync)
        {
            return Pending.TryGetValue(stateId, out var change) ? change : null;
        }
    }

    /// <summary>
    /// A send carries the sender's current settings and is newer than anything held, so the fields
    /// it sets are dropped from what is held; an older hold must not land on top of them later.
    /// </summary>
    public static void Supersede(string stateId, ConversationSettingsChange newer)
    {
        if (string.IsNullOrWhiteSpace(stateId) || newer == null || newer.IsEmpty)
        {
            return;
        }

        lock (Sync)
        {
            if (!Pending.TryGetValue(stateId, out var held))
            {
                return;
            }

            var left = held.Without(newer);
            if (left == null)
            {
                Pending.Remove(stateId);
            }
            else
            {
                Pending[stateId] = left;
            }

            AutomatonDebug.Log($"ConversationSettingsDuringTurn.Supersede: stateId='{stateId}' newer={newer} stillHeld={(left == null ? "(nothing)" : left.ToString())}");
        }
    }
}
