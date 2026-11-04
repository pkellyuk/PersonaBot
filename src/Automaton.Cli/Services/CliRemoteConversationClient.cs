using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Uses the existing correlated conversation RPC, including its model and folder metadata.</summary>
internal sealed class CliRemoteConversationClient(RemoteSessionService sessions, CliRemoteInteractionBridge interactions)
{
    internal async Task<ReplySuggestionBody> SuggestAsync(string peer, string peerName, string stateId, string name, string folder,
        CancellationToken token, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(peer) || string.IsNullOrWhiteSpace(stateId)) throw new ArgumentException("An exact peer and conversation are required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        var input = new SessionInputBody { Kind = SessionInputBody.KindConversationSuggestReply, StateId = stateId,
            DisplayName = name, FallbackWorkingDirectory = folder };
        try
        {
            // This protocol operation cannot ask questions or execute tools.
            // Do not occupy the interactive send bridge while metadata polls run.
            var result = await sessions.QueryAsync(peer, peerName, input, recordInSession: false, cancellationToken: deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!result.Success || result.Output.Length > 4096) return ReplySuggestionBody.Skipped("peer suggestion unavailable");
            using var document = JsonDocument.Parse(result.Output, new() { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return ReplySuggestionBody.Skipped("invalid peer suggestion");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (document.RootElement.EnumerateObject().Any(property => !names.Add(property.Name))) return ReplySuggestionBody.Skipped("ambiguous peer suggestion");
            var body = JsonSerializer.Deserialize<ReplySuggestionBody>(result.Output, new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 4 });
            return CliReplySuggestions.Clean(body?.Suggestion);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return ReplySuggestionBody.Skipped("peer suggestion timed out"); }
        catch (JsonException) { return ReplySuggestionBody.Skipped("invalid peer suggestion"); }
    }

    internal async Task<RemoteConversationTranscript> ConfigureAsync(string peer, string peerName, SessionInputBody input, CancellationToken token)
    {
        if (input.Kind != SessionInputBody.KindConversationConfigure || string.IsNullOrWhiteSpace(input.StateId))
            throw new ArgumentException("A peer conversation configuration target is required.");
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(TimeSpan.FromSeconds(15));
        RemoteCommandResult result;
        try
        {
            result = await interactions.RunAsync(peer, input, ct => sessions.QueryAsync(peer, peerName, input,
                recordInSession: false, cancellationToken: ct), bound.Token, allowPrompts: false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The peer settings outcome is unconfirmed. Refresh before trying again."); }
        if (!result.Success) throw new IOException($"Could not change the peer conversation settings: {result.Output}");
        return Parse(result.Output, input.StateId);
    }

    internal async Task<RemoteConversationTranscript> FetchAsync(string peer, string peerName, string stateId,
        string name, CancellationToken token, string? emptyFolder = null, TimeSpan? timeout = null, string? advertisedProjectId = null)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        var input = new SessionInputBody { Kind = SessionInputBody.KindConversationGet, StateId = stateId, DisplayName = name };
        RemoteCommandResult result;
        try
        {
            result = await interactions.RunAsync(peer, input, ct => sessions.QueryAsync(peer, peerName, input,
                recordInSession: false, cancellationToken: ct), bound.Token, allowPrompts: false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The peer did not return its conversation in time."); }
        if (!result.Success)
        {
            // Current peers explicitly report unsaved new threads this way. Only
            // an advertised peer folder permits opening that new thread.
            if (!string.IsNullOrWhiteSpace(emptyFolder) && result.Output.StartsWith("No saved conversation found for ", StringComparison.Ordinal))
                return new() { StateId = stateId, DisplayName = name, Directory = emptyFolder, Worktree = emptyFolder };
            throw new IOException($"Could not load the peer conversation: {result.Output}");
        }
        return Parse(result.Output, stateId, advertisedProjectId);
    }

    internal static RemoteConversationTranscript Parse(string json, string stateId, string? advertisedProjectId = null)
    {
        RemoteConversationTranscript? transcript;
        try { transcript = JsonSerializer.Deserialize<RemoteConversationTranscript>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException ex) { throw new InvalidDataException("The peer returned an unreadable transcript.", ex); }
        if (transcript == null || string.IsNullOrWhiteSpace(transcript.StateId) ||
            !(transcript.StateId == stateId || transcript.SessionId == stateId ||
                stateId is "workspace" or "desktop" && transcript.StateId == "desktop_default" ||
                MatchesAdvertisedThread(transcript.StateId, stateId, advertisedProjectId)))
            throw new InvalidDataException("The peer returned a different conversation. The current transcript was preserved.");
        if (transcript.HasMore) throw new InvalidDataException("The peer returned a partial transcript; refresh a full copy before continuing.");
        transcript.Messages ??= [];
        foreach (var message in transcript.Messages)
        {
            if (message == null) throw new InvalidDataException("The peer transcript contains an invalid message.");
            message.Content ??= string.Empty;
            message.Role ??= string.Empty;
            message.Parts ??= [];
            message.Attachments ??= [];
            if (message.Parts.Any(part => part == null) || message.Attachments.Any(attachment => attachment == null))
                throw new InvalidDataException("The peer transcript contains invalid message metadata.");
        }
        return transcript;
    }

    private static bool MatchesAdvertisedThread(string returned, string requested, string? advertisedProjectId)
    {
        // Desktop advertises Thread.Id but resolves it to this saved-state key.
        // Accept only this exact convention for the advertised project/thread.
        if (!Guid.TryParse(requested, out var thread) || !Guid.TryParse(advertisedProjectId, out var project)) return false;
        var parts = returned.Replace('\\', '/').Split('/');
        return parts.Length == 3 && parts[0] == "projects" && Guid.TryParse(parts[1], out var owner) && owner == project &&
            string.Equals(parts[2], thread.ToString("D") + ".json", StringComparison.OrdinalIgnoreCase);
    }

    internal static List<Message> Messages(RemoteConversationTranscript transcript) => transcript.Messages.Select(message =>
        new Message { Id = message.Id, Role = message.Role, Content = message.Content, Parts = message.Parts, Attachments = message.Attachments }).ToList();
}
