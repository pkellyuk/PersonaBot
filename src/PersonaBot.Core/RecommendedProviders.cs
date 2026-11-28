using System.Diagnostics;
using Automaton.Core.Models;

namespace PersonaBot;

/// <summary>
/// An AI provider and model PersonaBot recommends: what to fill in (provider type, address, model), why, and where to
/// get a key. Shown in the setup wizard and in Settings → AI provider.
/// </summary>
public sealed record RecommendedProvider(
    string Name,
    string ModelName,
    string ProviderType,
    string BaseUrl,
    string Model,
    string Why,
    string KeysUrl,
    string DocsUrl,
    string Icon,
    IReadOnlyList<string> ThinkingLevels,
    ReasoningEffortFormat ThinkingFormat = ReasoningEffortFormat.Standard)
{
    public override string ToString() => Name;
}

public static class RecommendedProviders
{
    private static readonly IReadOnlyList<string> OffLowHighMax = ["none", "low", "high", "max"];
    private static readonly IReadOnlyList<string> LowToMax = ["low", "medium", "high", "xhigh", "max"];
    private static readonly IReadOnlyList<string> LowToHigh = ["low", "medium", "high"];

    /// <summary>
    /// DeepSeek Flash, checked against DeepSeek's docs on 16 Nov 2026
    /// (api-docs.deepseek.com, quick_start/pricing and guides/vision): model "deepseek-flash" (DeepSeek-V4.1-Flash; the
    /// older "deepseek-v4-flash" is a retired alias routed to it), OpenAI-format address https://api.deepseek.com, and
    /// it accepts images, which PersonaBot needs for screenshots (DeepSeek's Pro model doesn't).
    /// </summary>
    public static RecommendedProvider DeepSeekFlash { get; } =
        new("DeepSeek", "DeepSeek Flash", "openai-compatible", "https://api.deepseek.com", "deepseek-flash",
            Loc.Mark("Sees screenshots, costs very little, and it's what we use ourselves."),
            "https://platform.deepseek.com/api_keys", "https://api-docs.deepseek.com/", "deepseek", OffLowHighMax);

    // Model defaults and key pages follow Nod's API-key connection presets where the endpoint accepts PersonaBot's formats.
    public static readonly IReadOnlyList<RecommendedProvider> All =
    [
        DeepSeekFlash,
        new("OpenAI", "GPT-6.2 Sol", "openai-responses", "https://api.openai.com/v1", "gpt-6.2-sol", "",
            "https://platform.openai.com/api-keys", "https://platform.openai.com/docs/", "openai", LowToMax),
        Chat("Google Gemini", "Gemini 4 Argon", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-argon",
            "https://aistudio.google.com/api-keys", "https://ai.google.dev/gemini-api/docs/openai", "google", LowToHigh),
        Chat("OpenRouter", "GPT-6.1 Sol", "https://openrouter.ai/api/v1", "openai/gpt-6.1-sol",
            "https://openrouter.ai/settings/keys", "https://openrouter.ai/docs/guides/best-practices/reasoning-tokens", "openrouter",
            LowToMax, ReasoningEffortFormat.Nested),
        Chat("Anthropic via OpenRouter", "Claude Opus 5.5", "https://openrouter.ai/api/v1", "anthropic/claude-opus-5.5",
            "https://openrouter.ai/settings/keys", "https://openrouter.ai/anthropic/claude-opus-5.5", "anthropic",
            LowToMax, ReasoningEffortFormat.Nested),
        // The router picks the model for this alias, so it has no fixed set of effort levels.
        Chat("Hostinger AI Router", "Hostinger default", "https://router.hostinger.com/v1", "default-hostinger",
            "https://hpanel.hostinger.com/ai-router", "https://www.hostinger.com/ai-router", "hostinger", []),
        Chat("Fireworks AI", "Kimi K3", "https://api.fireworks.ai/inference/v1", "accounts/fireworks/models/kimi-k3",
            "https://app.fireworks.ai/settings/users/api-keys", "https://docs.fireworks.ai/api-reference/post-chatcompletions", "fireworks", OffLowHighMax),
        Chat("Meta", "Muse Spark 1.3", "https://api.meta.ai/v1", "muse-spark-1.3",
            "https://dev.meta.ai", "https://dev.meta.ai/docs/reasoning", "meta", ["minimal", "low", "medium", "high", "xhigh", "max"]),
        Chat("Mistral", "Mistral Large 4", "https://api.mistral.ai/v1", "mistral-large-4",
            "https://console.mistral.ai/api-keys", "https://docs.mistral.ai/inference/conversations/reasoning", "mistral", LowToHigh),
        Chat("Moonshot AI", "Kimi K3", "https://api.moonshot.ai/v1", "kimi-k3",
            "https://platform.moonshot.ai/console/api-keys", "https://huggingface.co/moonshotai/Kimi-K3", "moonshot", ["low", "high", "max"]),
        Chat("Together AI", "Kimi K3", "https://api.together.xyz/v1", "moonshotai/Kimi-K3",
            "https://api.together.ai/settings/projects/~current/api-keys", "https://www.together.ai/blog/kimi-k3-guide", "together",
            OffLowHighMax, ReasoningEffortFormat.Together),
        Chat("Vercel AI Gateway", "GPT-6.1 Sol", "https://ai-gateway.vercel.sh/v1", "openai/gpt-6.1-sol",
            "https://vercel.com/dashboard/ai-gateway", "https://vercel.com/docs/ai-gateway/models-and-providers/reasoning", "vercel",
            LowToMax, ReasoningEffortFormat.Nested),
        Chat("xAI", "Grok 4.7", "https://api.x.ai/v1", "grok-4.7",
            "https://console.x.ai", "https://docs.x.ai/developers/model-capabilities/text/reasoning", "xai",
            ["low", "medium", "high", "xhigh"])
    ];

    private static RecommendedProvider Chat(string name, string modelName, string url, string model, string keys,
        string docs, string icon, IReadOnlyList<string> levels, ReasoningEffortFormat format = ReasoningEffortFormat.Standard) =>
        new(name, modelName, "openai-compatible", url, model, "", keys, docs, icon, levels, format);

    /// <summary>
    /// The recommendation these settings already use, or null. DeepSeek accepts both base paths.
    /// </summary>
    public static RecommendedProvider? Matching(string? baseUrl, string? model, string? providerType = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model)) return null;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var given)) return null;
        foreach (var provider in All)
        {
            if (providerType != null && provider.ProviderType != providerType) continue;
            // A retired alias of the same model counts too (deepseek-v4-flash is served by deepseek-flash).
            var sameModel = string.Equals(model.Trim(), provider.Model, StringComparison.OrdinalIgnoreCase)
                || provider.Model == "deepseek-flash" && string.Equals(model.Trim(), "deepseek-v4-flash", StringComparison.OrdinalIgnoreCase);
            if (sameModel && Settings.SameProviderOrigin(given.AbsoluteUri, provider.BaseUrl) &&
                (given.AbsolutePath.TrimEnd('/') == new Uri(provider.BaseUrl).AbsolutePath.TrimEnd('/') ||
                    provider == DeepSeekFlash && given.AbsolutePath.TrimEnd('/') == "/v1"))
            {
                Trace.WriteLine($"RecommendedProviders.Matching: {baseUrl} {model} is {provider.ModelName}");
                return provider;
            }
        }
        return null;
    }
}
