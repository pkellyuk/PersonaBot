using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Cli.Services;

internal sealed record CliModelCommand(string Action, string? Provider = null, string? Model = null, string Format = "text", int TimeoutSeconds = 30, int MaxTokens = 128)
{
    internal static CliModelCommand Parse(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("list" or "set" or "test"))
            throw new ArgumentException("Use models list|set|test [--provider ID] [--model ID] [--format text|json].");
        var result = new CliModelCommand(args[1]); var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option) || ++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Model options require one value and cannot be repeated.");
            result = option switch
            {
                "--provider" when CliConfigStore.ValidId(args[i]) => result with { Provider = args[i] },
                "--model" when result.Action != "list" && CliConfigStore.ValidId(args[i]) => result with { Model = args[i] },
                "--format" when args[i] is "text" or "json" => result with { Format = args[i] },
                "--timeout" when result.Action == "test" && int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 300 => result with { TimeoutSeconds = seconds },
                "--max-tokens" when result.Action == "test" && int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var cap) && cap is >= 1 and <= 4096 => result with { MaxTokens = cap },
                _ => throw new ArgumentException("Invalid model option. Use --provider ID, --model ID, --format text|json; test also accepts --timeout 1..300 and --max-tokens 1..4096.")
            };
        }
        if (result.Action == "set" && result.Provider == null) throw new ArgumentException("models set requires --provider ID and optionally --model ID.");
        return result;
    }

    private static bool Supported(ProviderConfig provider) => provider.Type?.ToLowerInvariant() == "mock" || Automaton.Core.Models.ProviderTypes.IsOpenAIHttp(provider.Type);

    internal static CliModelSelection Select(AppConfig config, string? provider, string? model)
    {
        // Explicit identities must never be silently substituted with another endpoint.
        if (provider != null && (!config.Providers.TryGetValue(provider, out var definition) || !definition.Enabled))
            throw new ArgumentException("Choose an existing enabled provider ID; IDs are case-sensitive.");
        var id = provider ?? ConversationModelResolver.ResolveDefault(config).ProviderKey;
        CliModelSelection selected;
        try { selected = CliModelSelection.Resolve(config, id, model, null, strict: true); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        { throw new ArgumentException("Choose an enabled provider with a usable model and positive output/context limits."); }
        if (selected.ProviderKey != id) throw new ArgumentException("Provider identity could not be resolved exactly.");
        if (!Supported(selected.Provider)) throw new ArgumentException("This provider type is not supported by the CLI.");
        return selected;
    }

    internal static async Task<int> DispatchAsync(CliModelCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            if (command.Action == "set")
            {
                var selected = CliConfigStore.SetModelSelection(command.Provider!, command.Model, token);
                data = new { provider = selected.ProviderKey, model = selected.ModelId, updated = true };
            }
            else
            {
                var config = CliConfigStore.InspectConfiguration();
                if (command.Action == "list")
                {
                    if (command.Provider != null && (config == null || !config.Providers.ContainsKey(command.Provider)))
                        throw new ArgumentException("The selected provider ID does not exist; IDs are case-sensitive.");
                    var active = config != null && config.Providers.Values.Any(p => p.Enabled) ? ConversationModelResolver.ResolveDefault(config) : null;
                    data = new { configured = config != null, scope = "Configured provider/model choices only; no endpoint discovery or network request.",
                        providers = config?.Providers.Where(pair => command.Provider == null || pair.Key == command.Provider)
                            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new
                            {
                                id = pair.Key, type = pair.Value.Type, enabled = pair.Value.Enabled, supported = Supported(pair.Value),
                                model = ConversationModelResolver.ResolveProviderModelId(config, pair.Key, pair.Value),
                                active = active?.ProviderKey == pair.Key, outputTokens = pair.Value.MaxOutputTokens ?? config.Llm.MaxTokens,
                                contextTokens = pair.Value.MaxContextTokens ?? config.Llm.ContextLimitTokens,
                                effortLevels = ReasoningEffortSettings.LevelsFor(pair.Value)
                            }).ToArray() ?? [] };
                }
                else
                {
                    if (config == null) throw new ArgumentException("Configure a provider before testing a model.");
                    var selected = Select(config, command.Provider, command.Model);
                    if (selected.Provider.Type?.ToLowerInvariant() != "mock" &&
                        (!Uri.TryCreate(selected.Provider.BaseUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")))
                        throw new ArgumentException("The selected provider requires an absolute HTTP(S) endpoint.");
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
                    await using var budget = new CliExecutionBudget(new(1, 1, 4096), deadline.Token);
                    using var scope = ExecutionBudgetScope.Enter(budget);
                    var client = new HttpClient(new CliModelResponseHandler(new SocketsHttpHandler { UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(30) },
                        new(256 * 1024, 64 * 1024, TimeSpan.FromMinutes(6)))) { Timeout = Timeout.InfiniteTimeSpan };
                    await using var factory = new CliOwnedProviderFactory(NullLoggerFactory.Instance, deadline.Token, client);
                    try
                    {
                        var provider = CliBudgetedProvider.Wrap(factory.CreateProvider(selected.ProviderKey, selected.Provider));
                        var response = await provider.GenerateResponseAsync([new() { Role = "user", Content = "Reply with OK. Do not use tools." }], [], selected.ModelId,
                            maxTokens: Math.Min(command.MaxTokens, selected.OutputTokens ?? command.MaxTokens), cancellationToken: budget.Token,
                            textDeltaCallback: static _ => { }).ConfigureAwait(false);
                        budget.Check();
                        if (response == null || string.IsNullOrWhiteSpace(response.Text) || response.ToolCalls is { Count: > 0 })
                            throw new InvalidOperationException("The model did not return a usable text response.");
                        data = new { provider = selected.ProviderKey, model = selected.ModelId, status = "passed", requests = budget.Usage.Requests,
                            scope = "One bounded text request; no tools, chat persistence or default-setting changes. Response text omitted." };
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { exit = 124; message = "Model test timed out."; }
                    catch (Exception) { exit = 1; message = "Model test failed. Check endpoint access, credentials, model availability and response limits; response text and provider diagnostics were omitted."; }
                }
            }
        }
        catch (OperationCanceledException) { exit = 130; message = "Model operation cancelled."; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception) { exit = 1; message = "Model operation failed. Check CLI profile access and configuration; private settings were omitted."; }
        WriteResult(command, output, error, exit, data, message); return exit;
    }

    internal static void WriteResult(CliModelCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, command = "models " + command.Action, exitCode = exit, data, error = message }));
        else if (message != null) error.WriteLine(Pages.SearchPage.Clean(message, 4096));
        else output.WriteLine(Pages.SearchPage.Clean(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }), 100000));
    }
}
