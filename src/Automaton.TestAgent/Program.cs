using System.Text.Json;
using Automaton.TestAgent.Commands;
using Automaton.TestAgent.Models;
using Automaton.TestAgent.Services;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent;

/// <summary>
/// Automaton.TestAgent - AI-driven UI testing tool for Automaton applications.
/// </summary>
class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    static async Task<int> Main(string[] args)
    {
        // Parse arguments
        string? inputFile = null;
        bool prettyOutput = true;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-i" or "--input":
                    inputFile = args[++i];
                    break;
                case "-c" or "--compact":
                    prettyOutput = false;
                    break;
                case "-h" or "--help":
                    PrintHelp();
                    return 0;
                case "-v" or "--version":
                    Console.WriteLine("Automaton.TestAgent v1.0.0");
                    return 0;
            }
        }

        // Set up logging
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Warning);
        });

        // Initialize services
        using var automation = new AutomationService(loggerFactory.CreateLogger<AutomationService>());
        var handler = new CommandHandler(automation, loggerFactory.CreateLogger<CommandHandler>());

        try
        {
            // Read commands
            List<AgentCommand> commands;

            if (!string.IsNullOrEmpty(inputFile))
            {
                var json = await File.ReadAllTextAsync(inputFile);
                commands = ParseCommands(json);
            }
            else if (!Console.IsInputRedirected)
            {
                // Interactive mode - read single command from stdin
                var json = Console.In.ReadToEnd();
                commands = ParseCommands(json);
            }
            else
            {
                PrintHelp();
                return 1;
            }

            // Execute commands
            var responses = new List<AgentResponse>();

            foreach (var command in commands)
            {
                var response = await handler.ExecuteAsync(command);
                responses.Add(response);
            }

            // Output results
            object output = responses.Count == 1 ? responses[0] : responses;
            var outputJson = JsonSerializer.Serialize(output, JsonOptions);
            
            if (prettyOutput)
                Console.WriteLine(outputJson);
            else
                Console.WriteLine(outputJson.Replace("\n", "").Replace("  ", " "));

            return responses.All(r => r.Success) ? 0 : 1;
        }
        catch (Exception ex)
        {
            var errorResponse = AgentResponse.Fail(ex.Message, 0);
            Console.WriteLine(JsonSerializer.Serialize(errorResponse, JsonOptions));
            return 1;
        }
    }

    private static List<AgentCommand> ParseCommands(string json)
    {
        json = json.Trim();

        // Check if it's a batch command
        if (json.StartsWith("["))
        {
            return JsonSerializer.Deserialize<List<AgentCommand>>(json, JsonOptions)
                ?? throw new InvalidOperationException("Invalid command array");
        }

        // Single command
        var command = JsonSerializer.Deserialize<AgentCommand>(json, JsonOptions)
            ?? throw new InvalidOperationException("Invalid command");

        return [command];
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Automaton.TestAgent - AI-driven UI testing tool

            USAGE:
                Automaton.TestAgent [OPTIONS] < COMMAND
                Automaton.TestAgent --input commands.json

            OPTIONS:
                -i, --input FILE    Read commands from JSON file
                -c, --compact       Output compact JSON (no indentation)
                -h, --help          Show this help message
                -v, --version       Show version

            COMMANDS (via stdin or file):
                {"command": "launch_app", "params": {"path": "app.exe"}}
                {"command": "find_element", "params": {"automationId": "btn"}}
                {"command": "click_element", "params": {"elementId": "elem_1"}}
                {"command": "type_text", "params": {"elementId": "elem_2", "text": "hello"}}
                {"command": "get_text", "params": {"elementId": "elem_3"}}
                {"command": "capture_screenshot", "params": {"savePath": "shot.png"}}
                {"command": "close_app", "params": {}}

            EXAMPLES:
                echo '{"command":"launch_app","params":{"path":"notepad.exe"}}' | Automaton.TestAgent
                Automaton.TestAgent --input test-commands.json

            """);
    }
}
