using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;

namespace Automaton.Cli.Services;

/// <summary>Keeps settings/navigation usable when initial provider setup is skipped.</summary>
internal sealed class CliUnconfiguredProvider(string reason) : IAIProvider
{
    public string Id => "unconfigured";
    public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
        double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
        Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        => Task.FromException<AIResponse>(new InvalidOperationException(reason));
}
