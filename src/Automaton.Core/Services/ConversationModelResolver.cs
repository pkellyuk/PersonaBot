using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// The single answer to "which provider and model does this conversation use".
///
/// This logic used to exist in four places - the turn runner, two transcript
/// builders and the desktop view-model - and they had drifted apart. The worst
/// pair sat in the same file: the picker's "Default (...)" label was built from
/// <see cref="AppConfig.DefaultProvider"/> while the turn beside it resolved
/// from the legacy <see cref="LlmConfig.Provider"/> field. With those two
/// pointing at different providers the UI named one model and another answered,
/// which is exactly what a chat labelled "llamacpp: qwen3.6" being served by
/// deepseek-v4-flash looked like from the outside.
///
/// Everything now routes through here, so a disagreement between the label and
/// the turn is a bug in one call site rather than a difference of opinion.
/// </summary>
public static class ConversationModelResolver
{
    /// <summary>Model id used when a config names no usable model at all.</summary>
    public const string UnknownModelId = "unknown";

    /// <summary>Provider key used when a config has no usable provider at all.</summary>
    public const string UnknownProviderKey = "unknown";

    /// <summary>
    /// Resolves the provider and model for a conversation.
    /// </summary>
    /// <param name="config">The configuration to resolve against. Required.</param>
    /// <param name="requestedProviderKey">
    /// The conversation's provider override, or null/blank for "use the default".
    /// </param>
    /// <param name="requestedModelId">
    /// The conversation's model override, or null/blank for "use the provider's own".
    /// </param>
    public static ConversationModelResolution Resolve(
        AppConfig config,
        string? requestedProviderKey,
        string? requestedModelId)
    {
        AutomatonDebug.Log(
            $"[ModelResolver] Enter {nameof(Resolve)} - requestedProvider='{requestedProviderKey}', requestedModel='{requestedModelId}'");

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var requested = (requestedProviderKey ?? string.Empty).Trim();
        var defaultSelection = ResolveDefault(config);

        // An override that still names a usable provider is honoured as-is. This is
        // the only branch where the conversation's own model id survives: if we have
        // to change the provider underneath it, that model id belonged to a different
        // endpoint and carrying it across is how a request ends up asking provider A
        // for provider B's model.
        if (requested.Length > 0
            && TryGetEnabledProvider(config, requested, out var matchedKey, out var matchedConfig))
        {
            var modelId = string.IsNullOrWhiteSpace(requestedModelId)
                ? ResolveProviderModelId(config, matchedKey, matchedConfig)
                : requestedModelId.Trim();

            var resolution = new ConversationModelResolution(
                matchedKey,
                modelId,
                matchedConfig,
                IsDefaultSelection(defaultSelection, matchedKey, modelId),
                requested,
                requestedModelId,
                Substituted: false,
                SubstitutionReason: null);

            AutomatonDebug.Log($"[ModelResolver] Exit {nameof(Resolve)} - {resolution.Describe()}");
            return resolution;
        }

        var reason = requested.Length == 0
            ? null
            : config.Providers.ContainsKey(requested)
                ? $"provider '{requested}' is disabled on this device"
                : $"provider '{requested}' does not exist on this device";

        if (reason != null)
        {
            AutomatonDebug.LogWarning(
                $"[ModelResolver] {nameof(Resolve)}: {reason} - falling back to the default provider and DISCARDING the requested model id '{requestedModelId}'");
        }

        var fallback = new ConversationModelResolution(
            defaultSelection.ProviderKey,
            defaultSelection.ModelId,
            defaultSelection.ProviderConfig,
            IsDefault: true,
            requested.Length == 0 ? null : requested,
            requestedModelId,
            Substituted: reason != null,
            SubstitutionReason: reason);

        AutomatonDebug.Log($"[ModelResolver] Exit {nameof(Resolve)} - {fallback.Describe()}");
        return fallback;
    }

