using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliModelSelection(string ProviderKey, string ModelId, ProviderConfig Provider,
    string? Effort, int? OutputTokens, int ContextTokens, string? Notice)
{
    internal static CliModelSelection Resolve(AppConfig config, string? provider, string? model, string? effort, bool strict = false)
    {
        var resolved = ConversationModelResolver.Resolve(config, provider, model);
        if (strict && resolved.Substituted) throw new ArgumentException(resolved.SubstitutionReason);
        if (!resolved.ProviderConfig.Enabled || resolved.ModelId == ConversationModelResolver.UnknownModelId)
            throw new InvalidOperationException("Configure an enabled provider with a default model in the Providers page.");
        var notice = resolved.SubstitutionReason;
        var normalized = ReasoningEffortSettings.Normalize(effort);
        if (normalized != null && !ReasoningEffortSettings.LevelsFor(resolved.ProviderConfig).Contains(normalized))
        {
            if (strict) throw new ArgumentException($"Provider '{resolved.ProviderKey}' does not support reasoning effort '{normalized}'.");
            notice = $"{notice} Reasoning effort '{normalized}' is unavailable on '{resolved.ProviderKey}'; using the provider default.".Trim();
            normalized = null;
        }
        var output = resolved.ProviderConfig.MaxOutputTokens ?? config.Llm.MaxTokens;
        var context = resolved.ProviderConfig.MaxContextTokens ?? config.Llm.ContextLimitTokens;
        if (output is <= 0 || context <= 0) throw new InvalidOperationException("Model output and context limits must be positive.");
        return new(resolved.ProviderKey, resolved.ModelId, resolved.ProviderConfig, normalized, output, context, notice);
    }
}
