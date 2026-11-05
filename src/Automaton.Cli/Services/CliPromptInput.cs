using System.Text;

namespace Automaton.Cli.Services;

internal static class CliPromptInput
{
    internal const int MaximumCharacters = 1_000_000;

    internal static async Task<string> ReadAsync(TextReader input, CancellationToken token)
    {
        var prompt = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (prompt.Length + count > MaximumCharacters)
                throw new ArgumentException($"The prompt exceeds {MaximumCharacters} characters.");
            prompt.Append(buffer, 0, count);
        }
        return prompt.ToString();
    }
}
