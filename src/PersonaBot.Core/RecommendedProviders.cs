using System.Diagnostics;

namespace PersonaBot;

/// <summary>
/// An AI provider and model PersonaBot recommends: what to fill in (provider type, address, model), why, and where to
/// get a key. Shown in the setup wizard and in Settings → AI provider, and on personabot.uk (site/index.html keeps its
/// own copy: change both).
/// </summary>
public sealed record RecommendedProvider(
    string Name,
    string ModelName,
    string ProviderType,
    string BaseUrl,
    string Model,
    string Why,
    string KeysUrl,
    string DocsUrl);

public static class RecommendedProviders
{
    /// <summary>
    /// DeepSeek Flash, checked against DeepSeek's docs on 16 Nov 2026
    /// (api-docs.deepseek.com, quick_start/pricing and guides/vision): model "deepseek-flash" (DeepSeek-V4.1-Flash; the
    /// older "deepseek-v4-flash" is a retired alias routed to it), OpenAI-format address https://api.deepseek.com, and
    /// it accepts images, which PersonaBot needs for screenshots (DeepSeek's Pro model doesn't).
    /// </summary>
    public static RecommendedProvider DeepSeekFlash { get; } =
        new("DeepSeek", "DeepSeek Flash", "openai-compatible", "https://api.deepseek.com", "deepseek-flash",
            Loc.Mark("Sees screenshots, costs very little, and it's what we use ourselves."),
            "https://platform.deepseek.com/api_keys", "https://api-docs.deepseek.com/");

    public static readonly IReadOnlyList<RecommendedProvider> All = [DeepSeekFlash];

    /// <summary>
    /// The recommendation these settings already use (same host and model, any /v1 suffix or trailing slash), or null.
    /// </summary>
    public static RecommendedProvider? Matching(string? baseUrl, string? model)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model)) return null;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var given)) return null;
        foreach (var provider in All)
        {
            var host = new Uri(provider.BaseUrl).Host;
            // A retired alias of the same model counts too (deepseek-v4-flash is served by deepseek-flash).
            var sameModel = string.Equals(model.Trim(), provider.Model, StringComparison.OrdinalIgnoreCase)
                || provider.Model == "deepseek-flash" && string.Equals(model.Trim(), "deepseek-v4-flash", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(given.Host, host, StringComparison.OrdinalIgnoreCase) && sameModel)
            {
                Trace.WriteLine($"RecommendedProviders.Matching: {baseUrl} {model} is {provider.ModelName}");
                return provider;
            }
        }
        return null;
    }
}
