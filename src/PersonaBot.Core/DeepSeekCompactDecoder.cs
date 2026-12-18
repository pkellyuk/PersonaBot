using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Automaton.Core.Interfaces;

namespace PersonaBot;

internal interface ICompactDecoder
{
    bool SingleFrame { get; }
    Task<string> DecodeFrameAsync(string prompt, string note, ToolAttachment? image, string grammar,
        CancellationToken token, int maxTokens, bool imageFirst, IReadOnlyList<ToolAttachment>? previous, bool retryTruncated);
}

public sealed partial class NumberedTargetDecoder : ICompactDecoder
{
    bool ICompactDecoder.SingleFrame => IsQwen4;
    Task<string> ICompactDecoder.DecodeFrameAsync(string prompt, string note, ToolAttachment? image, string grammar,
        CancellationToken token, int maxTokens, bool imageFirst, IReadOnlyList<ToolAttachment>? previous, bool retryTruncated)
        => DecodeFrameAsync(prompt, note, image, grammar, token, maxTokens, imageFirst, previous, retryTruncated);
}

// The remote path is separate from the loopback-only numbered target and planner APIs.
internal sealed class DeepSeekCompactDecoder(Func<string> key, string effort, HttpClient? client = null) : ICompactDecoder
{
    private static readonly HttpClient Api = new(new HttpClientHandler { AllowAutoRedirect = false });
    private const string Endpoint = "https://api.deepseek.com/chat/completions";
    public bool SingleFrame => true;
    internal Action<JsonElement>? OnUsage { get; init; }

    internal static bool Matches(Settings settings) =>
        settings.ProviderType == "openai-compatible" && settings.Model == "deepseek-flash" &&
        settings.BaseUrl.TrimEnd('/') is "https://api.deepseek.com" or "https://api.deepseek.com/v1";

    internal static ICompactDecoder? ForProvider(Settings settings)
    {
        if (!Matches(settings)) return NumberedTargetDecoder.ForLocalProvider(settings);
        return new DeepSeekCompactDecoder(() => Matches(settings) ? settings.ApiKey :
            throw new InvalidOperationException("Active provider changed."), settings.ReasoningEffort ?? "low");
    }

    internal static string[] Allowed(string grammar)
    {
        var root = grammar.Split('\n')[0];
        var names = new[] { "BEGIN", "WAIT", "FULL", "GRID", "ZOOM", "UP", "DOWN", "CLICK", "ANSWER" };
        var allowed = names.Where(n => root.Contains("\"" + n + "\"") || root.Contains("\"" + n + " \"")).ToList();
        if (root.Contains("input")) allowed.AddRange(["KEY", "TYPE"]);
        return allowed.ToArray();
    }

    internal static string ReadCommand(string json, string[] allowed)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Count() != 1 ||
            !doc.RootElement.TryGetProperty("command", out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Expected one desktop command.");
        var command = value.GetString()!.Trim().ReplaceLineEndings("\n");
        if (command.Split('\n').Any(line => !allowed.Contains(line.Split(' ', 2)[0])))
            throw new InvalidDataException("Unavailable desktop command.");
        CompactDesktop.Parse(command); // Validate every line before any dispatch.
        return command;
    }

    public async Task<string> DecodeFrameAsync(string prompt, string note, ToolAttachment? image, string grammar,
        CancellationToken token, int maxTokens, bool imageFirst, IReadOnlyList<ToolAttachment>? previous, bool retryTruncated)
    {
        var allowed = Allowed(grammar);
        var thinking = effort is not ("off" or "none" or "disabled");
        var secret = key();
        if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Missing DeepSeek API key.");
        static object Picture(ToolAttachment f) => new { type = "image_url", image_url = new { url = $"data:{f.ContentType};base64,{f.Content}" } };
        prompt += "\nReturn JSON only with one string field named command. Examples: {\"command\":\"FULL\"}, {\"command\":\"CLICK 500,500\"}, {\"command\":\"ANSWER verified value and source\"}. Only KEY and TYPE may share a batch. Every other command must be alone. The current allowed list overrides these examples.";
        var feedback = "";
        for (int attempt = 0; ; attempt++)
        {
            var parts = new List<object>();
            if (previous != null) parts.AddRange(previous.Select(Picture));
            if (imageFirst && image != null) parts.Add(Picture(image));
            parts.Add(new { type = "text", text = note + "\nAllowed now: " + string.Join(", ", allowed) +
                (attempt == 0 ? "" : "\nDiscarded previous response. " + feedback + " Select ONE command from the allowed list. No batch.") });
            if (!imageFirst && image != null) parts.Add(Picture(image));
            var body = new Dictionary<string, object>
            {
                ["model"] = "deepseek-flash",
                ["thinking"] = new { type = thinking ? "enabled" : "disabled" },
                ["response_format"] = new { type = "json_object" },
                ["max_tokens"] = thinking ? 2048 : maxTokens,
                ["messages"] = new object[] { new { role = "system", content = prompt }, new { role = "user", content = parts } }
            };
            if (thinking) body["reasoning_effort"] = effort is "high" or "max" ? effort : "low";
            else body["temperature"] = 0;
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            using var response = await (client ?? Api).SendAsync(request, token);
            if (response.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                throw new HttpRequestException("DeepSeek reports insufficient balance. Check billing at https://platform.deepseek.com/ before retrying.", null, response.StatusCode);
            response.EnsureSuccessStatusCode();
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            if (result.RootElement.TryGetProperty("usage", out var usage)) OnUsage?.Invoke(usage.Clone());
            var choice = result.RootElement.GetProperty("choices")[0];
            var finish = choice.GetProperty("finish_reason").GetString();
            if (finish == "length" && retryTruncated && attempt == 0) continue;
            if (finish != "stop") throw new InvalidDataException("Incomplete DeepSeek response. No actions dispatched.");
            try { return ReadCommand(choice.GetProperty("message").GetProperty("content").GetString() ?? "", allowed); }
            catch (Exception ex) when (attempt == 0 && ex is JsonException or InvalidDataException)
            {
                feedback = ex is InvalidDataException ? ex.Message : "Malformed JSON.";
            }
        }
    }
}
