using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.Goals;

namespace Automaton.Core.Services.RequestContext;

/// <summary>
/// Supplies text that belongs in one outgoing model request and nowhere else. It is rebuilt
/// for every request, never stored with the conversation, never indexed, and so never lost to
/// compaction - because it was never in the chat to begin with. See GOALSUPDATE.md §7.2.
/// </summary>
public interface IRequestContextProvider
{
    /// <summary>
    /// The text for this request, or null for none. <paramref name="toolIds"/> is the tool
    /// list actually being sent, so the text can avoid naming a tool this chat lacks.
    /// Must not throw for ordinary failures: a request is worth more than its decoration.
    /// </summary>
    string? BuildTransientContext(ToolContext context, IReadOnlyCollection<string> toolIds);
}

/// <summary>
/// The chat's reply length (terse / verbose) as one instruction on each request. Nothing for
/// normal, so a chat that never touched the control sends what it always did.
/// </summary>
public sealed class VerbosityContextProvider : IRequestContextProvider
{
    public string? BuildTransientContext(ToolContext context, IReadOnlyCollection<string> toolIds)
    {
        if (context == null)
        {
            return null;
        }

        var instruction = Automaton.Core.Models.ResponseVerbosity.InstructionFor(context.ResponseVerbosity);
        if (instruction != null)
        {
            AutomatonDebug.Log($"VerbosityContextProvider.BuildTransientContext: chat {context.SessionId} replies {Automaton.Core.Models.ResponseVerbosity.Normalize(context.ResponseVerbosity)}");
        }

        return instruction;
    }
}

/// <summary>
/// The registered providers, and the one rule for where their text goes in a request.
/// </summary>
public static class RequestContextProviders
{
    private static readonly object Lock = new();
    private static List<IRequestContextProvider> _providers = Defaults();

    private static List<IRequestContextProvider> Defaults()
    {
        return new List<IRequestContextProvider> { new GoalDigestProvider(), new TaskLists.TaskListContextProvider(), new VerbosityContextProvider(), new GuestContextProvider() };
    }

    /// <summary>Replaces the provider list. Pass null to restore the default.</summary>
    public static void Use(IEnumerable<IRequestContextProvider>? providers)
    {
        lock (Lock)
        {
            _providers = providers == null
                ? Defaults()
                : providers.Where(provider => provider != null).ToList();
        }
    }

    /// <summary>
    /// The messages to send for this request: the conversation's own, with the transient
    /// context attached. Returns the same list when there is nothing to attach. The
    /// conversation's messages are never modified.
    /// </summary>
    public static List<Message> Apply(ToolContext context, IReadOnlyCollection<string> toolIds)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var messages = context.Messages ?? new List<Message>();
        var text = Build(context, toolIds ?? Array.Empty<string>());
        if (string.IsNullOrWhiteSpace(text))
        {
            return messages;
        }

        return Attach(messages, text!);
    }

    public static string? Build(ToolContext context, IReadOnlyCollection<string> toolIds)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        List<IRequestContextProvider> providers;
        lock (Lock)
        {
            providers = _providers.ToList();
        }

        var combined = new StringBuilder();
        foreach (var provider in providers)
        {
            // A guest's turn gets only what is safe for a guest to have shaped their reply:
            // the goal digest and task list describe the owner's work and are none of theirs.
            if (context.Guest != null && !IsGuestSafe(provider))
            {
                AutomatonDebug.Log($"RequestContextProviders.Build: {provider.GetType().Name} withheld from guest '{context.Guest.GuestName}'s turn");
                continue;
            }

            try
            {
                var part = provider.BuildTransientContext(context, toolIds);
                if (string.IsNullOrWhiteSpace(part))
                {
                    continue;
                }

                if (combined.Length > 0)
                {
                    combined.Append("\n\n");
                }

                combined.Append(part!.Trim());
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"RequestContextProviders.Build: {provider.GetType().Name} failed and was skipped - {ex.Message}");
            }
        }

        return combined.Length == 0 ? null : combined.ToString();
    }

    /// <summary>The providers whose text may go on a guest's turn. See GUESTS.md.</summary>
    public static bool IsGuestSafe(IRequestContextProvider provider) =>
        provider is GuestContextProvider or VerbosityContextProvider;

    /// <summary>
    /// Attaches <paramref name="text"/> to the end of the last user message, on a copy.
    ///
    /// <para>
    /// Why there and not as a trailing system message: the provider layer merges every system
    /// message into the first one, so a system block added at the tail would rewrite the head
    /// of the prompt, and a local server's prefix cache is only good up to the first byte that
    /// changed - every goal update would re-read the whole conversation. A new trailing user
    /// message would break templates that insist on alternating roles, and shifts the
    /// "last user message" index that reasoning replay depends on. Appending to the existing
    /// last user message moves no index, adds no message, leaves everything before it cached,
    /// and puts the status next to the most recent context.
    /// </para>
    /// </summary>
    public static List<Message> Attach(List<Message> messages, string text)
    {
        if (messages == null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return messages;
        }

        var copy = new List<Message>(messages);
        var lastUser = copy.FindLastIndex(message => string.Equals(message?.Role, "user", StringComparison.OrdinalIgnoreCase));

        if (lastUser < 0)
        {
            // A conversation with no user message at all (a seeded worker before its brief).
            copy.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = text });
            return copy;
        }

        var original = copy[lastUser];
        copy[lastUser] = new Message
        {
            Id = original.Id,
            Role = original.Role,
            Content = string.IsNullOrEmpty(original.Content) ? text : original.Content + "\n\n" + text,
            Parts = original.Parts,
            Attachments = original.Attachments
        };

        return copy;
    }
}
