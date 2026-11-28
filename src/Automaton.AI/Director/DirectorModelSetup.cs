using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>
/// Everything the Director's choice of model decides, built in one place so a change swaps it
/// whole: the provider it talks to, the conversation limits, and the private app config its
/// turn processor runs under (which knows only this one provider, under
/// <see cref="DirectorModelSetup.DirectorProviderKey"/>).
/// </summary>
/// <param name="ModelId">The model id sent to the provider, and saved as the conversation's model.</param>
/// <param name="IsHosted">True for one of the app's providers, false for the Director's own local server.</param>
/// <param name="Description">Where the Director is talking, for logs and the status line. Never holds a key.</param>
/// <param name="Signature">Changes whenever anything that affects a request changes, keys included (hashed).</param>
public sealed record DirectorModelSetup(
    string ModelId,
    bool IsHosted,
    string Description,
    string Signature,
    ProviderConfig ProviderConfig,
    LlmConfig LlmConfig,
    AppConfig AppConfig)
{
    /// <summary>
    /// The one provider key in the Director's private config, for the local server and a hosted
    /// provider alike. Saved in its conversation state, so it must never change.
    /// </summary>
    public const string DirectorProviderKey = "director-local";

    /// <summary>
    /// The setup <paramref name="director"/> asks for. A provider that is missing, disabled or
    /// has no model falls back to the local server, and <see cref="Description"/> says why.
    /// </summary>
    public static DirectorModelSetup Build(AppConfig appConfig, DirectorConfig? director)
    {
        if (appConfig == null)
        {
            throw new ArgumentNullException(nameof(appConfig));
        }

        director ??= new DirectorConfig();
        var providerKey = director.Provider?.Trim();
        if (string.IsNullOrEmpty(providerKey))
        {
            return BuildLocal(appConfig, director, null);
        }

        AutomatonDebug.Log($"DirectorModelSetup.Build: Entry - provider '{providerKey}'");
        var match = appConfig.Providers?
            .FirstOrDefault(pair => string.Equals(pair.Key, providerKey, StringComparison.OrdinalIgnoreCase)) ?? default;
        if (match.Value == null)
        {
            AutomatonDebug.LogWarning($"DirectorModelSetup.Build: Exit - provider '{providerKey}' is not configured; using the local server");
            return BuildLocal(appConfig, director, $"provider '{providerKey}' is not configured");
        }

        if (!match.Value.Enabled)
        {
            AutomatonDebug.LogWarning($"DirectorModelSetup.Build: Exit - provider '{match.Key}' is disabled; using the local server");
            return BuildLocal(appConfig, director, $"provider '{match.Key}' is disabled");
        }

        var modelId = !string.IsNullOrWhiteSpace(director.ProviderModel)
            ? director.ProviderModel.Trim()
            : ConversationModelResolver.ResolveProviderModelId(appConfig, match.Key, match.Value);
        if (string.IsNullOrWhiteSpace(modelId) || string.Equals(modelId, ConversationModelResolver.UnknownModelId, StringComparison.Ordinal))
        {
            AutomatonDebug.LogWarning($"DirectorModelSetup.Build: Exit - provider '{match.Key}' names no model; using the local server");
            return BuildLocal(appConfig, director, $"provider '{match.Key}' names no model");
        }

        return BuildHosted(appConfig, director, match.Key, match.Value, modelId);
    }

    private static DirectorModelSetup BuildHosted(AppConfig appConfig, DirectorConfig director, string providerKey, ProviderConfig source, string modelId)
    {
        var maxTokens = director.ProviderMaxTokens > 0 ? director.ProviderMaxTokens : 4096;
        var contextLimit = director.ProviderContextLimitTokens > 0 ? director.ProviderContextLimitTokens : 65536;
        if (source.MaxContextTokens is > 0 && source.MaxContextTokens.Value < contextLimit)
        {
            // Never plan for more than the model can read.
            contextLimit = source.MaxContextTokens.Value;
        }

        if (source.MaxOutputTokens is > 0 && source.MaxOutputTokens.Value < maxTokens)
        {
            maxTokens = source.MaxOutputTokens.Value;
        }

        // A copy: the provider belongs to the app config every chat shares.
        var copy = new ProviderConfig
        {
            Type = source.Type,
            ApiKey = source.ApiKey,
            BaseUrl = source.BaseUrl,
            DefaultModel = modelId,
            MaxContextTokens = contextLimit,
            MaxOutputTokens = maxTokens,
            ReasoningEffortLevels = source.ReasoningEffortLevels?.ToList(),
            ReasoningEffortFormat = source.ReasoningEffortFormat,
            Enabled = true,
            SuggestReplies = false,
            IsCloud = source.IsCloud,
            RequestParameters = source.RequestParameters == null
                ? new Dictionary<string, JsonElement>()
                : new Dictionary<string, JsonElement>(source.RequestParameters)
        };

        var effort = ReasoningEffortSettings.Normalize(director.ProviderReasoningEffort);
        var providerConfig = ReasoningEffortSettings.ApplyTo(copy, effort);
        var llm = new LlmConfig
        {
            Provider = DirectorProviderKey,
            Model = modelId,
            Temperature = director.Temperature,
            MaxTokens = maxTokens,
            ContextLimitTokens = contextLimit,
            // A larger model with a larger window can carry more of the recent exchange
            // through compaction than the 8K local one.
            RecentMessagesToKeep = Math.Min(appConfig.Llm?.RecentMessagesToKeep ?? 24, 24),
            SummaryMaxCharacters = Math.Min(appConfig.Llm?.SummaryMaxCharacters ?? 6_000, 6_000)
        };

        var description = $"{providerKey} ({modelId}, thinking {effort ?? "as the provider sets it"})";
        var setup = new DirectorModelSetup(
            modelId,
            IsHosted: true,
            description,
            BuildSignature(providerConfig, llm, "hosted", providerKey),
            providerConfig,
            llm,
            PrivateAppConfig(appConfig, director, providerConfig, llm));
        AutomatonDebug.Log($"DirectorModelSetup.Build: Exit - {description}, maxTokens={maxTokens}, context={contextLimit}");
        return setup;
    }

    /// <summary>The Director's own local server (<see cref="DirectorConfig.BaseUrl"/>), as it has always run.</summary>
    public static DirectorModelSetup BuildLocal(AppConfig appConfig, DirectorConfig director, string? fallbackReason)
    {
        if (appConfig == null)
        {
            throw new ArgumentNullException(nameof(appConfig));
        }

        director ??= new DirectorConfig();
        var providerConfig = new ProviderConfig
        {
            Type = "openai-compatible",
            BaseUrl = director.BaseUrl,

            // Empty for its own server, which is started without --api-key; set when the
            // Director shares a server that was started with one.
            ApiKey = string.IsNullOrWhiteSpace(director.ApiKey) ? null : director.ApiKey,
            DefaultModel = director.Model,
            MaxContextTokens = director.ContextLimitTokens,

            // Thinking off per request. Its own server has the equivalent flags, but a
            // shared chat server does not, and a thinking Director never gets to speaking.
            RequestParameters = director.RequestParameters ?? DirectorConfig.DefaultRequestParameters(),
            Enabled = true
        };
        var llm = new LlmConfig
        {
            Provider = DirectorProviderKey,
            Model = director.Model,
            Temperature = director.Temperature,
            MaxTokens = director.MaxTokens,
            ContextLimitTokens = director.ContextLimitTokens,
            RecentMessagesToKeep = Math.Min(appConfig.Llm?.RecentMessagesToKeep ?? 8, 8),
            SummaryMaxCharacters = Math.Min(appConfig.Llm?.SummaryMaxCharacters ?? 2_000, 2_000)
        };

        var description = fallbackReason == null
            ? $"the local server {director.BaseUrl} ({director.Model})"
            : $"the local server {director.BaseUrl} ({director.Model}) - {fallbackReason}";
        return new DirectorModelSetup(
            director.Model,
            IsHosted: false,
            description,
            BuildSignature(providerConfig, llm, "local", fallbackReason ?? string.Empty),
            providerConfig,
            llm,
            PrivateAppConfig(appConfig, director, providerConfig, llm));
    }

    private static AppConfig PrivateAppConfig(AppConfig appConfig, DirectorConfig director, ProviderConfig providerConfig, LlmConfig llm) => new()
    {
        EnableDirectorFullToolAccess = appConfig.EnableDirectorFullToolAccess,
        DefaultProvider = DirectorProviderKey,
        Llm = llm,
        Providers = new Dictionary<string, ProviderConfig>
        {
            [DirectorProviderKey] = providerConfig
        },
        Director = director
    };

    /// <summary>A fingerprint of every field a request depends on. The key is hashed so the signature can be logged.</summary>
    private static string BuildSignature(ProviderConfig provider, LlmConfig llm, string kind, string extra)
    {
        var keyHash = string.IsNullOrEmpty(provider.ApiKey)
            ? "nokey"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider.ApiKey)))[..12];
        var parameters = JsonSerializer.Serialize(provider.RequestParameters?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value.GetRawText()) ?? new Dictionary<string, string>());
        return string.Join('|',
            kind,
            extra,
            provider.Type,
            provider.BaseUrl,
            keyHash,
            provider.DefaultModel,
            provider.MaxContextTokens,
            provider.MaxOutputTokens,
            parameters,
            llm.Temperature,
            llm.MaxTokens,
            llm.ContextLimitTokens,
            llm.RecentMessagesToKeep,
            llm.SummaryMaxCharacters);
    }
}