    /// <summary>
    /// The provider and model a conversation with no override uses.
    /// <see cref="AppConfig.DefaultProvider"/> is the only opinion consulted -
    /// the legacy <see cref="LlmConfig.Provider"/> field is deliberately not,
    /// because it is not what the Settings screen's "Default" tick writes.
    /// </summary>
    public static ConversationModelResolution ResolveDefault(AppConfig config)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (TryGetEnabledProvider(config, config.DefaultProvider, out var defaultKey, out var defaultConfig))
        {
            return new ConversationModelResolution(
                defaultKey,
                ResolveProviderModelId(config, defaultKey, defaultConfig),
                defaultConfig,
                IsDefault: true,
                RequestedProviderKey: null,
                RequestedModelId: null,
                Substituted: false,
                SubstitutionReason: null);
        }

        var firstEnabled = config.Providers.FirstOrDefault(provider => provider.Value.Enabled);
        if (!string.IsNullOrWhiteSpace(firstEnabled.Key))
        {
            AutomatonDebug.LogWarning(
                $"[ModelResolver] {nameof(ResolveDefault)}: default provider '{config.DefaultProvider}' is missing or disabled, using first enabled provider '{firstEnabled.Key}'");

            return new ConversationModelResolution(
                firstEnabled.Key,
                ResolveProviderModelId(config, firstEnabled.Key, firstEnabled.Value),
                firstEnabled.Value,
                IsDefault: true,
                RequestedProviderKey: null,
                RequestedModelId: null,
                Substituted: false,
                SubstitutionReason: null);
        }

