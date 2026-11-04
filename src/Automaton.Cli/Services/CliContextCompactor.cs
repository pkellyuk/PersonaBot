using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal static class CliContextCompactor
{
    internal static async Task<CompressionOperationResult> CompactAsync(
        ToolContext context,
        ConversationCompressionSettings settings,
        bool shorthand,
        bool force,
        Func<IReadOnlyList<Message>, ConversationCompressionSettings, int, int, CancellationToken, Task<string?>> generate,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Core treats a failed summary (including cancellation) as permission to
        // commit a fallback. Stage that work without a session id so it cannot
        // change the live transcript or store a chapter after Stop.
        var staged = new ToolContext
        {
            SessionId = string.Empty,
            Messages = new List<Message>(context.Messages),
            AvailableToolIds = context.AvailableToolIds,
            CancellationToken = token
        };
        Task<string?>? summary = null;
        Task<string?> GenerateOnce(IReadOnlyList<Message> messages, ConversationCompressionSettings limits, int estimated, int trigger, CancellationToken ct)
            => summary ??= InvokeGeneratorAsync(messages, limits, estimated, trigger, ct);

        async Task<string?> InvokeGeneratorAsync(IReadOnlyList<Message> messages, ConversationCompressionSettings limits, int estimated, int trigger, CancellationToken ct)
            => await generate(messages, limits, estimated, trigger, ct);

        Task<CompressionOperationResult> Run(ToolContext target)
            => shorthand
                ? force
                    ? ShorthandContextCompressor.ForceCompactAsync(target, settings, GenerateOnce, token)
                    : ShorthandContextCompressor.CompressIfNeededAsync(target, settings, GenerateOnce, token)
                : force
                    ? ConversationContextCompressor.ForceCompactAsync(target, settings, GenerateOnce, token)
                    : ConversationContextCompressor.CompressIfNeededAsync(target, settings, GenerateOnce, token);

        var preview = await Run(staged);
        token.ThrowIfCancellationRequested();
        if (!preview.Applied)
        {
            return preview;
        }

        // The cached summary task has completed. Committing through the same
        // Core API is synchronous here and retains normal chapter/index behavior.
        return await Run(context);
    }
}
