using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Extensions.Logging;

namespace Automaton.AI.Providers;

using Debug = AutomatonDebug;

/// <summary>
/// llama.cpp provider using direct HTTP calls to OpenAI-compatible API.
/// </summary>
public class LlamaCppHttpProvider : IAIProvider
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan StreamingIdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StreamingCompletionGracePeriod = TimeSpan.FromSeconds(10);
    private readonly HttpClient _httpClient;
    private readonly ILogger<LlamaCppHttpProvider>? _logger;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly IReadOnlyDictionary<string, JsonElement> _requestParameters;
    private readonly SemaphoreSlim _requestGate = new(1, 1);

    public string Id => "llamacpp";

    public LlamaCppHttpProvider(
        string baseUrl,
        string? apiKey,
        IReadOnlyDictionary<string, JsonElement>? requestParameters = null,
        ILogger<LlamaCppHttpProvider>? logger = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.Constructor] Creating provider for base URL: {baseUrl}");
        
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _apiKey = apiKey;
        _requestParameters = requestParameters ?? new Dictionary<string, JsonElement>();
        _httpClient = new HttpClient
        {
            Timeout = RequestTimeout
        };
        _logger = logger;
        
        if (!string.IsNullOrEmpty(apiKey))
        {
            _httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.Constructor] API key configured");
        }
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.Constructor] Provider created successfully");
    }

    public async Task<AIResponse> GenerateResponseAsync(
        List<Message> messages,
        Dictionary<string, JsonSchema> tools,
        string model,
        double? temperature = null,
        int? maxTokens = null,
        CancellationToken cancellationToken = default,
        Action<string>? textDeltaCallback = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.GenerateResponseAsync] Entering for model: {model}");
        var gateEntered = false;

        try
        {
            await _requestGate.WaitAsync(cancellationToken);
            gateEntered = true;
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.GenerateResponseAsync] Generating response with llama.cpp at {_baseUrl}, model: {model}");

            var useStreaming = textDeltaCallback != null;
            var json = BuildChatRequestPayload(messages, tools, model, temperature, maxTokens, useStreaming);

            // Validate and sanitize: ensure only one system prompt at position 0
            json = SanitizeRequestJson(json);

            using var response = await SendRequestWithRetryAsync(json, useStreaming, cancellationToken);

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.GenerateResponseAsync] HTTP success: {response.StatusCode}");

            if (useStreaming)
            {
                return await ReadStreamingResponseAsync(response, textDeltaCallback!, cancellationToken);
            }

            return await ReadNonStreamingResponseAsync(response, textDeltaCallback, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw HandleHttpException(ex);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider.GenerateResponseAsync] Error generating response with llama.cpp provider: {ex.Message}");
            AutomatonDebug.LogException("LlamaCppHttpProvider", "GenerateResponseAsync", ex);
            throw;
        }
        finally
        {
            if (gateEntered)
            {
                _requestGate.Release();
            }
        }
    }

    private string BuildChatRequestPayload(
        List<Message> messages,
        Dictionary<string, JsonSchema> tools,
        string model,
        double? temperature,
        int? maxTokens,
        bool useStreaming)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] BuildChatRequestPayload: Entry - {messages?.Count ?? 0} messages, {tools?.Count ?? 0} tools, model={model}");

        var openAiMessages = ConvertMessages(messages);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] BuildChatRequestPayload: Converted {openAiMessages.Count} messages");
        for (var i = 0; i < openAiMessages.Count; i++)
        {
            var msg = openAiMessages[i];
            var toolCallStr = msg.ToolCalls != null && msg.ToolCalls.Count > 0
                ? $", toolCalls={msg.ToolCalls.Count} [{string.Join(", ", msg.ToolCalls.Select(t => $"{t.Function?.Name}({t.Id})"))}]"
                : "";
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] BuildChatRequestPayload: OpenAI msg[{i}] role={msg.Role}, contentLen={msg.Content?.Length ?? 0}{toolCallStr}");
        }

        var openAiTools = tools.Select(kvp => new
        {
            type = "function",
            function = new
            {
                name = kvp.Key,
                description = kvp.Value.Properties.TryGetValue("description", out var descProp)
                    ? descProp.Description : string.Empty,
                parameters = ConvertSchema(kvp.Value)
            }
        }).ToList();
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] BuildChatRequestPayload: Converted {openAiTools.Count} tools");

        var requestBody = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = openAiMessages,
            ["tools"] = openAiTools.Count > 0 ? openAiTools : null,
            ["tool_choice"] = openAiTools.Count > 0 ? "auto" : null,
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
            ["stream"] = useStreaming
        };
        ApplyRequestParameters(requestBody);

        var json = JsonSerializer.Serialize(requestBody, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] BuildChatRequestPayload: JSON payload length={json.Length}");
        Debug.Log($"[PROVIDERHTTPCHECK] Request payload: {json}");
        return json;
    }

    private async Task<HttpResponseMessage> SendRequestWithRetryAsync(
        string json,
        bool useStreaming,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(json))
        {
            throw new ArgumentException("Request JSON must not be empty.", nameof(json));
        }

        var completionsUrl = $"{_baseUrl}/chat/completions";
        var attempt = 0;
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Entry - url={completionsUrl}, streaming={useStreaming}");

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, completionsUrl)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };

                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Attempt {attempt} - sending request to {completionsUrl}, streaming: {useStreaming}, content: {json}");
                response = await _httpClient.SendAsync(
                    request,
                    useStreaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Caller (user/host) cancelled — never retry a deliberate cancellation.
                throw;
            }
            catch (Exception ex) when (TransientErrorPolicy.IsTransientException(ex))
            {
                // Connection refused/reset, DNS hiccup, or HttpClient timeout — typically a
                // provider restart or a blip. Keep going rather than bailing out.
                var delay = TransientErrorPolicy.ComputeBackoffDelay(attempt);
                AutomatonDebug.LogWarning($"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Transient network error on attempt {attempt} ({ex.GetType().Name}: {ex.Message}), retrying in {delay.TotalSeconds:0.#}s...");
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Exit - success on attempt {attempt}, status={response.StatusCode}");
                return response;
            }

            var statusCode = response.StatusCode;
            var retryAfter = response.Headers.RetryAfter?.Delta;
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider.SendRequestWithRetryAsync] HTTP error {statusCode} on attempt {attempt}: {errorContent}");

            if (TransientErrorPolicy.IsTransientHttpStatus(statusCode))
            {
                var delay = retryAfter ?? TransientErrorPolicy.ComputeBackoffDelay(attempt);
                AutomatonDebug.LogWarning($"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Transient HTTP status {(int)statusCode} on attempt {attempt}, retrying in {delay.TotalSeconds:0.#}s...");
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            // Non-transient (e.g. 400 malformed, 401/403 auth, 404). Retrying would just
            // hang forever, so surface it for the caller to act on. The status code is
            // attached so upstream retry logic can tell this apart from a connection drop.
            AutomatonDebug.LogError($"[LlamaCppHttpProvider.SendRequestWithRetryAsync] Non-transient HTTP status {(int)statusCode}, surfacing error after {attempt} attempt(s)");
            throw new HttpRequestException($"HTTP {statusCode} from {completionsUrl}: {errorContent}", null, statusCode);
        }
    }

    private HttpRequestException HandleHttpException(HttpRequestException ex)
    {
        // A definite HTTP status response (e.g. 401/400) is not a connection-level
        // problem — pass it through unchanged so its StatusCode survives for the
        // retry policy and it isn't misreported as a timeout/host error.
        if (ex.StatusCode.HasValue)
        {
            return ex;
        }

        var message = ex.Message;

        if (message.Contains("invalid status line"))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider] Llama.cpp server disconnected or returned invalid response. Is the server running? Error: {message}");
            return new HttpRequestException($"Llama.cpp server error: Connection lost or server returned invalid response. Please ensure the server is running and try again.", ex);
        }

        if (message.Contains("No such host"))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider] Cannot connect to llama.cpp server. Host not found: {message}");
            return new HttpRequestException($"Cannot connect to llama.cpp server. Please ensure the server is running at {_baseUrl}.", ex);
        }

        if (message.Contains("timeout") || message.Contains("Timeout"))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider] Request to llama.cpp server timed out: {message}");
            return new HttpRequestException("Llama.cpp server request timed out. The model may be processing a long response.", ex);
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider] HTTP error: {message}");
        return ex;
    }

    private async Task<AIResponse> ReadNonStreamingResponseAsync(
        HttpResponseMessage response,
        Action<string>? textDeltaCallback,
        CancellationToken cancellationToken)
    {
        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.ReadNonStreamingResponseAsync] Response received, length: {responseJson.Length}");

        var responseObj = JsonSerializer.Deserialize<OpenAIResponse>(responseJson);

        if (responseObj == null)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[LlamaCppHttpProvider.ReadNonStreamingResponseAsync] Failed to deserialize response");
            throw new InvalidOperationException("Failed to deserialize response");
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.ReadNonStreamingResponseAsync] Deserialized response successfully");
        var aiResponse = CreateAiResponse(responseObj);

        if (textDeltaCallback != null)
        {
            // Surface out-of-band reasoning to the live UI as a `<think>...</think>`
            // block so the live ChatMessage.Content matches what AppendAssistantMessageContent
            // reconstructs from Parts.reasoning on a later transcript reload.
            // Without this, live Content lacks the think block while reload-Content has
            // it, and AreCompatibleRemoteMessages fails the prefix check, triggering
            // a full ReplaceAll + scroll-to-top + reformat.
            if (!string.IsNullOrEmpty(aiResponse.Reasoning))
            {
                textDeltaCallback($"<think>{Environment.NewLine}{aiResponse.Reasoning.Trim()}{Environment.NewLine}</think>{Environment.NewLine}{Environment.NewLine}");
            }

            if (!string.IsNullOrEmpty(aiResponse.Text))
            {
                textDeltaCallback(aiResponse.Text);
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.ReadNonStreamingResponseAsync] llama.cpp response generated with {aiResponse.ToolCalls.Count} tool calls");
        return aiResponse;
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        const string completionsPath = "/chat/completions";
        if (normalized.EndsWith(completionsPath, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^completionsPath.Length].TrimEnd('/');
        }

        return normalized;
    }

    private static bool IsDeepSeekEndpoint(string baseUrl)
    {
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
               uri.Host.EndsWith("deepseek.com", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> ReservedRequestParameterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "model",
        "messages",
        "tools",
        "tool_choice",
        "stream",
        "temperature",
        "max_tokens"
    };

    private void ApplyRequestParameters(Dictionary<string, object?> requestBody)
    {
        foreach (var parameter in _requestParameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Key) ||
                ReservedRequestParameterKeys.Contains(parameter.Key))
            {
                continue;
            }

            requestBody[parameter.Key] = parameter.Value;
        }
    }

    private string SanitizeRequestJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("messages", out var messagesProp) || messagesProp.ValueKind != JsonValueKind.Array)
        {
            return json;
        }

        var messageList = messagesProp.EnumerateArray().ToList();
        int? firstSystemIndex = null;
        var systemMessageContent = new List<KeyValuePair<string, JsonElement>>();

        for (int i = 0; i < messageList.Count; i++)
        {
            var msg = messageList[i];
            if (msg.TryGetProperty("role", out var roleProp) && roleProp.ValueKind == JsonValueKind.String)
            {
                var role = roleProp.GetString();
                if (role == "system")
                {
                    if (!firstSystemIndex.HasValue)
                    {
                        firstSystemIndex = i;
                    }
                    // Collect content from all system messages
                    if (msg.TryGetProperty("content", out var contentProp))
                    {
                        systemMessageContent.Add(new KeyValuePair<string, JsonElement>($"system_{i}", contentProp));
                    }
                }
            }
        }

        // No system messages at all - nothing to do
        if (!firstSystemIndex.HasValue)
        {
            return json;
        }

        // Check if there are any OTHER system messages after the first one
        bool hasMultipleSystemMessages = systemMessageContent.Count > 1;
        if (!hasMultipleSystemMessages)
        {
            for (int i = 0; i < messageList.Count; i++)
            {
                if (i != firstSystemIndex.Value)
                {
                    var msg = messageList[i];
                    if (msg.TryGetProperty("role", out var r) &&
                        r.ValueKind == JsonValueKind.String &&
                        r.GetString() == "system")
                    {
                        hasMultipleSystemMessages = true;
                        break;
                    }
                }
            }
        }

        // If first system is at index 0 and there are no duplicates, nothing to do
        if (firstSystemIndex == 0 && !hasMultipleSystemMessages)
        {
            return json;
        }

        // Filter out all system messages
        var nonSystemMessages = messageList
            .Where((msg, idx) => idx != firstSystemIndex)
            .Where(msg => !(msg.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == "system"))
            .ToList();

        // Build combined system prompt, deduplicating identical content
        var uniqueContents = systemMessageContent
            .Select(kvp => kvp.Value.ValueKind == JsonValueKind.String ? kvp.Value.GetString() ?? "" : kvp.Value.GetRawText())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var combinedContent = uniqueContents.Count > 1
            ? string.Join("\n\n---\n\n", uniqueContents)
            : uniqueContents.FirstOrDefault() ?? "";

        var newMessages = new JsonArray();

        // Add combined system message at position 0
        newMessages.Add(new JsonObject { ["role"] = "system", ["content"] = combinedContent });

        // Add all non-system messages
        foreach (var msg in nonSystemMessages)
        {
            var messageNode = JsonNode.Parse(msg.GetRawText());
            if (messageNode != null)
            {
                newMessages.Add(messageNode);
            }
        }

        var requestNode = JsonNode.Parse(json)?.AsObject();
        if (requestNode == null)
        {
            return json;
        }

        requestNode["messages"] = newMessages;

        var newJson = requestNode.ToJsonString(new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

        var dedupNote = uniqueContents.Count != systemMessageContent.Count
            ? $" (deduplicated {systemMessageContent.Count} -> {uniqueContents.Count})"
            : "";
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.SanitizeRequestJson] Moved system prompt to index 0{dedupNote}. Original length: {json.Length}, New length: {newJson.Length}");
        return newJson;
    }

    private async Task<AIResponse> ReadStreamingResponseAsync(
        HttpResponseMessage response,
        Action<string> textDeltaCallback,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        var aiResponse = new AIResponse();
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCalls = new Dictionary<int, StreamingToolCallBuilder>();
        var liveThinkState = new LiveThinkBlockState();

        while (!cancellationToken.IsCancellationRequested)
        {
            var lineTimeout = string.IsNullOrEmpty(aiResponse.FinishReason)
                ? StreamingIdleTimeout
                : StreamingCompletionGracePeriod;

            string? line;
            try
            {
                line = await ReadLineWithTimeoutAsync(reader, lineTimeout, cancellationToken);
            }
            catch (TimeoutException) when (HasStreamingPayload(contentBuilder, reasoningBuilder, toolCalls, aiResponse))
            {
                AutomatonDebug.Log(
                    AutomatonDebug.DEBUG_INFO,
                    $"[LlamaCppHttpProvider.ReadStreamingResponseAsync] Stream went idle for {lineTimeout.TotalSeconds:F0}s after partial payload; finalizing without explicit terminator.");
                break;
            }

            if (line == null)
            {
                break;
            }

            // This loop is pure IO: it only pulls raw lines off the socket. All wire
            // decoding (SSE framing, [DONE], JSON -> typed deltas) lives in the pure
            // OpenAIStreamDecoder, and all side effects (accumulators, the live
            // `<think>` flush, textDeltaCallback) live in ApplyStreamEvent. Keeping
            // those three concerns separate is what lets a future remote client replay
            // a recorded byte buffer through the *same* decoder + apply path and get
            // byte-identical state — no reconciliation needed. See OpenAIStreamDecoder.
            var streamComplete = false;
            foreach (var streamEvent in OpenAIStreamDecoder.DecodeLine(line))
            {
                if (streamEvent is StreamDoneEvent)
                {
                    streamComplete = true;
                    break;
                }

                ApplyStreamEvent(
                    streamEvent,
                    contentBuilder,
                    reasoningBuilder,
                    toolCalls,
                    aiResponse,
                    textDeltaCallback,
                    liveThinkState);
            }

            if (streamComplete)
            {
                break;
            }
        }

        // Stream ended without visible content following the reasoning (e.g. a
        // thinking-only response, or content arrived only as tool calls). Flush
        // the buffered reasoning so the live UI still shows the think block.
        FlushPendingReasoningBlock(liveThinkState, textDeltaCallback);

        FinalizeStreamingResponse(aiResponse, contentBuilder, reasoningBuilder, toolCalls);

        if (aiResponse.Text == null)
        {
            throw new InvalidOperationException("AI response text is null after streaming.");
        }
        
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[LlamaCppHttpProvider.ReadStreamingResponseAsync] Stream completed with {aiResponse.Text.Length} text chars and {aiResponse.ToolCalls.Count} tool calls");
        return aiResponse;
    }

    /// Buffers per-stream reasoning deltas so they can be emitted to the live UI
    /// as a single trimmed block matching what AppendThinkBlock produces on
    /// transcript reload. Per-delta emit doesn't work because the reload path
    /// trims the whole concatenated reasoning string once, while live deltas
    /// retain leading/trailing/internal whitespace as the model sent them.
    /// The byte-level mismatch is enough to fail AreCompatibleRemoteMessages.
    private sealed class LiveThinkBlockState
    {
        public StringBuilder PendingReasoning { get; } = new();
        public bool BlockEmitted { get; set; }

        public bool HasUnflushedReasoning => PendingReasoning.Length > 0;
    }

    private static void FlushPendingReasoningBlock(LiveThinkBlockState state, Action<string>? textDeltaCallback)
    {
        if (state == null || textDeltaCallback == null)
        {
            return;
        }

        if (!state.HasUnflushedReasoning)
        {
            return;
        }

        var trimmed = state.PendingReasoning.ToString().Trim();
        state.PendingReasoning.Clear();

        if (trimmed.Length == 0)
        {
            return;
        }

        textDeltaCallback($"<think>{Environment.NewLine}{trimmed}{Environment.NewLine}</think>{Environment.NewLine}{Environment.NewLine}");
        state.BlockEmitted = true;
    }

    // ========================================================================
    // Wire decode (pure) vs. apply (side effects)
    //
    // The streaming pipeline is split into three concerns so the remote "replay
    // a recorded byte buffer through the same decoder" design is reachable:
    //   1. IO            — ReadStreamingResponseAsync's loop reads raw lines.
    //   2. Decode (pure) — OpenAIStreamDecoder turns a raw SSE line into typed
    //                      LlmStreamEvents. No socket, no callbacks, no mutable
    //                      accumulators. Same bytes in => same events out.
    //   3. Apply         — ApplyStreamEvent folds events into the accumulators and
    //                      drives the live `<think>` flush + textDeltaCallback.
    //
    // A future remote client can record the raw response bytes, then feed them
    // back through OpenAIStreamDecoder + ApplyStreamEvent and arrive at byte-
    // identical state as the owner — which is what removes the need for the
    // transcript reconciliation layer entirely.
    // ========================================================================

    /// One semantic event decoded from the LLM wire stream. Deliberately free of
    /// any wire/JSON detail so the apply step (and a future replay client) depends
    /// only on meaning, not on the OpenAI SSE shape.
    private abstract record LlmStreamEvent;

    private sealed record FinishEvent(string Reason) : LlmStreamEvent;

    private sealed record ReasoningDeltaEvent(string Text) : LlmStreamEvent;

    private sealed record ContentDeltaEvent(string Text) : LlmStreamEvent;

    private sealed record ToolCallDeltaEvent(int Index, string? Id, string? Type, string? Name, string? ArgumentsFragment) : LlmStreamEvent;

    private sealed record UsageEvent(int PromptTokens, int CompletionTokens, int TotalTokens) : LlmStreamEvent;

    /// Terminal marker for the `data: [DONE]` sentinel. Signals the IO loop to stop;
    /// carries no state.
    private sealed record StreamDoneEvent : LlmStreamEvent;

    /// Pure decoder: raw SSE line -> ordered semantic events. No IO, no side
    /// effects, no mutable state. The event ordering within a chunk (finish,
    /// reasoning, content, tool calls, usage) is fixed and mirrors the original
    /// inline processing so apply produces identical results.
    private static class OpenAIStreamDecoder
    {
        public static IReadOnlyList<LlmStreamEvent> DecodeLine(string? rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine) || !rawLine.StartsWith("data:", StringComparison.Ordinal))
            {
                return Array.Empty<LlmStreamEvent>();
            }

            var payload = rawLine["data:".Length..].Trim();
            if (payload == "[DONE]")
            {
                return new LlmStreamEvent[] { new StreamDoneEvent() };
            }

            var chunk = JsonSerializer.Deserialize<OpenAIStreamChunk>(payload);
            if (chunk == null)
            {
                return Array.Empty<LlmStreamEvent>();
            }

            return DecodeChunk(chunk);
        }

        private static IReadOnlyList<LlmStreamEvent> DecodeChunk(OpenAIStreamChunk chunk)
        {
            var choice = chunk.Choices?.FirstOrDefault();
            if (choice == null)
            {
                return Array.Empty<LlmStreamEvent>();
            }

            var events = new List<LlmStreamEvent>();

            if (!string.IsNullOrEmpty(choice.FinishReason))
            {
                events.Add(new FinishEvent(choice.FinishReason));
            }

            var reasoningDelta = choice.Delta?.ReasoningContent ?? choice.Delta?.Reasoning;
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                events.Add(new ReasoningDeltaEvent(reasoningDelta));
            }

            // Emit even whitespace-only content; the apply step decides whether to
            // swallow it (see the stray-whitespace handling there).
            var contentDelta = choice.Delta?.Content;
            if (!string.IsNullOrEmpty(contentDelta))
            {
                events.Add(new ContentDeltaEvent(contentDelta));
            }

            if (choice.Delta?.ToolCalls != null)
            {
                foreach (var toolCallDelta in choice.Delta.ToolCalls)
                {
                    events.Add(new ToolCallDeltaEvent(
                        toolCallDelta.Index ?? 0,
                        toolCallDelta.Id,
                        toolCallDelta.Type,
                        toolCallDelta.Function?.Name,
                        toolCallDelta.Function?.Arguments));
                }
            }

            if (chunk.Usage != null)
            {
                events.Add(new UsageEvent(
                    chunk.Usage.PromptTokens,
                    chunk.Usage.CompletionTokens,
                    chunk.Usage.TotalTokens));
            }

            return events;
        }
    }

    /// Folds one decoded event into the streaming accumulators and drives the live
    /// UI side effects. This is the only place in the streaming path that mutates
    /// state or calls back into the UI.
    private static void ApplyStreamEvent(
        LlmStreamEvent streamEvent,
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder,
        Dictionary<int, StreamingToolCallBuilder> toolCalls,
        AIResponse aiResponse,
        Action<string>? textDeltaCallback,
        LiveThinkBlockState liveThinkState)
    {
        switch (streamEvent)
        {
            case FinishEvent finish:
                aiResponse.FinishReason = finish.Reason;
                break;

            case ReasoningDeltaEvent reasoning:
                // Out-of-band reasoning is delivered separately from text content.
                // It is buffered (not emitted per-delta) so the live UI can later
                // flush a single `<think>...</think>` block that matches what
                // AppendAssistantMessageContent reconstructs from Parts.reasoning on
                // reload — per-delta emit would diverge on whitespace and break the
                // prefix check.
                reasoningBuilder.Append(reasoning.Text);
                if (textDeltaCallback != null)
                {
                    if (!liveThinkState.BlockEmitted)
                    {
                        liveThinkState.PendingReasoning.Append(reasoning.Text);
                    }
                    else
                    {
                        // Reasoning arrived AFTER content already started streaming, so
                        // the live `<think>` block is already closed and can't take it.
                        // It still lands in aiResponse.Reasoning, so reload reconstructs
                        // a block containing both early and late reasoning that diverges
                        // from the live UI. Logged so we know if this actually fires; the
                        // real fix is splitting persisted reasoning into multiple
                        // Parts.reasoning entries (one per contiguous batch).
                        AutomatonDebug.LogWarning($"[REASONORDER] Late reasoning delta after content started: deltaLen={reasoning.Text.Length}, totalReasoningLen={reasoningBuilder.Length}, contentLen={contentBuilder.Length}. Live UI will not show this; reload will.");
                    }
                }
                break;

            case ContentDeltaEvent content:
                // Some models emit a stray whitespace delta (e.g. a lone "\n") between
                // the reasoning stream and the tool-call/visible-text stream. Flushing
                // the reasoning block on that whitespace would close the live `<think>`
                // block *before reasoning finished streaming*, producing a truncated
                // block; the full reasoning then reappears as a second block on reload
                // (the duplicated/truncated `<think>` bug). So while reasoning is still
                // streaming, swallow whitespace-only deltas instead of flushing.
                var isStrayWhitespaceBeforeReasoningFlush =
                    liveThinkState.HasUnflushedReasoning && string.IsNullOrWhiteSpace(content.Text);
                if (!isStrayWhitespaceBeforeReasoningFlush)
                {
                    // Flush any buffered reasoning as a single trimmed `<think>...</think>`
                    // block before the visible content begins. Matches reload exactly.
                    FlushPendingReasoningBlock(liveThinkState, textDeltaCallback);
                    contentBuilder.Append(content.Text);
                    textDeltaCallback?.Invoke(content.Text);
                }
                break;

            case ToolCallDeltaEvent toolCall:
                if (!toolCalls.TryGetValue(toolCall.Index, out var builder))
                {
                    builder = new StreamingToolCallBuilder();
                    toolCalls[toolCall.Index] = builder;
                }
                builder.Apply(toolCall.Id, toolCall.Type, toolCall.Name, toolCall.ArgumentsFragment);
                break;

            case UsageEvent usage:
                aiResponse.Usage = new AIUsage
                {
                    InputTokens = usage.PromptTokens,
                    OutputTokens = usage.CompletionTokens,
                    TotalTokens = usage.TotalTokens
                };
                break;
        }
    }

    private static void FinalizeStreamingResponse(
        AIResponse aiResponse,
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder,
        Dictionary<int, StreamingToolCallBuilder> toolCalls)
    {
        var (visibleText, inlineReasoning) = SplitInlineThinking(contentBuilder.ToString());
        aiResponse.Text = visibleText;
        aiResponse.Reasoning = reasoningBuilder.Length == 0 ? inlineReasoning : reasoningBuilder.ToString();

        foreach (var toolCall in toolCalls.OrderBy(kvp => kvp.Key)
                                          .Select(kvp => kvp.Value.ToToolCallRequest())
                                          .Where(call => call != null))
        {
            aiResponse.ToolCalls.Add(toolCall!);
        }

        if (string.IsNullOrEmpty(aiResponse.FinishReason))
        {
            aiResponse.FinishReason = "stop";
        }
    }

    private static async Task<string?> ReadLineWithTimeoutAsync(
        StreamReader reader,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"Timed out waiting {timeout.TotalSeconds:F0}s for the next streaming response chunk.",
                ex);
        }
    }

    private static bool HasStreamingPayload(
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder,
        IReadOnlyDictionary<int, StreamingToolCallBuilder> toolCalls,
        AIResponse aiResponse)
    {
        return contentBuilder.Length > 0 ||
               reasoningBuilder.Length > 0 ||
               toolCalls.Count > 0 ||
               !string.IsNullOrWhiteSpace(aiResponse.FinishReason);
    }

    private static AIResponse CreateAiResponse(OpenAIResponse responseObj)
    {
        var aiResponse = new AIResponse
        {
            FinishReason = responseObj.Choices?.FirstOrDefault()?.FinishReason ?? "unknown"
        };

        var firstChoice = responseObj.Choices?.FirstOrDefault();
        if (firstChoice?.Message?.Content != null)
        {
            var (visibleText, inlineReasoning) = SplitInlineThinking(firstChoice.Message.Content);
            aiResponse.Text = visibleText;
            aiResponse.Reasoning = firstChoice.Message.ReasoningContent
                                   ?? firstChoice.Message.Reasoning
                                   ?? inlineReasoning;
        }

        aiResponse.Reasoning ??= firstChoice?.Message?.ReasoningContent ?? firstChoice?.Message?.Reasoning;

        ExtractToolCalls(responseObj, aiResponse);
        ExtractUsage(responseObj, aiResponse);

        return aiResponse;
    }

    private static void ExtractToolCalls(OpenAIResponse responseObj, AIResponse aiResponse)
    {
        var toolCalls = responseObj.Choices?.FirstOrDefault()?.Message?.ToolCalls;
        if (toolCalls == null)
        {
            return;
        }

        foreach (var toolCall in toolCalls)
        {
            if (toolCall.Function?.Name == null)
            {
                continue;
            }

            aiResponse.ToolCalls.Add(new ToolCallRequest
            {
                Id = toolCall.Id,
                Tool = toolCall.Function.Name,
                Arguments = ExtractToolCallArguments(toolCall.Function)
            });
        }
    }

    private static string ExtractToolCallArguments(OpenAIFunctionCall function)
    {
        if (function.Arguments == null)
        {
            return "{}";
        }

        if (function.Arguments.Value.ValueKind == JsonValueKind.String)
        {
            return function.Arguments.Value.GetString() ?? "{}";
        }

        return function.Arguments.Value.GetRawText();
    }

    private static void ExtractUsage(OpenAIResponse responseObj, AIResponse aiResponse)
    {
        if (responseObj.Usage == null)
        {
            return;
        }

        aiResponse.Usage = new AIUsage
        {
            InputTokens = responseObj.Usage.PromptTokens,
            OutputTokens = responseObj.Usage.CompletionTokens,
            TotalTokens = responseObj.Usage.TotalTokens
        };
    }

    private List<OpenAIMessage> ConvertMessages(List<Message> messages)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessages: Entry - {messages?.Count ?? 0} messages");
        var result = new List<OpenAIMessage>();
        var requiresDeepSeekReasoning = IsDeepSeekEndpoint(_baseUrl);
        var lastUserMessageIndex = requiresDeepSeekReasoning
            ? messages.FindLastIndex(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            : -1;

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessages: requiresDeepSeekReasoning={requiresDeepSeekReasoning}, lastUserMessageIndex={lastUserMessageIndex}");

        var (validToolCallIds, skippedDeepSeekToolCallIds) = CollectValidToolCallIds(messages, requiresDeepSeekReasoning, lastUserMessageIndex);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessages: validToolCallIds count={validToolCallIds.Count}, skippedDeepSeekToolCallIds count={skippedDeepSeekToolCallIds.Count}");

        // Tool calls that actually have a matching tool result. An assistant
        // tool call without one (e.g. the user interrupted while it was still
        // pending) is an orphan that providers like MiniMax reject with
        // "tool call result does not follow tool call (2013)".
        var toolResultCallIds = CollectToolResultCallIds(messages);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessages: toolResultCallIds count={toolResultCallIds.Count}");

        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            ConvertMessageToOpenAi(
                messages[messageIndex], messageIndex,
                requiresDeepSeekReasoning, lastUserMessageIndex,
                validToolCallIds, skippedDeepSeekToolCallIds, toolResultCallIds,
                result);
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessages: Exit - {result.Count} OpenAI messages produced");
        return result;
    }

    private (HashSet<string> Valid, HashSet<string> Skipped) CollectValidToolCallIds(
        List<Message> messages,
        bool requiresDeepSeekReasoning,
        int lastUserMessageIndex)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: Entry - requiresDeepSeekReasoning={requiresDeepSeekReasoning}");
        var validToolCallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedDeepSeekToolCallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var msg = messages[messageIndex];
            if (msg.Role != "assistant")
            {
                continue;
            }

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: messageIndex={messageIndex}, found assistant message, parts count={msg.Parts?.Count ?? 0}");
            var reasoningContent = ExtractReasoningContent(msg);
            var isHistoricalDeepSeekMessage = requiresDeepSeekReasoning &&
                                              lastUserMessageIndex >= 0 &&
                                              messageIndex < lastUserMessageIndex;
            var skipDeepSeekToolCalls = requiresDeepSeekReasoning &&
                                        !isHistoricalDeepSeekMessage &&
                                        string.IsNullOrWhiteSpace(reasoningContent);
            foreach (var part in msg.Parts)
            {
                if (part.Type != "tool" || string.IsNullOrWhiteSpace(part.CallId))
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: Skipping part - type={part.Type}, callId=[{part.CallId ?? "null/empty"}]");
                    continue;
                }

                if (skipDeepSeekToolCalls)
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: Marking DeepSeek tool call as skipped because assistant reasoning is missing - tool={part.Tool}, callId={part.CallId}");
                    skippedDeepSeekToolCallIds.Add(part.CallId!);
                    continue;
                }

                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: Adding valid tool call - tool={part.Tool}, callId={part.CallId}");
                validToolCallIds.Add(part.CallId!);
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectValidToolCallIds: Exit - validCount={validToolCallIds.Count}, skippedCount={skippedDeepSeekToolCallIds.Count}");
        return (validToolCallIds, skippedDeepSeekToolCallIds);
    }

    private static HashSet<string> CollectToolResultCallIds(List<Message> messages)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[PROVIDERHTTPCHECK] CollectToolResultCallIds: Entry");
        var toolResultCallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (messages == null)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[PROVIDERHTTPCHECK] CollectToolResultCallIds: Exit - messages null");
            return toolResultCallIds;
        }

        foreach (var msg in messages)
        {
            if (!string.Equals(msg.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var part in msg.Parts)
            {
                if (part.Type != "tool" || string.IsNullOrWhiteSpace(part.CallId))
                {
                    continue;
                }

                toolResultCallIds.Add(part.CallId!);
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] CollectToolResultCallIds: Exit - count={toolResultCallIds.Count}");
        return toolResultCallIds;
    }

    private void ConvertMessageToOpenAi(
        Message msg,
        int messageIndex,
        bool requiresDeepSeekReasoning,
        int lastUserMessageIndex,
        HashSet<string> validToolCallIds,
        HashSet<string> skippedDeepSeekToolCallIds,
        HashSet<string> toolResultCallIds,
        List<OpenAIMessage> result)
    {
        var role = msg.Role switch
        {
            "user" => "user",
            "assistant" => "assistant",
            "system" => "system",
            "tool" => "tool",
            _ => "user"
        };

        var reasoningContent = ExtractReasoningContent(msg);
        var includeDeepSeekReasoning = requiresDeepSeekReasoning && messageIndex > lastUserMessageIndex;
        var isHistoricalDeepSeekMessage = requiresDeepSeekReasoning &&
                                          lastUserMessageIndex >= 0 &&
                                          messageIndex < lastUserMessageIndex;

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: messageIndex={messageIndex}, role={role}, hasReasoning={!string.IsNullOrWhiteSpace(reasoningContent)}, isHistorical={isHistoricalDeepSeekMessage}");

        if (role == "assistant")
        {
            var toolParts = msg.Parts
                .Where(p => p.Type == "tool" && !string.IsNullOrWhiteSpace(p.Tool) && !string.IsNullOrWhiteSpace(p.CallId))
                .ToList();

            // Drop orphaned tool calls (no matching tool result), e.g. a call left
            // pending when the user interrupted. Sending them triggers MiniMax 2013.
            var orphanedToolParts = toolParts.Where(p => !toolResultCallIds.Contains(p.CallId!)).ToList();
            if (orphanedToolParts.Count > 0)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: Dropping {orphanedToolParts.Count} orphaned tool call(s) with no matching result: [{string.Join(", ", orphanedToolParts.Select(p => p.CallId))}]");
                toolParts = toolParts.Where(p => toolResultCallIds.Contains(p.CallId!)).ToList();
            }

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: assistant message has {toolParts.Count} tool parts");
            if (toolParts.Count > 0)
            {
                ConvertAssistantMessageWithToolCalls(
                    msg, toolParts, reasoningContent,
                    isHistoricalDeepSeekMessage, requiresDeepSeekReasoning,
                    result);
                return;
            }
        }

        if (role == "tool")
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: tool message, validIds={validToolCallIds.Count}");
            ConvertToolMessage(msg, isHistoricalDeepSeekMessage,
                validToolCallIds, skippedDeepSeekToolCallIds, result);
            return;
        }

        var simpleContent = role == "assistant" ? StripInlineThinking(msg.Content) : msg.Content;
        var simpleReasoning = role == "assistant" && includeDeepSeekReasoning ? reasoningContent : null;

        // After dropping orphaned tool calls an assistant message can become empty.
        // Emitting an empty assistant message is invalid for some providers, so skip it.
        if (role == "assistant" && string.IsNullOrWhiteSpace(simpleContent) && string.IsNullOrWhiteSpace(simpleReasoning))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: Skipping empty assistant message (no content, no tool calls)");
            return;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertMessageToOpenAi: Adding simple message - role={role}, contentLength={simpleContent?.Length ?? 0}");
        result.Add(new OpenAIMessage
        {
            Role = role,
            Content = simpleContent,
            ReasoningContent = simpleReasoning
        });
    }

    private static void ConvertAssistantMessageWithToolCalls(
        Message msg,
        List<MessagePart> toolParts,
        string? reasoningContent,
        bool isHistoricalDeepSeekMessage,
        bool requiresDeepSeekReasoning,
        List<OpenAIMessage> result)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertAssistantMessageWithToolCalls: Entry - toolParts={toolParts.Count}, isHistorical={isHistoricalDeepSeekMessage}, requiresReasoning={requiresDeepSeekReasoning}");
        if (requiresDeepSeekReasoning && !isHistoricalDeepSeekMessage && string.IsNullOrWhiteSpace(reasoningContent))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertAssistantMessageWithToolCalls: Skipping - requires reasoning but none provided");
            return;
        }

        var toolCalls = toolParts.Select(BuildToolCallFromPart).ToList();
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertAssistantMessageWithToolCalls: Adding assistant message with {toolCalls.Count} tool calls");

        result.Add(new OpenAIMessage
        {
            Role = "assistant",
            Content = StripInlineThinking(msg.Content),
            ReasoningContent = isHistoricalDeepSeekMessage ? null : reasoningContent,
            ToolCalls = toolCalls
        });
    }

    private static OpenAIToolCall BuildToolCallFromPart(MessagePart part)
    {
        return new OpenAIToolCall
        {
            Id = part.CallId!,
            Type = "function",
            Function = new OpenAIFunctionCall
            {
                Name = part.Tool,
                Arguments = JsonSerializer.SerializeToElement(
                    JsonSerializer.Serialize(part.State?.Input ?? new Dictionary<string, object>()))
            }
        };
    }

    private static void ConvertToolMessage(
        Message msg,
        bool isHistoricalDeepSeekMessage,
        HashSet<string> validToolCallIds,
        HashSet<string> skippedDeepSeekToolCallIds,
        List<OpenAIMessage> result)
    {
        var toolCallId = msg.Parts
            .FirstOrDefault(p => p.Type == "tool" && p.CallId != null)
            ?.CallId;

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertToolMessage: toolCallId=[{toolCallId ?? "null"}], valid={validToolCallIds.Contains(toolCallId ?? "")}, skipped={skippedDeepSeekToolCallIds.Contains(toolCallId ?? "")}");

        if (toolCallId == null ||
            skippedDeepSeekToolCallIds.Contains(toolCallId) ||
            !validToolCallIds.Contains(toolCallId))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertToolMessage: Skipping tool message");
            return;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ConvertToolMessage: Adding tool message with callId={toolCallId}");
        result.Add(new OpenAIMessage
        {
            Role = "tool",
            Content = msg.Content,
            ToolCallId = toolCallId
        });
    }

    private static string? ExtractReasoningContent(Message message)
    {
        var reasoningParts = message.Parts
            .Where(part => part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text))
            .Select(part => part.Text!.Trim())
            .ToList();

        var (_, inlineReasoning) = SplitInlineThinking(message.Content);
        if (!string.IsNullOrWhiteSpace(inlineReasoning))
        {
            reasoningParts.Add(inlineReasoning);
        }

        if (reasoningParts.Count == 0)
        {
            return null;
        }

        return string.Join("\n", reasoningParts);
    }

    private static string StripInlineThinking(string? content)
    {
        return SplitInlineThinking(content).VisibleText;
    }

    private static (string VisibleText, string? Reasoning) SplitInlineThinking(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return (string.Empty, null);
        }

        var visible = content;
        var reasoning = new List<string>();
        var searchStart = 0;

        while (searchStart < visible.Length)
        {
            var openIndex = visible.IndexOf("<think>", searchStart, StringComparison.OrdinalIgnoreCase);
            if (openIndex < 0)
            {
                break;
            }

            var closeIndex = visible.IndexOf("</think>", openIndex + "<think>".Length, StringComparison.OrdinalIgnoreCase);
            if (closeIndex < 0)
            {
                break;
            }

            var reasoningStart = openIndex + "<think>".Length;
            var reasoningText = visible[reasoningStart..closeIndex].Trim();
            if (!string.IsNullOrWhiteSpace(reasoningText))
            {
                reasoning.Add(reasoningText);
            }

            var afterClose = closeIndex + "</think>".Length;
            visible = visible.Remove(openIndex, afterClose - openIndex);
            searchStart = openIndex;
        }

        return (visible.Trim(), reasoning.Count == 0 ? null : string.Join("\n", reasoning));
    }

    private Dictionary<string, object> ConvertSchema(JsonSchema schema)
    {
        var result = new Dictionary<string, object>
        {
            ["type"] = schema.Type,
            ["properties"] = ConvertProperties(schema.Properties),
            ["required"] = schema.Required,
            ["additionalProperties"] = schema.AdditionalProperties
        };

        // Remove empty collections
        if (schema.Required.Count == 0)
            result.Remove("required");
        if (!schema.AdditionalProperties)
            result.Remove("additionalProperties");

        return result;
    }

    private Dictionary<string, object> ConvertProperties(Dictionary<string, JsonSchemaProperty> properties)
    {
        return properties.ToDictionary(
            kvp => kvp.Key,
            kvp => (object)ConvertProperty(kvp.Value));
    }

    private Dictionary<string, object> ConvertProperty(JsonSchemaProperty property)
    {
        var result = new Dictionary<string, object>
        {
            ["type"] = property.Type,
            ["description"] = property.Description
        };

        // Handle enum
        if (property.Enum != null && property.Enum.Any())
        {
            result["enum"] = property.Enum;
        }

        // Handle array items
        if (property.Items != null)
        {
            result["items"] = ConvertSchema(property.Items);
        }

        // Handle nested object properties
        if (property.Type == "object" && property.Items == null)
        {
            // This is a nested object, we need to include its properties
            // However, JsonSchemaProperty doesn't have Properties, only Items
            // So we can't support nested objects directly in current schema model
            // For now, leave as object type without properties
        }

        // Remove description if empty
        if (string.IsNullOrEmpty(property.Description))
            result.Remove("description");

        return result;
    }

    // OpenAI API response classes
    private class OpenAIResponse
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("choices")]
        public List<OpenAIChoice>? Choices { get; set; }

        [JsonPropertyName("usage")]
        public OpenAIUsage? Usage { get; set; }
    }

    private class OpenAIChoice
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("message")]
        public OpenAIMessage? Message { get; set; }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; set; }
    }

    private class OpenAIStreamChunk
    {
        [JsonPropertyName("choices")]
        public List<OpenAIStreamChoice>? Choices { get; set; }

        [JsonPropertyName("usage")]
        public OpenAIUsage? Usage { get; set; }
    }

    private class OpenAIStreamChoice
    {
        [JsonPropertyName("delta")]
        public OpenAIStreamDelta? Delta { get; set; }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; set; }
    }

    private class OpenAIStreamDelta
    {
        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("reasoning")]
        public string? Reasoning { get; set; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; set; }

        [JsonPropertyName("tool_calls")]
        public List<OpenAIToolCallDelta>? ToolCalls { get; set; }
    }

    private class OpenAIMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("reasoning")]
        public string? Reasoning { get; set; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; set; }

        [JsonPropertyName("tool_calls")]
        public List<OpenAIToolCall>? ToolCalls { get; set; }

        [JsonPropertyName("tool_call_id")]
        public string? ToolCallId { get; set; }
    }

    private class OpenAIToolCall
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("function")]
        public OpenAIFunctionCall? Function { get; set; }
    }

    private class OpenAIToolCallDelta
    {
        [JsonPropertyName("index")]
        public int? Index { get; set; }

        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("function")]
        public OpenAIFunctionCallDelta? Function { get; set; }
    }

    private class OpenAIFunctionCall
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public JsonElement? Arguments { get; set; }
    }

    private class OpenAIFunctionCallDelta
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }
    }

    private class OpenAIUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("completion_tokens")]
        public int CompletionTokens { get; set; }

        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }

    private sealed class StreamingToolCallBuilder
    {
        private readonly StringBuilder _arguments = new();

        public string? Id { get; private set; }

        public string? Type { get; private set; }

        public string? Name { get; private set; }

        public void Apply(string? id, string? type, string? name, string? argumentsFragment)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                Id = id;
            }

            if (!string.IsNullOrWhiteSpace(type))
            {
                Type = type;
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                Name = name;
            }

            if (!string.IsNullOrEmpty(argumentsFragment))
            {
                _arguments.Append(argumentsFragment);
            }
        }

        public ToolCallRequest? ToToolCallRequest()
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return null;
            }

            var arguments = _arguments.Length == 0 ? "{}" : _arguments.ToString();
            return new ToolCallRequest
            {
                Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
                Tool = Name,
                Arguments = arguments
            };
        }
    }
}

