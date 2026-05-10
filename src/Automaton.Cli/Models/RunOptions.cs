using System.Text.Json.Serialization;

namespace Automaton.Cli.Models;

public class RunOptions
{
    [JsonPropertyName("goal")]
    public string? Goal { get; set; }

    [JsonPropertyName("agent")]
    public string? Agent { get; set; }

    [JsonPropertyName("iterations")]
    public int? Iterations { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; }

    [JsonPropertyName("maxTokens")]
    public int? MaxTokens { get; set; }

    public static RunOptions Parse(string[] args)
    {
        var options = new RunOptions();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--goal":
                case "-g":
                    if (i + 1 < args.Length)
                        options.Goal = args[++i];
                    break;

                case "--agent":
                case "-a":
                    if (i + 1 < args.Length)
                        options.Agent = args[++i];
                    break;

                case "--iterations":
                case "-i":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int iterations))
                    {
                        options.Iterations = iterations;
                        i++;
                    }
                    break;

                case "--model":
                case "-m":
                    if (i + 1 < args.Length)
                        options.Model = args[++i];
                    break;

                case "--temperature":
                case "-t":
                    if (i + 1 < args.Length && double.TryParse(args[i + 1], out double temperature))
                    {
                        options.Temperature = temperature;
                        i++;
                    }
                    break;

                case "--max-tokens":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int maxTokens))
                    {
                        options.MaxTokens = maxTokens;
                        i++;
                    }
                    break;

                case "--help":
                case "-h":
                    ShowHelp();
                    Environment.Exit(0);
                    break;

                default:
                    // If no flag, treat as goal
                    if (options.Goal == null)
                        options.Goal = args[i];
                    break;
            }
        }

        return options;
    }

    private static void ShowHelp()
    {
        Console.WriteLine("Automaton - Agentic Coding CLI Tool");
        Console.WriteLine();
        Console.WriteLine("Usage: automaton [options] [goal]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  -g, --goal <text>       Set the goal for the agent");
        Console.WriteLine("  -a, --agent <name>      Select agent (build, plan, explore, general)");
        Console.WriteLine("  -i, --iterations <N>    Maximum number of agent iterations (default: 20)");
        Console.WriteLine("  -m, --model <name>      Model to use (default: llama2)");
        Console.WriteLine("  -t, --temperature <N>   Temperature for model (0.0-2.0)");
        Console.WriteLine("      --max-tokens <N>    Maximum tokens for model response");
        Console.WriteLine("  -h, --help              Show this help message");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  automaton \"Fix the bug in login.cs\"");
        Console.WriteLine("  automaton --agent plan --goal \"Design authentication system\"");
        Console.WriteLine("  automaton -a explore -g \"Understand the project structure\" -i 5");
    }
}