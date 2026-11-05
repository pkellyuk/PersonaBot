using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using Automaton.Cli.Services;

namespace Automaton.Cli;

class Program
{
    static async Task<int> Main(string[] args)
    {
        // Internal launch handshake runs before profile, database, providers, or terminal initialization.
        if (args is [CliProcessWorker.Argument]) return await CliProcessWorker.RunAsync();
        if (OperatingSystem.IsLinux() && args is [CliLinuxProcessWorker.Argument, var cleanupPipe]) return await CliLinuxProcessWorker.RunAsync(cleanupPipe);
        if (args is [CliScriptWorker.Argument, var pipeName]) return await CliScriptWorker.RunAsync(pipeName);
        CliCommandLine command;
        try { command = CliCommandLine.Parse(args); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        if (command.Command == "help") { Console.WriteLine(CliCommandLine.Help); return 0; }
        if (command.Command == "version")
        {
            Console.WriteLine($"Automaton CLI {typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? typeof(Program).Assembly.GetName().Version?.ToString()}");
            return 0;
        }
        if (command.Command == "completion") { Console.WriteLine(CliCommandLine.Completion(command.Prompt!)); return 0; }
        if (command.Command == "chat" && (Console.IsInputRedirected || Console.IsOutputRedirected))
        {
            Console.Error.WriteLine("The chat UI requires a terminal. Use 'automaton run --stdin' for piped input, or --help.");
            return 2;
        }
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var cancellation = new CancellationTokenSource();
        // Service managers and Unix shells use SIGTERM rather than Ctrl+C.
        // Retain the process until the normal turn/worker/save cleanup completes.
        using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        using var inputTimeout = new CancellationTokenSource();
        using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, inputTimeout.Token);
        ConsoleCancelEventHandler onCancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += onCancel;
        var stdout = Console.Out;
        using var output = new CliRunOutput(command.Format, stdout, Console.Error);
        var stateId = command.Resume ?? "cli-run-" + Guid.NewGuid().ToString("N");
        CliRunResult? result = null;
        try
        {
            string? prompt = command.Prompt;
            if (command.Command == "run")
            {
                // Libraries/tools which write to Console must not corrupt the
                // result stream. The reporter retains the original stdout.
                Console.SetOut(Console.Error);
                if (command.Stdin)
                {
                    if (!Console.IsInputRedirected) throw new ArgumentException("--stdin requires redirected standard input.");
                    inputTimeout.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
                    // Console's synchronized reader can block synchronously. Keep
                    // that read off the dispatch thread and bound the caller wait.
                    prompt = await Task.Run(() => CliPromptInput.ReadAsync(Console.In, inputCancellation.Token))
                        .WaitAsync(inputCancellation.Token);
                    inputTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                if (string.IsNullOrWhiteSpace(prompt) && command.Attachments.Count == 0) throw new ArgumentException("The prompt cannot be empty.");
                prompt ??= "";
                if (prompt.Length > CliPromptInput.MaximumCharacters) throw new ArgumentException($"The prompt exceeds {CliPromptInput.MaximumCharacters} characters.");
                if (command.Cwd != null && !Directory.Exists(command.Cwd)) throw new ArgumentException("--cwd must name an existing folder.");
            }
            // Git inspection is independent of application databases, leases and credentials.
            if (command.Review != null)
                return await CliReviewCommand.DispatchAsync(command.Review, stdout, Console.Error, cancellation.Token);
            if (command.Profile != null)
                return await CliProfileCommand.DispatchAsync(command.Profile, stdout, Console.Error, cancellation.Token);
            // Profile selection and writer ownership precede all database access.
            // Hold ownership through application disposal and final durable saves.
            using var profile = CliProfileSession.Open(readOnly: command.Diagnostics != null || command.Configuration?.Action == "show" || command.Browser?.Action == "doctor" || command.Models is { Action: not "set" } || command.Devices is { Interactive: false });

            if (command.Devices is { Interactive: false })
            {
                Console.SetOut(Console.Error);
                return await CliDeviceCommand.DispatchAsync(command.Devices, stdout, Console.Error, cancellation.Token);
            }

            if (command.Models != null)
            {
                Console.SetOut(Console.Error);
                return await CliModelCommand.DispatchAsync(command.Models, stdout, Console.Error, cancellation.Token);
            }

            if (command.Configuration != null)
            {
                Console.SetOut(Console.Error);
                return await CliConfigCommand.DispatchAsync(command.Configuration, stdout, Console.Error, cancellation.Token);
            }

            if (command.Diagnostics != null)
            {
                Console.SetOut(Console.Error);
                return await CliDiagnosticsCommand.DispatchAsync(command.Diagnostics, stdout, Console.Error, cancellation.Token);
            }

            if (command.Browser != null)
            {
                Console.SetOut(Console.Error);
                return await CliBrowserCommand.DispatchAsync(command.Browser, stdout, Console.Error, cancellation.Token);
            }

            if (command.Mcp != null)
            {
                Console.SetOut(Console.Error);
                return await CliMcpCommand.DispatchAsync(command.Mcp, stdout, Console.Error, cancellation.Token);
            }

            if (command.History != null)
            {
                Console.SetOut(Console.Error);
                return await CliHistoryCommand.DispatchAsync(command.History, stdout, Console.Error, cancellation.Token);
            }

            if (command.Schedule != null)
            {
                Console.SetOut(Console.Error);
                return await CliScheduleCommand.DispatchAsync(command.Schedule, stdout, Console.Error, cancellation.Token);
            }

            if (command.Goal != null)
            {
                Console.SetOut(Console.Error);
                return await CliGoalCommand.DispatchAsync(command.Goal, stdout, Console.Error, cancellation.Token);
            }

            if (command.Workspace != null)
            {
                Console.SetOut(Console.Error);
                return await CliWorkspaceCommand.DispatchAsync(command.Workspace, stdout, Console.Error, cancellation.Token);
            }

            // Create and run application
            using var peerIdentity = command.Devices is { Interactive: true } ? new CliPeerIdentityScope(CliDeviceConnection.Read()) : null;
            await using var app = new Application();
            using var registration = cancellation.Token.Register(app.RequestStop);
            if (command.Command == "run") result = await app.RunBatchAsync(command, prompt!, output, stateId, cancellation.Token);
            else await app.RunAsync(args, command);
        }
        catch (CliProfileInUseException ex) { result = new(stateId, "profile-in-use", 75, Error: ex.Message); }
        catch (ArgumentException ex) { result = new(stateId, "configuration-error", 2, Error: ex.Message); }
        catch (CliDeviceUnavailableException ex) { result = new(stateId, "device-unavailable", 5, Error: ex.Message); }
        catch (TimeoutException) when (command.Devices is { Interactive: true }) { result = new(stateId, "timeout", 124, Error: "Timed out opening the selected peer. No local chat was opened and no input was replayed."); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { result = new(stateId, "cancelled", 130, Error: "Run cancelled."); }
        catch (OperationCanceledException) when (inputTimeout.IsCancellationRequested) { result = new(stateId, "timeout", 124, Error: "Timed out waiting for standard input to finish."); }
        catch (Exception ex)
        {
            result = new(stateId, "failed", 1, Error: ex.Message);
        }
        finally { Console.CancelKeyPress -= onCancel; Console.SetOut(stdout); }
        try
        {
            if (command.Command == "run") output.Finish((result ?? new(stateId, "failed", 1, Error: "The run ended without a result.")) with { ReadOnly = command.ReadOnly });
            else if (command.Diagnostics != null && result != null)
                CliDiagnosticsCommand.WriteResult(command.Diagnostics, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Configuration != null && result != null)
                CliConfigCommand.WriteResult(command.Configuration, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Models != null && result != null)
                CliModelCommand.WriteResult(command.Models, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Devices != null && result != null)
                CliDeviceCommand.WriteResult(command.Devices, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Browser != null && result != null)
                CliBrowserCommand.WriteResult(command.Browser, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Mcp != null && result != null)
                CliMcpCommand.WriteResult(command.Mcp, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.History != null && result != null)
                CliHistoryCommand.WriteResult(command.History, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Schedule != null && result != null)
                CliScheduleCommand.WriteResult(command.Schedule, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Goal != null && result != null)
                CliGoalCommand.WriteResult(command.Goal, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (command.Workspace != null && result != null)
                CliWorkspaceCommand.WriteResult(command.Workspace, stdout, Console.Error, result.ExitCode, message: result.Error);
            else if (result?.Error != null) Console.Error.WriteLine(result.Error);
        }
        catch (IOException) { return 1; } // downstream closed the result pipe
        return result?.ExitCode ?? 0;
    }
}
