using System.Text;
using System.Text.Json;
using Automaton.Core.Interfaces;

namespace Automaton.Core.Services;

public enum ConversationCompressionMode
{
    Summary,
    Shorthand
}

public readonly record struct CompressionOperationResult(
    bool Applied,
    int EstimatedTokens,
    int TriggerTokens,
    bool UsedFallback = false);

public static class ContextCompressor
{
    public static bool CompressIfNeeded(
        ToolContext context,
        ConversationCompressionSettings settings,
        ConversationCompressionMode mode,
        out int estimatedTokens,
        out int triggerTokens)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }
        
        AutomatonDebug.Log($"ContextCompressor.CompressIfNeeded: Entry - mode={mode}, messageCount={context.Messages?.Count ?? 0}");
        var result = mode switch
        {
            ConversationCompressionMode.Shorthand => ShorthandContextCompressor.CompressIfNeeded(context, settings, out estimatedTokens, out triggerTokens),
            _ => ConversationContextCompressor.CompressIfNeeded(context, settings, out estimatedTokens, out triggerTokens)
        };
        AutomatonDebug.Log($"ContextCompressor.CompressIfNeeded: Exiting - result={result}, estimatedTokens={estimatedTokens}, triggerTokens={triggerTokens}");
        return result;
    }

    public static bool ForceCompact(
        ToolContext context,
        ConversationCompressionSettings settings,
        ConversationCompressionMode mode,
        out int estimatedTokens,
        out int triggerTokens)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }
        
        AutomatonDebug.Log($"ContextCompressor.ForceCompact: Entry - mode={mode}, messageCount={context.Messages?.Count ?? 0}");
        var result = mode switch
        {
            ConversationCompressionMode.Shorthand => ShorthandContextCompressor.ForceCompact(context, settings, out estimatedTokens, out triggerTokens),
            _ => ConversationContextCompressor.ForceCompact(context, settings, out estimatedTokens, out triggerTokens)
        };
        AutomatonDebug.Log($"ContextCompressor.ForceCompact: Exiting - result={result}");
        return result;
    }

    public static string GetDisplayName(ConversationCompressionMode mode)
    {
        AutomatonDebug.Log($"ContextCompressor.GetDisplayName: Entry - mode={mode}");
        var result = mode switch
        {
            ConversationCompressionMode.Shorthand => "shorthand",
            _ => "summary"
        };
        AutomatonDebug.Log($"ContextCompressor.GetDisplayName: Exiting - result={result}");
        return result;
    }
}

public static class CompressionSupport
{
    private static readonly string[] SummaryHeaders =
    [
        "[Compressed conversation summary]",
        "[Compressed shorthand context]"
    ];

    public static bool Compress(
        ToolContext context,
        ConversationCompressionSettings settings,
        bool force,
        Func<IReadOnlyList<Message>, ConversationCompressionSettings, int, int, string> buildSummary,
        out int estimatedTokens,
        out int triggerTokens)
    {
        estimatedTokens = EstimateTokens(context.Messages);
        triggerTokens = settings.GetCompressionTriggerTokens();

        if (!force && estimatedTokens <= triggerTokens)
        {
            return false;
        }

        var slices = CreateCompressionSlices(context.Messages, settings, estimatedTokens, triggerTokens);
        if (slices == null)
        {
            return false;
        }

        var summary = buildSummary(slices.Compressible, settings, estimatedTokens, triggerTokens);
        if (string.IsNullOrWhiteSpace(summary))
        {
            return false;
        }

        context.Messages = ApplySummary(slices, summary);
        return true;
    }

