using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliExecutionLimits(int Requests, int ToolCalls, long GeneratedCharacters, long? TotalTokens = null)
{
    internal static CliExecutionLimits Interactive { get; } = new(80, 256, 4_000_000);
}
internal sealed record CliExecutionUsage(
    [property: JsonPropertyName("requests")] int Requests,
    [property: JsonPropertyName("toolCalls")] int ToolCalls,
    [property: JsonPropertyName("generatedCharacters")] long GeneratedCharacters,
    [property: JsonPropertyName("reportedTokens")] long ReportedTokens,
    [property: JsonPropertyName("estimatedTokens")] long EstimatedTokens,
    [property: JsonPropertyName("unconfirmedTokens")] long UnconfirmedTokens);
internal sealed class CliExecutionBudgetExceededException(string message, CancellationToken token) : OperationCanceledException(message, token);

/// <summary>One owner for accounting, cancellation and outstanding managed model/tool operations.</summary>
internal sealed class CliExecutionBudget : IExecutionBudget, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly CliExecutionLimits _limits;
    private readonly CancellationTokenSource _stop;
    private readonly AsyncLocal<Model?> _model = new();
    private readonly AsyncLocal<int> _depth = new();
    private readonly HashSet<Operation> _operations = [];
    private int _requests, _tools;
    private long _characters, _reported, _estimated, _unconfirmed, _reserved;
    private bool _closed;
    private Task? _dispose;
    internal CliExecutionBudgetExceededException? Failure { get; private set; }
    internal Action<string, string>? ToolPolicy { get; init; }
    public CancellationToken Token { get; }
    internal CliExecutionBudget(CliExecutionLimits limits, CancellationToken token)
    {
        if (limits.Requests < 1 || limits.ToolCalls < 1 || limits.GeneratedCharacters < 1 || limits.TotalTokens is < 1) throw new ArgumentOutOfRangeException(nameof(limits));
        _limits = limits; _stop = CancellationTokenSource.CreateLinkedTokenSource(token); Token = _stop.Token;
    }
    internal CliExecutionUsage Usage { get { lock (_sync) return new(_requests, _tools, _characters, _reported, _estimated, _unconfirmed); } }
    internal bool HasOutstandingOperations { get { lock (_sync) return _operations.Count != 0; } }
    private long UsedTokens => _reported + _estimated + _unconfirmed;
    private void CheckLocked()
    {
        if (Failure != null) throw Failure;
        if (_closed) throw new OperationCanceledException("The owning execution has ended.", Token);
        Token.ThrowIfCancellationRequested();
    }
    public void Check() { lock (_sync) CheckLocked(); }
    internal void ExhaustResponse(string reason) => Reject(reason);
    private void Reject(string reason)
    {
        CliExecutionBudgetExceededException failure;
        lock (_sync) failure = Failure ??= new(reason, Token);
        try { _stop.Cancel(); } catch (AggregateException) { /* Cancellation remains sticky even if a callback fails. */ }
        throw failure;
    }
    public IModelExecution BeginModel(List<Message> messages, Dictionary<string, JsonSchema> tools, int? maximumOutputTokens, CancellationToken token)
    {
        Check(); token.ThrowIfCancellationRequested();
        if (maximumOutputTokens is <= 0) throw new ArgumentOutOfRangeException(nameof(maximumOutputTokens));
        var input = Math.Max(1L, ConversationContextCompressor.EstimateTokens(messages)) + messages.Count * 8L + (JsonSerializer.Serialize(tools).Length + 3L) / 4;
        Model? model = null; string? rejected = null;
        lock (_sync)
        {
            CheckLocked();
            var output = maximumOutputTokens;
            if (_limits.TotalTokens is long limit)
            {
                var available = limit - UsedTokens - _reserved - input;
                if (available < 1) rejected = "Total token budget exhausted before the model request.";
                else output = (int)Math.Min(available, maximumOutputTokens ?? 4096);
            }
            if (rejected == null)
            {
                model = new(this, _model.Value, input, output, token);
                _reserved += model.Reservation; _operations.Add(model); _model.Value = model;
            }
        }
        if (rejected != null) Reject(rejected);
        return model!;
    }
    public void BeforeModelRequest()
    {
        string? rejected = null;
        lock (_sync)
        {
            CheckLocked(); var model = _model.Value ?? throw new InvalidOperationException("A model accounting scope is required before dispatch.");
            if (model.Ended) throw new OperationCanceledException("The model request has ended.", Token);
            if (_requests >= _limits.Requests) rejected = "Model request budget exhausted (including nested requests and transport retries).";
            else
            {
                if (model.Attempts > 0)
                {
                    _unconfirmed += model.Reservation; _reserved -= model.Reservation; model.Reservation = 0;
                    var next = model.Input + (model.MaximumOutputTokens ?? 4096);
                    if (_limits.TotalTokens is long limit && limit - UsedTokens - _reserved < next) rejected = "Total token budget exhausted before retrying an unconfirmed model request.";
                    else { model.Reservation = next; _reserved += next; }
                }
                if (rejected == null) { model.Attempts++; _requests++; }
            }
        }
        if (rejected != null) Reject(rejected);
    }
    internal IDisposable EnterTool(string id, string args)
    {
        Check(); ToolPolicy?.Invoke(id, args); var depth = _depth.Value; Tool? operation = null; string? rejected = null;
        lock (_sync)
        {
            CheckLocked();
            if (_tools >= _limits.ToolCalls) rejected = "Tool call budget exhausted (including nested host tools).";
            else if (depth >= 16) rejected = "Tool nesting budget exhausted (maximum depth 16).";
            else { _tools++; operation = new(this, depth); _depth.Value = depth + 1; _operations.Add(operation); }
        }
        if (rejected != null) Reject(rejected);
        return operation!;
    }
    private void Delta(Model model, string text)
    {
        bool exceeded;
        lock (_sync)
        {
            CheckLocked(); if (model.Ended) throw new OperationCanceledException("The model request has ended.", Token);
            model.Streamed += text.Length; _characters += text.Length; exceeded = _characters > _limits.GeneratedCharacters;
        }
        if (exceeded) Reject("Generated text budget exhausted (including nested model output).");
    }
    private void Complete(Model model, AIResponse response)
    {
        string? rejected = null;
        lock (_sync)
        {
            if (model.Completed || model.Ended) throw new InvalidOperationException("A model response can be accounted only once.");
            // Streaming callbacks may already include the rendered reasoning block.
            // Reconcile text and reasoning together so that finalization cannot
            // charge that reasoning twice. Emitted formatting still counts as output.
            var content = (long)(response.Text?.Length ?? 0) + (response.Reasoning?.Length ?? 0);
            var arguments = response.ToolCalls.Sum(call => (long)call.Arguments.Length + call.Tool.Length);
            _characters += Math.Max(0, content - model.Streamed) + arguments;
            _reserved -= model.Reservation; model.Reservation = 0; model.Completed = true;
            var usage = response.Usage;
            var reported = Math.Max(Math.Max(0L, usage?.TotalTokens ?? 0), Math.Max(0L, usage?.InputTokens ?? 0) + Math.Max(0L, usage?.OutputTokens ?? 0));
            if (reported > 0) _reported += reported;
            else _estimated += model.Input + (Math.Max(model.Streamed, content) + arguments + 3) / 4;
            if (_characters > _limits.GeneratedCharacters) rejected = "Generated text budget exhausted (including reasoning and tool arguments).";
            else if (_limits.TotalTokens is long limit && UsedTokens > limit) rejected = "Total token budget exhausted after reconciling model usage.";
        }
        if (rejected != null) Reject(rejected);
        Check();
    }
    private abstract class Operation : IDisposable
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Ended;
        public abstract void Dispose();
    }
    private sealed class Model : Operation, IModelExecution
    {
        private readonly CliExecutionBudget _owner;
        private readonly Model? _previous;
        private readonly CancellationTokenSource _stop;
        internal readonly long Input;
        internal long Reservation, Streamed;
        internal int Attempts;
        internal bool Completed;
        public CancellationToken Token { get; }
        public int? MaximumOutputTokens { get; }
        internal Model(CliExecutionBudget owner, Model? previous, long input, int? output, CancellationToken token)
        {
            _owner = owner; _previous = previous; Input = input; MaximumOutputTokens = output; Reservation = input + (output ?? 4096);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, token); Token = _stop.Token;
        }
        public void AddDelta(string text) { Token.ThrowIfCancellationRequested(); _owner.Delta(this, text); }
        public void Complete(AIResponse response) => _owner.Complete(this, response);
        public override void Dispose()
        {
            lock (_owner._sync)
            {
                if (Ended) return; Ended = true;
                _owner._reserved -= Reservation; if (!Completed && Attempts > 0) _owner._unconfirmed += Reservation;
                _owner._model.Value = _previous;
            }
            try { _stop.Cancel(); }
            finally { _stop.Dispose(); lock (_owner._sync) { Done.TrySetResult(); _owner._operations.Remove(this); } }
        }
    }
    private sealed class Tool(CliExecutionBudget owner, int previousDepth) : Operation
    {
        public override void Dispose()
        {
            lock (owner._sync) { if (Ended) return; Ended = true; owner._depth.Value = previousDepth; Done.TrySetResult(); owner._operations.Remove(this); }
        }
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null; Task task;
        lock (_sync) { if (_dispose == null) { completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _dispose = completion.Task; } task = _dispose; }
        if (completion != null) _ = CloseAsync(completion);
        return new(task);
    }
    private async Task CloseAsync(TaskCompletionSource completion)
    {
        Exception? error = null;
        try
        {
            Task[] active; lock (_sync) { _closed = true; active = _operations.Select(operation => operation.Done.Task).ToArray(); }
            try { _stop.Cancel(); } finally { await Task.WhenAll(active).ConfigureAwait(false); }
        }
        catch (Exception ex) { error = ex; }
        finally { _stop.Dispose(); }
        if (error == null) completion.TrySetResult(); else completion.TrySetException(error);
    }
}
