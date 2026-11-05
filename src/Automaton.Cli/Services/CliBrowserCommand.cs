using System.Text.Json;

namespace Automaton.Cli.Services;

internal sealed record CliBrowserCommand(string Action, string Format)
{
    internal static CliBrowserCommand Parse(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("doctor" or "test")) throw new ArgumentException("Use browser doctor or browser test. See --help.");
        if (args.Length == 2) return new(args[1], "text");
        if (args is [_, _, "--format", "text" or "json"]) return new(args[1], args[3]);
        throw new ArgumentException("Browser commands accept only --format text or json.");
    }
    internal static async Task<int> DispatchAsync(CliBrowserCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var config = CliBrowserConfiguration.Resolve();
            if (command.Action == "test")
            {
                await using var host = new CliProcessHost(token);
                await using var browser = new CarbonylWebViewService(host);
                var state = await browser.OpenAsync(new() { Html = "<!doctype html><title>Automaton CLI browser test</title><p id=check>Offline browser ready</p>" }, token);
                var value = await browser.ExecuteScriptAsync("Promise.resolve(document.querySelector('#check').textContent)", token);
                var snapshot = await browser.SnapshotAsync(new() { MaxChars = 256 }, token);
                if (!state.IsOpen || value.JsonResult != "\"Offline browser ready\"" || !snapshot.Text.Contains("Offline browser ready", StringComparison.Ordinal)) throw new IOException("Browser failed the offline page/evaluation/snapshot checks.");
                await browser.CloseAsync(token);
            }
            data = new { available = true, executable = config.Executable, sandboxDisabled = config.SandboxDisabled, mode = "headless", test = command.Action == "test" ? "passed-and-closed" : "not-run" };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { exit = 130; message = "Browser command cancelled."; }
        catch (TimeoutException ex) { exit = 124; message = ex.Message; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, message); return exit;
    }
    internal static void WriteResult(CliBrowserCommand command, TextWriter output, TextWriter error, int exitCode, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = "browser " + command.Action, exitCode, data, error = message }));
        else if (message != null) error.WriteLine(message);
        else output.WriteLine(Pages.SearchPage.Clean(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }), 100000));
    }
}
