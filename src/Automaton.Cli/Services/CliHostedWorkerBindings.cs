using System.Runtime.CompilerServices;
using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

/// <summary>Tracks exact, bounded hosted-turn ownership; token copies share the message-list identity.</summary>
internal sealed class CliHostedWorkerBindings
{
    internal const int MaximumActive = 64;
    private readonly object _sync = new();
    private readonly ConditionalWeakTable<List<Message>, Lease> _active = new();
    private int _count;
    internal int Count { get { lock (_sync) return _count; } }

    internal IDisposable? Bind(ToolContext context, CliWorkerParent parent)
    {
        lock (_sync)
        {
            if (_count >= MaximumActive || _active.TryGetValue(context.Messages, out _)) return null;
            var copy = parent with { Configuration = parent.Configuration == null ? null : CliConfigurationEdit.Clone(parent.Configuration) };
            var lease = new Lease(this, context.Messages, context.SessionId, copy);
            _active.Add(context.Messages, lease); _count++; return lease;
        }
    }

    internal bool TryGet(ToolContext context, out CliWorkerParent parent)
    {
        lock (_sync)
        {
            if (_active.TryGetValue(context.Messages, out var lease) && lease.SessionId == context.SessionId &&
                lease.Parent.Owner.Matches(new(context.ConversationStateId ?? "", context.ProjectId)))
            { parent = lease.Parent; return true; }
            parent = null!; return false;
        }
    }

    private sealed class Lease(CliHostedWorkerBindings owner, List<Message> messages, string sessionId, CliWorkerParent parent) : IDisposable
    {
        internal string SessionId { get; } = sessionId;
        internal CliWorkerParent Parent { get; } = parent;
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (owner._active.TryGetValue(messages, out var current) && ReferenceEquals(current, this))
                { owner._active.Remove(messages); owner._count--; }
            }
        }
    }
}
