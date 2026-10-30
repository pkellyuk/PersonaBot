using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Automaton.AI.Services;

/// <summary>
/// The optional request fields an endpoint has refused, and taking them back off a request.
///
/// Thinking levels add fields that llama-server reads and hosted endpoints may not:
/// <c>chat_template_kwargs</c> and <c>reasoning_budget_tokens</c>. Some hosted endpoints ignore
/// what they do not know; Azure answers 400 "Unrecognized request argument supplied" and the turn
/// fails (30 Oct 2026). The address cannot say which kind an endpoint is - relay.example.com is
/// llama-server behind a public name - so the endpoint's own answer decides. A field it refuses
/// is dropped, and remembered for that endpoint until Automaton restarts, because a chat builds a
/// new provider each turn and each of those would otherwise pay for the same refusal.
/// </summary>
public static class RejectedRequestArguments
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> RejectedByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] RefusalPhrases =
    {
        "unrecognized_request_argument",
        "unrecognized request argument",
        "unknown parameter",
        "unsupported parameter"
    };

    /// <summary>Whether this endpoint has already refused the field.</summary>
    public static bool IsRejected(string endpoint, string argument) =>
        RejectedByEndpoint.TryGetValue(endpoint, out var rejected) && rejected.ContainsKey(argument);

    /// <summary>Records a refusal, so later requests to the endpoint leave the field out.</summary>
    public static void Remember(string endpoint, string argument) =>
        RejectedByEndpoint.GetOrAdd(endpoint, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))[argument] = 0;

    /// <summary>
    /// The optional fields a 400's body says the endpoint will not take. Only fields in
    /// <paramref name="optional"/> are ever named, so nothing the request needs can be dropped.
    /// </summary>
    public static IReadOnlyList<string> Named(string? errorContent, IEnumerable<string> optional)
    {
        if (string.IsNullOrEmpty(errorContent) ||
            !RefusalPhrases.Any(phrase => errorContent.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
        {
            return Array.Empty<string>();
        }

        return optional
            .Where(name => Regex.IsMatch(errorContent, $@"\b{Regex.Escape(name)}\b", RegexOptions.CultureInvariant))
            .ToList();
    }

    /// <summary>The request with these top-level fields removed.</summary>
    public static string Without(string json, IEnumerable<string> arguments)
    {
        var body = JsonNode.Parse(json)?.AsObject()
            ?? throw new ArgumentException("The request body is not a JSON object.", nameof(json));

        foreach (var argument in arguments)
        {
            body.Remove(argument);
        }

        return body.ToJsonString();
    }
}
