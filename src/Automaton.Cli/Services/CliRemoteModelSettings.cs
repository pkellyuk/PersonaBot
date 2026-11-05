using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

internal static class CliRemoteModelSettings
{
    // Identity includes the conversation binding and exact pair, never the label
    // or a mutable list index. A picker left open across a switch cannot select
    // a model for another conversation.
    internal static string Id(Guid binding, RemoteConversationModelOption option)
        => JsonSerializer.Serialize(new[] { binding.ToString("N"), option.ProviderKey ?? "", option.ModelId ?? "" });

    internal static IReadOnlyList<RemoteConversationModelOption> Options(RemoteConversationTranscript transcript)
        => (transcript.AvailableModels ?? []).Where(option => option != null &&
            (option.IsDefault && string.IsNullOrWhiteSpace(option.ProviderKey) && string.IsNullOrWhiteSpace(option.ModelId) ||
             !option.IsDefault && !string.IsNullOrWhiteSpace(option.ProviderKey) && !string.IsNullOrWhiteSpace(option.ModelId)))
            .DistinctBy(option => (option.ProviderKey ?? "", option.ModelId ?? "")).ToList();

    internal static RemoteConversationModelOption Choice(RemoteConversationTranscript transcript, Guid binding, string id)
        => Options(transcript).FirstOrDefault(option => Id(binding, option) == id)
            ?? throw new InvalidOperationException("That peer model choice is no longer available. Open the chat model picker again.");

    internal static RemoteConversationModelOption? Current(RemoteConversationTranscript transcript)
        => Options(transcript).FirstOrDefault(option => option.IsDefault
            ? string.IsNullOrWhiteSpace(transcript.SelectedProviderKey) && string.IsNullOrWhiteSpace(transcript.SelectedModelId)
            : option.ProviderKey == transcript.SelectedProviderKey && option.ModelId == transcript.SelectedModelId);

    internal static string NextEffort(RemoteConversationTranscript transcript)
    {
        var levels = Current(transcript)?.ReasoningEffortLevels;
        if (levels == null || levels.Count == 0 || levels.Any(level => ReasoningEffortSettings.Normalize(level) != level))
            throw new InvalidOperationException("The peer has not advertised supported effort levels. Update the owning device or configure effort there.");
        return ReasoningEffortSettings.Next(transcript.ReasoningEffort, levels);
    }
}