        AutomatonDebug.LogError($"[ModelResolver] {nameof(ResolveDefault)}: no enabled provider exists in this configuration");
        return new ConversationModelResolution(
            UnknownProviderKey,
            string.IsNullOrWhiteSpace(config.Llm?.Model) ? UnknownModelId : config.Llm.Model.Trim(),
            new ProviderConfig { Enabled = false },
            IsDefault: true,
            RequestedProviderKey: null,
            RequestedModelId: null,
            Substituted: false,
            SubstitutionReason: "no enabled provider is configured");
    }

    /// <summary>
    /// The model id a provider uses when a conversation does not override it.
    /// </summary>
    public static string ResolveProviderModelId(AppConfig config, string providerKey, ProviderConfig providerConfig)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (providerConfig == null)
        {
            throw new ArgumentNullException(nameof(providerConfig));
        }

        if (!string.IsNullOrWhiteSpace(providerConfig.DefaultModel))
        {
            return providerConfig.DefaultModel.Trim();
        }

        // Only the default provider may inherit the legacy top-level model, which is
        // what that field has always meant.
        if (string.Equals(providerKey, config.DefaultProvider, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(config.Llm?.Model))
        {
            return config.Llm.Model.Trim();
        }

        return UnknownModelId;
    }

    /// <summary>
    /// Builds the picker's options: the default entry first, then every other
    /// enabled provider. The default entry is labelled so it cannot be mistaken
    /// for a concrete pick of the same provider.
    /// </summary>
    public static List<RemoteConversationModelOption> BuildModelOptions(AppConfig config)
    {
        AutomatonDebug.Log($"[ModelResolver] Enter {nameof(BuildModelOptions)}");

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var options = new List<RemoteConversationModelOption>();
        var defaultSelection = ResolveDefault(config);

        options.Add(new RemoteConversationModelOption
        {
            ProviderKey = null,
            ModelId = null,
            Label = FormatDefaultLabel(defaultSelection.ProviderKey, defaultSelection.ModelId),
            IsDefault = true,
            ReasoningEffortLevels = ReasoningEffortSettings.LevelsFor(defaultSelection.ProviderConfig).ToList()
        });

        foreach (var provider in config.Providers)
        {
            if (!provider.Value.Enabled)
            {
                continue;
            }

            var modelId = ResolveProviderModelId(config, provider.Key, provider.Value);
            if (IsDefaultSelection(defaultSelection, provider.Key, modelId))
            {
                continue;
            }

            options.Add(new RemoteConversationModelOption
            {
                ProviderKey = provider.Key,
                ModelId = modelId,
                Label = FormatProviderLabel(provider.Key, modelId),
                IsDefault = false,
                ReasoningEffortLevels = ReasoningEffortSettings.LevelsFor(provider.Value).ToList()
            });
        }

        AutomatonDebug.Log($"[ModelResolver] Exit {nameof(BuildModelOptions)} - {options.Count} option(s), default={defaultSelection.ProviderKey}:{defaultSelection.ModelId}");
        return options;
    }

    /// <summary>
    /// The label for the "follow the default" entry. It keeps the "Default" word
    /// attached to the provider and model so no caller can render it as though
    /// the user had pinned that pair - the old label was stripped back to
    /// "provider: model" for display, which read identically to a real choice.
    /// </summary>
    public static string FormatDefaultLabel(string providerKey, string modelId) =>
        $"Default ({FormatProviderLabel(providerKey, modelId)})";

    /// <summary>The label for a concrete provider and model pair.</summary>
    public static string FormatProviderLabel(string providerKey, string modelId) =>
        $"{providerKey}: {modelId}";

    private static bool IsDefaultSelection(ConversationModelResolution defaultSelection, string providerKey, string modelId) =>
        string.Equals(providerKey, defaultSelection.ProviderKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(modelId, defaultSelection.ModelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Looks a provider up case-insensitively, so a key that differs only in case
    /// between two devices resolves rather than silently falling back.
    /// </summary>
    private static bool TryGetEnabledProvider(
        AppConfig config,
        string? providerKey,
        out string matchedKey,
        out ProviderConfig matchedConfig)
    {
        matchedKey = string.Empty;
        matchedConfig = new ProviderConfig();

        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        var wanted = providerKey.Trim();

        if (config.Providers.TryGetValue(wanted, out var exact))
        {
            matchedKey = wanted;
            matchedConfig = exact;
            return exact.Enabled;
        }

        foreach (var provider in config.Providers)
        {
            if (!string.Equals(provider.Key, wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedKey = provider.Key;
            matchedConfig = provider.Value;
            return provider.Value.Enabled;
        }

        return false;
    }
}

/// <summary>
/// What a conversation actually runs on, and whether that is what it asked for.
/// </summary>
/// <param name="ProviderKey">The provider that will serve the turn.</param>
/// <param name="ModelId">The model id that will be sent to it.</param>
/// <param name="ProviderConfig">That provider's configuration.</param>
/// <param name="IsDefault">True when this is the configuration's default selection.</param>
/// <param name="RequestedProviderKey">The override that was asked for, if any.</param>
/// <param name="RequestedModelId">The model override that was asked for, if any.</param>
/// <param name="Substituted">True when the request could not be honoured.</param>
/// <param name="SubstitutionReason">Why it could not, for the user and the log.</param>
public sealed record ConversationModelResolution(
    string ProviderKey,
    string ModelId,
    ProviderConfig ProviderConfig,
    bool IsDefault,
    string? RequestedProviderKey,
    string? RequestedModelId,
    bool Substituted,
    string? SubstitutionReason)
{
    /// <summary>
    /// Where the turn is actually sent. Shown in the UI because a provider's
    /// name says nothing about where it points - a provider called "llamacpp"
    /// can be a public endpoint, and only the URL gives that away.
    /// </summary>
    public string? BaseUrl => ProviderConfig?.BaseUrl;

    /// <summary>One line for the log, naming the endpoint as well as the model.</summary>
    public string Describe() =>
        $"provider={ProviderKey}, model={ModelId}, baseUrl={BaseUrl ?? "(none)"}, isDefault={IsDefault}, substituted={Substituted}{(SubstitutionReason == null ? string.Empty : $", reason={SubstitutionReason}")}";
}
