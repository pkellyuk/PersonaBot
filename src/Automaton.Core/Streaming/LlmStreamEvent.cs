namespace Automaton.Core.Streaming;

/// <summary>
/// One semantic event decoded from the LLM wire stream. Deliberately free of
/// any wire/JSON detail so the apply step (and the remote replay client)
/// depends only on meaning, not on the OpenAI SSE shape.
/// </summary>
public abstract record LlmStreamEvent;

/// <summary>The model declared why it stopped.</summary>
public sealed record FinishEvent(string Reason) : LlmStreamEvent;

/// <summary>Out-of-band chain-of-thought delta.</summary>
public sealed record ReasoningDeltaEvent(string Text) : LlmStreamEvent;

/// <summary>Visible assistant text delta.</summary>
public sealed record ContentDeltaEvent(string Text) : LlmStreamEvent;

/// <summary>Partial tool-call assembly, identified by <see cref="Index"/>.</summary>
public sealed record ToolCallDeltaEvent(
    int Index,
    string? Id,
    string? Type,
    string? Name,
    string? ArgumentsFragment) : LlmStreamEvent;

/// <summary>Token usage accounting emitted by some providers.</summary>
public sealed record UsageEvent(int PromptTokens, int CompletionTokens, int TotalTokens) : LlmStreamEvent;

/// <summary>
/// Terminal marker for the <c>data: [DONE]</c> sentinel. Signals the IO loop
/// to stop; carries no state.
/// </summary>
public sealed record StreamDoneEvent : LlmStreamEvent;
