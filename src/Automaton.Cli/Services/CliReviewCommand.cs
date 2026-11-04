using System.Text.Json;

namespace Automaton.Cli.Services;

internal sealed record CliReviewCommand(string? Cwd = null, string Format = "text")
{
    internal static CliReviewCommand Parse(string[] args)
    {
        var command = new CliReviewCommand(); var seen = new HashSet<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option) || ++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) throw new ArgumentException("Review options require one value and cannot be repeated.");
            command = option switch
            {
                "--cwd" => command with { Cwd = args[i] },
                "--format" when args[i] is "text" or "json" => command with { Format = args[i] },
                _ => throw new ArgumentException("Use review [--cwd PATH] [--format text|json].")
            };
        }
        return command;
    }

    internal static async Task<int> DispatchAsync(CliReviewCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        CliReviewResult? result = null; string? message = null; int exit;
        try
        {
            var directory = Path.GetFullPath(command.Cwd ?? Environment.CurrentDirectory);
            if (!Directory.Exists(directory)) throw new ArgumentException("--cwd must name an existing local folder.");
            var review = new CliChangeReview(); var baseline = await review.CaptureAsync(directory, token);
            result = await review.ReviewAsync(baseline, true, token); exit = result.Complete ? 0 : 6;
        }
        catch (OperationCanceledException) { exit = token.IsCancellationRequested ? 130 : 124; message = "Change review cancelled or timed out; no complete observation is available."; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 5; message = "Change review unavailable: " + ex.Message; }
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = "review", exitCode = exit, error = message, data = result }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else
        {
            static string Safe(string value) => string.Concat(value.Select(c => char.IsControl(c) && c is not ('\n' or '\t') ? ' ' : c));
            if (message != null) error.WriteLine(Safe(message));
            if (result != null)
            {
                output.WriteLine(Safe(result.Scope + "\n" + result.Root + "\n" + result.Notice));
                if (result.Files.Count == 0) output.WriteLine(result.Complete ? "No changes." : "No verified diff available.");
                foreach (var file in result.Files) output.WriteLine(Safe($"\n{file.Status}: {file.Path}\n{file.Origin}\n{file.Details}"));
            }
        }
        return exit;
    }
}
