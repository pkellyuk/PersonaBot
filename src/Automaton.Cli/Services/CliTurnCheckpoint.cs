using System.Diagnostics;
using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

/// <summary>Durable turn boundaries and throttled partial text, without executing recovered work.</summary>
internal sealed class CliTurnCheckpoint(CliConversationPersistence persistence, Func<ConversationState> snapshot)
{
    private readonly StringBuilder _partial = new();
    private string _assistantId = Guid.NewGuid().ToString();
    private string? _activeTool;
    private long _lastWrite;
    private int _lastLength;
    internal string AssistantId => _assistantId;

    internal void BeginResponse()
    {
        _assistantId = Guid.NewGuid().ToString();
        _partial.Clear();
        _lastLength = 0;
        Boundary();
    }

    internal void Append(string text)
    {
        _partial.Append(text);
        if (_lastLength == 0 || _partial.Length - _lastLength >= 2048 || Stopwatch.GetElapsedTime(_lastWrite).TotalMilliseconds >= 250)
            Boundary();
    }

    internal void RejectResponse() { _partial.Clear(); Boundary(); }
    internal void ResponseFinished() { Boundary(); _partial.Clear(); }
    internal void ToolStarting(string id) { _activeTool = id; Boundary(); }
    internal void ToolFinished() { _activeTool = null; Boundary(); }

    internal void Boundary()
    {
        var state = snapshot();
        state.Messages = WithPartial(state.Messages);
        persistence.Checkpoint(state, _activeTool);
        _lastWrite = Stopwatch.GetTimestamp();
        _lastLength = _partial.Length;
    }

    internal void Finish(List<Message> messages)
    {
        var saved = WithPartial(messages);
        if (saved.Count > messages.Count) messages.Add(saved[^1]);
        CliConversationPersistence.ClosePendingTools(messages, _activeTool);
    }

    private List<Message> WithPartial(List<Message> messages)
    {
        if (_partial.Length == 0 || messages.Any(message => message.Id == _assistantId)) return messages;
        return [.. messages, new Message { Id = _assistantId, Role = "assistant", Content = _partial + "\n[CLI response interrupted; incomplete]" }];
    }
}
