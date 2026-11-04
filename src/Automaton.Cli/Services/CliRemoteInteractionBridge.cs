using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Only the foreground query's peer and request may ask the terminal for input.</summary>
internal sealed class CliRemoteInteractionBridge : IDisposable
{
    private readonly object _sync = new();
    private readonly string _localId;
    private readonly Func<string, CancellationToken, Task<bool>> _permission;
    private readonly Func<QuestionRequest, CancellationToken, Task<QuestionResponse>> _question;
    private readonly Action<string, string, bool> _replyPermission;
    private readonly Action<string, string, QuestionResponse> _replyQuestion;
    private readonly HashSet<(string, string)> _seen = [];
    private readonly Queue<(string, string)> _seenOrder = new();
    private Scope? _active;
    private bool _disposed;

    internal CliRemoteInteractionBridge(string localId,
        Func<string, CancellationToken, Task<bool>> permission,
        Func<QuestionRequest, CancellationToken, Task<QuestionResponse>> question,
        Action<string, string, bool> replyPermission,
        Action<string, string, QuestionResponse> replyQuestion)
    {
        _localId = localId;
        _permission = permission;
        _question = question;
        _replyPermission = replyPermission;
        _replyQuestion = replyQuestion;
    }

    internal async Task<T> RunAsync<T>(string peer, SessionInputBody input,
        Func<CancellationToken, Task<T>> query, CancellationToken token, bool allowPrompts = true)
    {
        using var scope = new Scope(peer, ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionInput, _localId, input).Body.GetRawText(), token,
            input.Kind == SessionInputBody.KindConversationSendStreaming, allowPrompts, input.PromptProtocolVersion == 1);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null) throw new InvalidOperationException("Another remote query is active.");
            _active = scope;
        }
        try
        {
            var result = await query(scope.Cancellation.Token).ConfigureAwait(false);
            if (result is RemoteCommandResult { Success: true } && !scope.AcceptedResponse)
                throw new InvalidDataException("The selected peer did not provide a correlated response. Refresh the remote chat before continuing.");
            return result;
        }
        finally
        {
            Task[] pending;
            lock (_sync)
            {
                if (ReferenceEquals(_active, scope)) _active = null;
                scope.Cancellation.Cancel();
                pending = scope.Pending.ToArray();
                foreach (var envelope in scope.Early) HandlePrompt(envelope, null);
            }
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    internal void OnOutbound(object? sender, string json)
    {
        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
        if (envelope?.Type != ConnectionMessageTypes.SessionInput) return;
        lock (_sync)
        {
            var scope = _active;
            if (scope == null || scope.RequestId != null || envelope.SourceDeviceId != _localId ||
                envelope.TargetDeviceId != scope.Peer || envelope.Body.GetRawText() != scope.Input) return;
            scope.RequestId = envelope.Id;
            foreach (var early in scope.Early) HandlePrompt(early, scope);
            scope.Early.Clear();
        }
    }

    internal void OnInbound(object? sender, ConnectionEnvelope envelope)
    {
        if (envelope.Type != ConnectionMessageTypes.SessionEvent || envelope.TargetDeviceId != _localId) return;
        lock (_sync)
        {
            if (_disposed) return;
            // A synchronous transport may deliver the reply before the outbound
            // event reaches us. Keep a bounded buffer until its id is known.
            if (_active is { RequestId: null } scope && envelope.SourceDeviceId == scope.Peer && scope.Early.Count < 32)
            {
                scope.Early.Add(envelope);
                return;
            }
            HandlePrompt(envelope, _active);
        }
    }

    private void HandlePrompt(ConnectionEnvelope envelope, Scope? scope)
    {
        try
        {
            var body = ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(envelope);
            if (body != null && scope != null && envelope.SourceDeviceId == scope.Peer && envelope.ReplyTo == scope.RequestId &&
                scope.RequestId != null && (body.Kind is "status" or "error" || !scope.Streaming && body.Kind == "output") &&
                body.Stream is not ("permission_request" or "question_request")) scope.AcceptedResponse = true;
            if (body == null || string.IsNullOrWhiteSpace(body.Chunk)) return;
            if (body.Stream == "prompt_closed")
            {
                if (scope == null || !scope.Versioned || scope.Peer != envelope.SourceDeviceId || scope.RequestId == null || scope.RequestId != envelope.ReplyTo) return;
                var closed = JsonSerializer.Deserialize<RemotePromptClosedBody>(body.Chunk);
                if (closed == null || closed.Version != 1 || string.IsNullOrWhiteSpace(closed.RequestId) || closed.PromptKind is not ("permission" or "question")) return;
                var key = (closed.PromptKind == "permission", closed.RequestId);
                if (closed.RequestId.Length > 128) return;
                if (scope.Closed.Count < 128) scope.Closed.Add(key);
                else scope.ClosedOverflow = true;
                if (scope.Prompts.TryGetValue(key, out var active)) { active.Suppressed = true; active.Cancellation.Cancel(); }
                return;
            }
            var permission = body.Stream == "permission_request";
            if (!permission && body.Stream != "question_request") return;
            var permissionBody = permission ? JsonSerializer.Deserialize<RemotePermissionRequestBody>(body.Chunk) : null;
            var questionBody = permission ? null : JsonSerializer.Deserialize<RemoteQuestionRequestBody>(body.Chunk);
            var id = permissionBody?.RequestId ?? questionBody?.RequestId;
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !_seen.Add((envelope.SourceDeviceId, id))) return;
            _seenOrder.Enqueue((envelope.SourceDeviceId, id));
            if (_seenOrder.Count > 1024) _seen.Remove(_seenOrder.Dequeue());
            var valid = scope != null && scope.AllowPrompts && !scope.Cancellation.IsCancellationRequested &&
                scope.Peer == envelope.SourceDeviceId && scope.RequestId != null && scope.RequestId == envelope.ReplyTo;
            if (!valid)
            {
                if (permission) _replyPermission(envelope.SourceDeviceId, id, false);
                else _replyQuestion(envelope.SourceDeviceId, id, QuestionResponse.Unanswered());
                return;
            }
            var promptKey = (permission, id);
            if (scope!.Closed.Contains(promptKey) || scope.SeenPrompts.Contains(promptKey)) return;
            if (scope.Pending.Count >= 128 || scope.ClosedOverflow)
            {
                if (permission) _replyPermission(envelope.SourceDeviceId, id, false);
                else _replyQuestion(envelope.SourceDeviceId, id, QuestionResponse.Unanswered());
                return;
            }
            scope.SeenPrompts.Add(promptKey);
            var prompt = new Prompt(scope.Cancellation.Token);
            scope.Prompts[promptKey] = prompt;
            scope.Pending.Add(AnswerAsync(scope, envelope.SourceDeviceId, id, permissionBody, questionBody, prompt));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"Ignoring malformed remote prompt: {ex.Message}");
        }
    }

    private async Task AnswerAsync(Scope scope, string peer, string id,
        RemotePermissionRequestBody? permission, RemoteQuestionRequestBody? question, Prompt prompt)
    {
        var granted = false;
        var answer = QuestionResponse.Unanswered();
        try
        {
            var token = prompt.Cancellation.Token;
            if (permission != null)
            {
                var request = permission.Request ?? throw new JsonException("Missing permission request.");
                granted = await _permission($"Peer {peer}: {request.Permission}\n{string.Join("\n", request.Patterns ?? [])}", token)
                    .WaitAsync(token).ConfigureAwait(false);
            }
            else
            {
                var request = question?.Request ?? throw new JsonException("Missing question request.");
                answer = await _question(new QuestionRequest
                {
                    Question = $"Peer {peer}: {request.Question}", Options = request.Options, MultiSelect = request.MultiSelect
                }, token).WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { AutomatonDebug.LogWarning($"Remote prompt ended without approval: {ex.Message}"); }
        lock (_sync)
        {
            var current = ReferenceEquals(_active, scope) && !scope.Cancellation.IsCancellationRequested && !prompt.Cancellation.IsCancellationRequested;
            try
            {
                if (!prompt.Suppressed)
                {
                    if (permission != null) _replyPermission(peer, id, current && granted);
                    else _replyQuestion(peer, id, current ? answer : QuestionResponse.Unanswered());
                }
            }
            catch (Exception ex) { AutomatonDebug.LogWarning($"Could not deliver remote prompt response: {ex.Message}"); }
            finally { scope.Prompts.Remove((permission != null, id)); prompt.Cancellation.Dispose(); }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _active?.Cancellation.Cancel();
        }
    }

    private sealed class Prompt(CancellationToken token)
    {
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal bool Suppressed;
    }

    private sealed class Scope(string peer, string input, CancellationToken token, bool streaming, bool allowPrompts, bool versioned) : IDisposable
    {
        internal readonly string Peer = peer;
        internal readonly string Input = input;
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal string? RequestId;
        internal bool AcceptedResponse;
        internal readonly bool Streaming = streaming;
        internal readonly bool AllowPrompts = allowPrompts;
        internal readonly bool Versioned = versioned;
        internal bool ClosedOverflow;
        internal readonly HashSet<(bool, string)> Closed = [];
        internal readonly HashSet<(bool, string)> SeenPrompts = [];
        internal readonly Dictionary<(bool, string), Prompt> Prompts = [];
        internal readonly List<ConnectionEnvelope> Early = [];
        internal readonly List<Task> Pending = [];
        public void Dispose() => Cancellation.Dispose();
    }
}
