using System.Text.Json;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliProfileCommand(string Action, string Directory, string? Destination = null, string Format = "text")
{
    internal static CliProfileCommand Parse(string[] args)
    {
        if (args.Length < 3 || args[1] is not ("backup" or "verify" or "restore") || string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith('-')) throw new ArgumentException("Use profile backup|verify DIRECTORY, or profile restore BACKUP --to NEW_PROFILE, with optional --format text|json.");
        var command = new CliProfileCommand(args[1], args[2]); var seen = new HashSet<string>();
        for (var index = 3; index < args.Length; index++)
        {
            var option = args[index];
            if (!seen.Add(option) || ++index == args.Length || string.IsNullOrWhiteSpace(args[index])) throw new ArgumentException("Profile options require one value and cannot be repeated.");
            command = option switch
            {
                "--to" when command.Action == "restore" => command with { Destination = args[index] },
                "--format" when args[index] is "text" or "json" => command with { Format = args[index] },
                _ => throw new ArgumentException("Unknown or invalid profile option: " + option)
            };
        }
        if (command.Action == "restore" && command.Destination == null) throw new ArgumentException("Restore requires --to with a new absolute profile directory.");
        return command;
    }

    internal static async Task<int> DispatchAsync(CliProfileCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        CliBackupResult? data = null; string? message = null; int exit;
        try
        {
            if (command.Action == "backup")
            {
                var selected = Environment.GetEnvironmentVariable(CliProfileSession.HomeEnvironmentVariable);
                if (selected != null) AutomatonPaths.ConfigureHomeDirectory(selected);
                data = await CliProfileBackup.BackupAsync(AutomatonPaths.HomeDirectory, command.Directory, token);
            }
            else data = command.Action == "verify"
                ? await CliProfileBackup.VerifyAsync(command.Directory, token)
                : await CliProfileBackup.RestoreAsync(command.Directory, command.Destination!, token);
            exit = 0;
        }
        catch (CliProfileInUseException ex) { exit = 75; message = ex.Message; }
        catch (OperationCanceledException) { exit = 130; message = "Profile operation cancelled; no new backup/profile was activated."; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = "Profile operation failed: " + ex.Message; }
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = "profile", action = command.Action, exitCode = exit, error = message, data }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else if (message != null) error.WriteLine(Safe(message));
        else output.WriteLine(Safe($"Profile {command.Action} complete: {data!.Directory}\n{data.Files} files, {data.Bytes} bytes. Backups contain credentials/private keys; protect this directory."));
        return exit;
    }
    private static string Safe(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
}