    public static async Task<CompressionOperationResult> CompressAsync(
        ToolContext context,
        ConversationCompressionSettings settings,
        bool force,
        Func<IReadOnlyList<Message>, ConversationCompressionSettings, int, int, string> buildFallbackSummary,
        Func<IReadOnlyList<Message>, ConversationCompressionSettings, int, int, CancellationToken, Task<string?>> buildSummaryAsync,
        CancellationToken cancellationToken = default)
    {
        var estimatedTokens = EstimateTokens(context.Messages);
        var triggerTokens = settings.GetCompressionTriggerTokens();

        if (!force && estimatedTokens <= triggerTokens)
        {
            return new CompressionOperationResult(false, estimatedTokens, triggerTokens);
        }

        var slices = CreateCompressionSlices(context.Messages, settings, estimatedTokens, triggerTokens);
        if (slices == null)
        {
            return new CompressionOperationResult(false, estimatedTokens, triggerTokens);
        }

        var usedFallback = false;
        string? summary = null;

        try
        {
            summary = await buildSummaryAsync(
                slices.Compressible,
                settings,
                estimatedTokens,
                triggerTokens,
                cancellationToken);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CompressionSupport.CompressAsync: AI summary generation failed: {ex.Message}. Falling back to simple summary.");
            // Fall through to use fallback summary
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = buildFallbackSummary(slices.Compressible, settings, estimatedTokens, triggerTokens);
            usedFallback = !string.IsNullOrWhiteSpace(summary);
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            return new CompressionOperationResult(false, estimatedTokens, triggerTokens, usedFallback);
        }

        context.Messages = ApplySummary(slices, summary);
        return new CompressionOperationResult(true, estimatedTokens, triggerTokens, usedFallback);
    }

    public static int EstimateTokens(IEnumerable<Message> messages)
    {
        var total = 0;
        foreach (var message in messages ?? [])
        {
            total += EstimateTokens(message);
        }

        return total;
    }

    public static bool IsCompressedSummary(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        return SummaryHeaders.Any(header => content.StartsWith(header, StringComparison.Ordinal));
    }

    public static string MergeSummary(string existingContent, string summary)
    {
        var baseContent = RemoveExistingSummary(existingContent);
        if (string.IsNullOrWhiteSpace(baseContent))
        {
            return summary;
        }

        return $"{baseContent.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{summary}";
    }

    public static string NormalizeInlineText(string? text, int maxLength)
    {
        var normalized = (text ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return Truncate(normalized, maxLength);
    }

    public static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        return text[..Math.Max(maxLength - 3, 0)] + "...";
    }

