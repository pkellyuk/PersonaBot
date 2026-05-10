using Automaton.AI.Interfaces;
using Automaton.AI.Providers;
using Automaton.Core.Models;
using Microsoft.Extensions.Logging;

namespace Automaton.AI.Services;

/// <summary>
/// Default implementation of provider factory.
/// </summary>
public class ProviderFactory : IProviderFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public ProviderFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    public IAIProvider CreateProvider(string providerId, ProviderConfig config)
    {
        // Check API key requirements based on provider type
        var providerType = config.Type.ToLowerInvariant();

        if (providerType == "openai" && string.IsNullOrEmpty(config.ApiKey))
        {
            throw new ArgumentException($"API key is required for provider: {providerId}");
        }

        // OpenAI-compatible endpoints require a base URL.
        if ((providerType == "llamacpp" || providerType == "openai-compatible" || providerType == "openai_compatible")
            && string.IsNullOrEmpty(config.BaseUrl))
        {
            throw new ArgumentException($"Base URL is required for provider: {providerId}");
        }

        return providerType switch
        {
            "mock" => CreateMockProvider(providerId, config),
            "llamacpp" => CreateLlamaCppProvider(providerId, config),
            "openai-compatible" => CreateLlamaCppProvider(providerId, config),
            "openai_compatible" => CreateLlamaCppProvider(providerId, config),
            _ => throw new NotSupportedException($"Provider type not supported: {config.Type}")
        };
    }

    private IAIProvider CreateMockProvider(string providerId, ProviderConfig config)
    {
        var logger = _loggerFactory.CreateLogger<MockProvider>();
        return new MockProvider(logger);
    }

    private IAIProvider CreateLlamaCppProvider(string providerId, ProviderConfig config)
    {
        var logger = _loggerFactory.CreateLogger<LlamaCppHttpProvider>();
        return new LlamaCppHttpProvider(config.BaseUrl!, config.ApiKey, config.RequestParameters, logger);
    }
}
