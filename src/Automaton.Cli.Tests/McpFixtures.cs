using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Cli.Tests;

internal static class McpFixtures
{
    internal static string AssemblyPath => Path.Combine(AppContext.BaseDirectory, "mcp-fixture", "Automaton.Cli.McpFixture.dll");
    internal static McpServerConfig Stdio(string folder, string mode = "modern", string name = "fixture") => new()
    {
        Name = name, Command = "dotnet", Arguments = $"\"{AssemblyPath}\" {mode} \"{Path.Combine(folder, name + ".log")}\"",
        WorkingDirectory = folder, ToolTimeoutSeconds = 1
    };
    internal static JsonElement[] Records(string folder, string name = "fixture")
    {
        using var file = new FileStream(Path.Combine(folder, name + ".log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file); var text = reader.ReadToEnd();
        // Only complete records belong to this snapshot while a controlled child is appending.
        var end = text.LastIndexOf('\n');
        return end < 0 ? [] : text[..(end + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }
    internal static void AssertExited(string folder, string name = "fixture")
    {
        foreach (var pid in Records(folder, name).Select(item => item.GetProperty("pid").GetInt32()).Distinct())
        {
            try { using var process = Process.GetProcessById(pid); Xunit.Assert.True(process.HasExited, $"MCP fixture pid {pid} survived disposal."); }
            catch (ArgumentException) { }
        }
    }
}
