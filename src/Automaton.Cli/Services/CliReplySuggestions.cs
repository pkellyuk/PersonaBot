using System.Globalization;
using System.Text;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>An immutable copy of the last accepted request prefix and reply.</summary>
internal sealed class CliReplySuggestionRequest
{
    internal const int MaximumSnapshotBytes = 16 * 1024 * 1024;
    private sealed record Payload(List<Message> Messages, Dictionary<string, JsonSchema> Tools, ProviderConfig Config);
    private readonly Payload _payload;
    private readonly IAIProvider _provider;
    private readonly string _providerKey, _model;
    private readonly string? _effort;
    private readonly double? _temperature;
    private readonly int? _outputCap;

    private CliReplySuggestionRequest(Payload payload, IAIProvider provider, string providerKey, string model,
        string? effort, double? temperature, int? outputCap)
    { _payload = payload; _provider = provider; _providerKey = providerKey; _model = model; _effort = effort; _temperature = temperature; _outputCap = outputCap; }

    internal static CliReplySuggestionRequest? Capture(IAIProvider provider, string providerKey, string model,
        ProviderConfig config, string? effort, double? temperature, int? outputCap,
        IReadOnlyList<Message> lastRequest, Dictionary<string, JsonSchema> tools, Message acceptedReply)
    {
        if (!config.SuggestReplies || ReplySuggestions.SkipReason([acceptedReply]) != null) return null;
        try
        {
            using var buffer = new SnapshotBuffer();
            JsonSerializer.Serialize(buffer, new Payload([.. lastRequest, acceptedReply], tools, config));
            buffer.Position = 0;
            return new(JsonSerializer.Deserialize<Payload>(buffer)!, provider, providerKey, model, effort, temperature, outputCap);
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
        { AutomatonDebug.Log($"[CLI ReplySuggestion] Snapshot skipped: {ex.GetType().Name}"); return null; }
    }

    internal async Task<ReplySuggestionBody> GenerateAsync(IProviderFactory factory, CancellationToken token, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        await using var budget = new CliExecutionBudget(new(1, 1, 16_384), deadline.Token);
        using var scope = ExecutionBudgetScope.Enter(budget);
        try
        {
            budget.Check();
            var off = ReplySuggestions.CanTurnThinkingOff(_payload.Config, _effort);
            var provider = off ? factory.CreateProvider(_providerKey, ReasoningEffortSettings.ApplyTo(_payload.Config, ReasoningEffortSettings.None)) : _provider;
            var response = await CliBudgetedProvider.Wrap(provider).GenerateResponseAsync(ReplySuggestions.BuildRequest(_payload.Messages),
                _payload.Tools, _model, _temperature, ReplySuggestions.OutputBudget(off, _outputCap), budget.Token).ConfigureAwait(false);
            budget.Check();
            if (response?.ToolCalls is { Count: > 0 }) return ReplySuggestionBody.Skipped("model returned a tool call");
            return CliReplySuggestions.Clean(response?.Text);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return ReplySuggestionBody.Skipped("suggestion deadline or allowance exhausted"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { AutomatonDebug.Log($"[CLI ReplySuggestion] Request skipped: {ex.GetType().Name}"); return ReplySuggestionBody.Skipped("suggestion request failed"); }
    }

    private sealed class SnapshotBuffer : MemoryStream
    {
        private void Check(int count) { if (Position > MaximumSnapshotBytes - count) throw new IOException("Suggestion snapshot allowance exceeded."); }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }
}

internal static class CliReplySuggestions
{
    internal static ReplySuggestionBody Clean(string? text)
    {
        var suggestion = ReplySuggestions.Clean(text, out var reason);
        if (suggestion == null) return ReplySuggestionBody.Skipped(reason ?? "no suggestion");
        // Ghost text must not carry terminal controls or invisible direction/
        // formatting controls. Keep the actual accepted draft unambiguous.
        if (suggestion.EnumerateRunes().Any(rune => RuneCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate))
            return ReplySuggestionBody.Skipped("suggestion contains control characters");
        return new() { Suggestion = suggestion };
    }

    private static UnicodeCategory RuneCategory(System.Text.Rune rune) => System.Text.Rune.GetUnicodeCategory(rune);
}