    public static string SummarizeToolNames(Message message)
    {
        return string.Join(
            ",",
            (message.Parts ?? [])
                .Where(part => !string.IsNullOrWhiteSpace(part.Tool))
                .Select(part => part.Tool!)
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public static List<Message> CompressMessages(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens,
        Func<IReadOnlyList<Message>, ConversationCompressionSettings, int, int, string> buildSummary)
    {
        var slices = CreateCompressionSlices(messages, settings, estimatedTokens, triggerTokens);
        if (slices == null)
        {
            return messages.ToList();
        }

        var summary = buildSummary(slices.Compressible, settings, estimatedTokens, triggerTokens);
        if (string.IsNullOrWhiteSpace(summary))
        {
            return messages.ToList();
        }

        return ApplySummary(slices, summary);
    }

    public static string MergeSummaryBodyWithHeader(string header, string body, int estimatedTokens, int triggerTokens)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        return $"{header}{Environment.NewLine}TOK {estimatedTokens}>{triggerTokens}; older ctx compacted.{Environment.NewLine}{body.Trim()}";
    }

    public static string SummarizeToolInput(Dictionary<string, object>? input, int maxValueLength = 40)
    {
        if (input == null || input.Count == 0)
        {
            return string.Empty;
        }

        string[] preferredKeys =
        [
            "filePath", "path", "offset", "limit", "pattern", "command", "url",
            "workingFolder", "goalId", "question", "query", "name", "id"
        ];

        var emitted = new List<string>();
        foreach (var key in preferredKeys)
        {
            if (!input.TryGetValue(key, out var rawValue))
            {
                continue;
            }

            var value = ExtractInlineValue(rawValue);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            emitted.Add($"{ShortenKey(key)}={Truncate(value, maxValueLength)}");
            if (emitted.Count >= 4)
            {
                break;
            }
        }

        return string.Join(" ", emitted);
    }

    private static CompressionSlices? CreateCompressionSlices(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens)
    {
        if (messages.Count <= 2)
        {
            return null;
        }

        var leadingSystemCount = messages.TakeWhile(message => message.Role == "system").Count();
        var nonSystemCount = messages.Count - leadingSystemCount;
        if (nonSystemCount <= 1)
        {
            return null;
        }

        var recentToKeep = DetermineRecentMessagesToKeep(
            messages,
            settings,
            leadingSystemCount,
            nonSystemCount,
            estimatedTokens,
            triggerTokens);
        
        // Ensure at least one user message is preserved to satisfy AI provider templates
        // that expect a user query in messages (fixes "No user query found in messages" error)
        var compressibleCountWithoutUser = nonSystemCount - recentToKeep;
        var preservedSuffixStart = leadingSystemCount + compressibleCountWithoutUser;
        var preservedSuffix = messages.Skip(preservedSuffixStart).ToList();
        
        if (!preservedSuffix.Any(m => m.Role == "user"))
        {
            // Find the most recent user message and include it
            var nonSystemMessages = messages.Skip(leadingSystemCount).ToList();
            var lastUserIndex = -1;
            for (var i = nonSystemMessages.Count - 1; i >= 0; i--)
            {
                if (nonSystemMessages[i].Role == "user")
                {
                    lastUserIndex = i;
                    break;
                }
            }
            
            // If there's a user message in the compressible range, include it
            // Use <= to ensure the user message itself is preserved (off-by-one fix)
            if (lastUserIndex >= 0 && lastUserIndex <= compressibleCountWithoutUser)
            {
                // Include the user message by reducing compressible count
                compressibleCountWithoutUser = lastUserIndex;
                recentToKeep = nonSystemCount - compressibleCountWithoutUser;
            }
        }
        
        var compressibleCount = nonSystemCount - recentToKeep;
        if (compressibleCount <= 0)
        {
            return null;
        }

        return new CompressionSlices(
            messages.Take(leadingSystemCount).ToList(),
            messages.Skip(leadingSystemCount).Take(compressibleCount).ToList(),
            messages.Skip(leadingSystemCount + compressibleCount).ToList());
    }

    private static int DetermineRecentMessagesToKeep(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int leadingSystemCount,
        int nonSystemCount,
        int estimatedTokens,
        int triggerTokens)
    {
        var configuredRecentToKeep = Math.Clamp(settings.RecentMessagesToKeep, 1, Math.Max(nonSystemCount - 1, 1));
        if (configuredRecentToKeep <= 1)
        {
            return 1;
        }

        if (triggerTokens == int.MaxValue || estimatedTokens <= triggerTokens)
        {
            return configuredRecentToKeep;
        }

        var targetPostCompressionTokens = settings.GetDesiredPostCompressionTokens();
        if (targetPostCompressionTokens == int.MaxValue)
        {
            return configuredRecentToKeep;
        }

        var prefixTokens = 0;
        for (var index = 0; index < leadingSystemCount; index++)
        {
            prefixTokens += EstimateTokens(messages[index]);
        }

        var summaryBudgetTokens = EstimateSummaryBudgetTokens(settings);
        var availableRecentTokens = targetPostCompressionTokens - prefixTokens - summaryBudgetTokens;
        if (availableRecentTokens <= 0)
        {
            return 1;
        }

        var recentToKeep = 0;
        var recentTokenTotal = 0;
        for (var index = messages.Count - 1; index >= leadingSystemCount && recentToKeep < configuredRecentToKeep; index--)
        {
            var messageTokens = EstimateTokens(messages[index]);
            if (recentToKeep > 0 && recentTokenTotal + messageTokens > availableRecentTokens)
            {
                break;
            }

            recentTokenTotal += messageTokens;
            recentToKeep++;
        }

        return Math.Max(1, recentToKeep);
    }

    private static List<Message> ApplySummary(CompressionSlices slices, string summary)
    {
        var result = new List<Message>(slices.PreservedPrefix.Count + slices.PreservedSuffix.Count);
        if (slices.PreservedPrefix.Count > 0)
        {
            result.AddRange(slices.PreservedPrefix.Take(slices.PreservedPrefix.Count - 1));
            var summaryHost = slices.PreservedPrefix[^1];
            result.Add(new Message
            {
                Id = summaryHost.Id,
                Role = summaryHost.Role,
                Content = MergeSummary(summaryHost.Content, summary),
                Parts = summaryHost.Parts
            });
        }
        else
        {
            result.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content = summary
            });
        }

