using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.AI.Interfaces;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public sealed class GetSecondOpinionTool : BaseTool<GetSecondOpinionToolParameters>
{
    private readonly IConfigService _configService;
    private readonly IProviderFactory _providerFactory;

    public GetSecondOpinionTool(IConfigService configService, IProviderFactory providerFactory)
    {
        _configService = configService;
        _providerFactory = providerFactory;

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["query"] = Property("string", "The specific question or problem to send to the alternate enabled LLM providers."),
                ["currentAnswer"] = Property("string", "Optional current draft answer or reasoning to give the alternate providers additional context.")
            },
            new List<string> { "query" });
    }

    public override string Id => "get_second_opinion";

    public override string Description =>
        "Queries the other enabled LLM providers in parallel for independent second opinions and returns their responses.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(GetSecondOpinionToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Query))
        {
            throw new ArgumentException("query is required");
        }

        var config = _configService.LoadOrCreateConfig();
        var currentProviderId = string.IsNullOrWhiteSpace(config.Llm.Provider)
            ? config.DefaultProvider
            : config.Llm.Provider;

        var alternateProviders = config.Providers
            .Where(kvp => kvp.Key != currentProviderId && kvp.Value.Enabled)
            .ToList();

        if (alternateProviders.Count == 0)
        {
            return new ToolResult
            {
                Title = "Second opinion unavailable",
                Output = "No alternate enabled providers are configured. Enable at least one additional provider in Settings to use get_second_opinion."
            };
        }

        var opinionTasks = alternateProviders
            .Select(provider => QueryProviderOpinionAsync(provider.Key, provider.Value, config, parameters, context))
            .ToList();

        var opinions = (await Task.WhenAll(opinionTasks))
            .Where(opinion => opinion != null)
            .Cast<ProviderOpinion>()
            .ToList();

        if (opinions.Count == 0)
        {
            return new ToolResult
            {
                Title = "Second opinion unavailable",
                Output = "The alternate providers did not return a usable second-opinion response."
            };
        }

        var allOpinions = string.Join(
            $"{Environment.NewLine}{Environment.NewLine}---{Environment.NewLine}{Environment.NewLine}",
            opinions.Select(opinion =>
                $"Provider: {opinion.ProviderId}{Environment.NewLine}{Environment.NewLine}{opinion.Response}"));

        SendToolUpdate(
            context,
            $"Second-opinion responses received from {opinions.Count} provider(s).");

        return new ToolResult
        {
            Title = opinions.Count == 1 ? "Second opinion" : "Second opinions",
            Output = allOpinions,
            Metadata = new Dictionary<string, object>
            {
                ["providerCount"] = opinions.Count,
                ["providers"] = opinions.Select(opinion => opinion.ProviderId).ToList()
            }
        };
    }

    private async Task<ProviderOpinion?> QueryProviderOpinionAsync(
        string providerId,
        ProviderConfig providerConfig,
        AppConfig config,
        GetSecondOpinionToolParameters parameters,
        ToolContext context)
    {
        var opinionMessages = BuildOpinionMessages(parameters.Query, parameters.CurrentAnswer);
        SendToolUpdate(
            context,
            $"Second opinion request -> {providerId}{Environment.NewLine}{Environment.NewLine}{FormatMessages(opinionMessages)}");

        var partialResponse = new StringBuilder();

        try
        {
            var provider = _providerFactory.CreateProvider(providerId, providerConfig);
            var response = await provider.GenerateResponseAsync(
                opinionMessages,
                new Dictionary<string, JsonSchema>(),
                providerConfig.DefaultModel ?? config.Llm.Model,
                temperature: 0.4,
                maxTokens: 1200,
                cancellationToken: context.CancellationToken,
                textDeltaCallback: delta => partialResponse.Append(delta));

            var text = GetUsableResponseText(response, partialResponse);
            if (string.IsNullOrWhiteSpace(text))
            {
                SendToolUpdate(context, BuildUnusableAnswerMessage(providerId, response, partialResponse));
                return null;
            }

            SendToolUpdate(
                context,
                $"Second opinion response <- {providerId}{Environment.NewLine}{Environment.NewLine}{text}");
            return new ProviderOpinion(providerId, text);
        }
        catch (Exception ex)
        {
            SendToolUpdate(context, BuildProviderErrorMessage(providerId, ex, partialResponse));
            return null;
        }
    }

    private static List<Message> BuildOpinionMessages(string query, string? currentAnswer)
    {
        var messages = new List<Message>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content = "You are an independent reviewer providing a concise second opinion. Respond with your best answer."
            },
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content = string.IsNullOrWhiteSpace(currentAnswer)
                    ? query
                    : $"Question:{Environment.NewLine}{query}{Environment.NewLine}{Environment.NewLine}Current draft answer to review:{Environment.NewLine}{currentAnswer}"
            }
        };

        return messages;
    }

    private static string? GetUsableResponseText(AIResponse response, StringBuilder partialText)
    {
        var text = response.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var partial = partialText.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(partial))
        {
            return partial;
        }

        var reasoning = response.Reasoning?.Trim();
        return string.IsNullOrWhiteSpace(reasoning) ? null : reasoning;
    }

    private static string BuildUnusableAnswerMessage(string providerId, AIResponse response, StringBuilder partialResponse)
    {
        var details = BuildResponseDiagnostics(response, partialResponse);
        return $"{providerId} did not return a usable answer.{Environment.NewLine}{Environment.NewLine}{details}";
    }

    private static string BuildProviderErrorMessage(string providerId, Exception ex, StringBuilder partialResponse)
    {
        var partial = partialResponse.ToString().Trim();
        return string.IsNullOrWhiteSpace(partial)
            ? $"{providerId} failed while generating a second opinion: {ex.Message}"
            : $"{providerId} failed while generating a second opinion: {ex.Message}{Environment.NewLine}{Environment.NewLine}Partial response:{Environment.NewLine}{partial}";
    }

    private static string BuildResponseDiagnostics(AIResponse response, StringBuilder partialText)
    {
        var sections = new List<string>();

        if (!string.IsNullOrWhiteSpace(response.FinishReason))
        {
            sections.Add($"Finish reason: {response.FinishReason}");
        }

        var partial = partialText.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(partial))
        {
            sections.Add($"Partial response:{Environment.NewLine}{partial}");
        }

        if (!string.IsNullOrWhiteSpace(response.Reasoning))
        {
            sections.Add($"Reasoning:{Environment.NewLine}{response.Reasoning.Trim()}");
        }

        if (response.ToolCalls.Count > 0)
        {
            sections.Add($"Tool calls returned: {response.ToolCalls.Count}");
        }

        return sections.Count == 0
            ? "No text, reasoning, or partial output was returned."
            : string.Join($"{Environment.NewLine}{Environment.NewLine}", sections);
    }

    private static string FormatMessages(IReadOnlyList<Message> messages)
    {
        return string.Join(
            $"{Environment.NewLine}{Environment.NewLine}",
            messages.Select(message => $"{message.Role.ToUpperInvariant()}:{Environment.NewLine}{message.Content}"));
    }

    private static void SendToolUpdate(ToolContext context, string content)
    {
        context.UIMessageCallback?.Invoke(new UIMessage
        {
            Type = UIMessageType.ToolMessage,
            Content = content,
            Role = "tool",
            ToolName = "get_second_opinion"
        });
    }

    private sealed record ProviderOpinion(string ProviderId, string Response);
}