        result.AddRange(slices.PreservedSuffix);
        return result;
    }

    private static string RemoveExistingSummary(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var index = FindFirstSummaryIndex(content);
        return index >= 0
            ? content[..index].TrimEnd()
            : content;
    }

    private static int FindFirstSummaryIndex(string content)
    {
        var bestIndex = -1;
        foreach (var header in SummaryHeaders)
        {
            var leadingIndex = content.StartsWith(header, StringComparison.Ordinal)
                ? 0
                : content.IndexOf($"{Environment.NewLine}{Environment.NewLine}{header}", StringComparison.Ordinal);

            if (leadingIndex < 0)
            {
                continue;
            }

            if (bestIndex < 0 || leadingIndex < bestIndex)
            {
                bestIndex = leadingIndex;
            }
        }

        return bestIndex;
    }

    private static int EstimateSerializedTokens(object? value)
    {
        if (value == null)
        {
            return 0;
        }

        try
        {
            return EstimateTextTokens(JsonSerializer.Serialize(value));
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// The estimate for a loose piece of text, on the same four-characters-per-token rule
    /// the message estimate uses. Public so a reply still streaming in can be counted with
    /// the same ruler as the messages already settled in the context.
    /// </summary>
    public static int EstimateTextTokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        return (int)Math.Ceiling(value.Length / 4.0);
    }

    private static int EstimateSummaryBudgetTokens(ConversationCompressionSettings settings)
    {
        return EstimateTextTokens(new string('x', settings.GetAdaptiveSummaryCharacterLimit())) + 48;
    }

    /// <summary>
    /// The flat per-message charge in the estimate, on top of role and text. Named so a
    /// live count of an unsettled message can charge the same amount.
    /// </summary>
    public const int MessageOverheadTokens = 12;

    private static int EstimateTokens(Message message)
    {
        if (message == null)
        {
            return 0;
        }

        var total = MessageOverheadTokens;
        total += EstimateTextTokens(message.Role);
        total += EstimateTextTokens(message.Content);

        foreach (var part in message.Parts ?? [])
        {
            total += 6;
            total += EstimateTextTokens(part.Type);
            total += EstimateTextTokens(part.Text);
            total += EstimateTextTokens(part.Tool);
            total += EstimateTextTokens(part.CallId);

            if (part.State != null)
            {
                total += EstimateTextTokens(part.State.Status);
                total += EstimateSerializedTokens(part.State.Input);
                total += EstimateTextTokens(part.State.Output);
                total += EstimateTextTokens(part.State.Error);
                total += EstimateTextTokens(part.State.Title);
            }
        }

        return total;
    }

    private static string ExtractInlineValue(object? value)
    {
        if (value == null)
        {
            return string.Empty;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString() ?? string.Empty,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
                _ => CompressionSupport.NormalizeInlineText(element.GetRawText(), 40)
            };
        }

        return value switch
        {
            string text => text,
            bool boolean => boolean ? "true" : "false",
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string ShortenKey(string key)
    {
        return key switch
        {
            "filePath" => "file",
            "path" => "path",
            "offset" => "off",
            "limit" => "lim",
            "pattern" => "pat",
            "command" => "cmd",
            "workingFolder" => "wd",
            "goalId" => "goal",
            "question" => "q",
            "query" => "qry",
            _ => key
        };
    }

    private sealed record CompressionSlices(
        List<Message> PreservedPrefix,
        List<Message> Compressible,
        List<Message> PreservedSuffix);
}
