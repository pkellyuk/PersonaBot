using System.Reflection;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Tools.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CapabilityDiagnosticsTests
{
    [Fact]
    public async Task Catalogue_matches_every_registered_implementation_and_keeps_all_shared_goal_tools()
    {
        await using var app = new CliApplication(new() { DefaultProvider = "fixture", Llm = new() { Provider = "fixture", Model = "offline" },
            Providers = new() { ["fixture"] = new() { Type = "mock", DefaultModel = "offline" } } });
        var services = (ServiceProvider)typeof(CliApplication).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var tools = services.GetServices<ITool>().ToArray();
        Assert.Equal(CliToolCatalog.Builtins.Select(tool => tool.Id).Order(), tools.Select(tool => tool.Id).Order());
        Assert.Equal(tools.Length, tools.Select(tool => tool.Id).Distinct(StringComparer.Ordinal).Count());
        var sharedGoals = new ServiceCollection(); sharedGoals.AddGoalTrackingTools();
        Assert.All(sharedGoals, descriptor => Assert.Contains(tools, tool => tool.GetType() == descriptor.ImplementationType));
    }

    [Theory]
    [InlineData("doctor", "--mode", "run")]
    [InlineData("doctor", "--format", "yaml")]
    [InlineData("doctor", "--format")]
    [InlineData("doctor", "--format", "json", "--format", "text")]
    [InlineData("tools")]
    [InlineData("tools", "show")]
    [InlineData("tools", "list", "--mode", "remote")]
    [InlineData("tools", "list", "--mcp", "server")]
    [InlineData("tools", "list", "--mode", "run", "--mode", "chat")]
    public void Invalid_diagnostic_arguments_are_refused_before_profile_access(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Theory]
    [InlineData("chat")]
    [InlineData("run")]
    public void Capability_output_has_exact_unique_ids_and_distinguishes_permissions_from_availability(string mode)
    {
        var tools = CliDiagnosticsCommand.Describe(null, mode, browserConfigured: false);
        Assert.Equal(CliToolCatalog.Builtins.Count, tools.Count);
        Assert.Equal(tools.Count, tools.Select(tool => tool.Id).Distinct().Count());
        Assert.Equal("configuration-required", tools.Single(tool => tool.Id == "webview_open").State);
        Assert.Equal("unavailable", tools.Single(tool => tool.Id == "report_outcome").State);
        Assert.Equal(mode == "run" ? "unavailable" : "configuration-required", tools.Single(tool => tool.Id == "background_worker").State);
        Assert.Equal(mode == "run" ? "input-required" : "available", tools.Single(tool => tool.Id == "question").State);
        Assert.Equal(mode == "run", tools.Single(tool => tool.Id == "read").RequiresAllowTool);
        Assert.False(tools.Single(tool => tool.Id == "question").RequiresAllowTool);
    }

    [Fact]
    public void Configured_conditional_capabilities_do_not_claim_execution_or_connectivity_acceptance()
    {
        var config = new AppConfig { Providers = new() { ["cloud"] = new() { Enabled = true, IsCloud = true }, ["other"] = new() { Enabled = true } } };
        var tools = CliDiagnosticsCommand.Describe(config, "chat", browserConfigured: true);
        foreach (var id in new[] { "background_worker", "webview_open", "get_second_opinion", "process_wait", "goal_check" })
            Assert.Equal("conditional", tools.Single(tool => tool.Id == id).State);
        Assert.Contains("not tested", tools.Single(tool => tool.Id == "get_second_opinion").Reason);
        Assert.True(CliToolCatalog.SupportsRun("mcp_fixture_read"));
    }

    [Fact]
    public async Task Cancelled_diagnostics_do_not_read_configuration_or_initialize_a_host()
    {
        using var stop = new CancellationTokenSource(); stop.Cancel(); var output = new StringWriter();
        Assert.Equal(130, await CliDiagnosticsCommand.DispatchAsync(new("doctor", "json"), output, new StringWriter(), stop.Token));
        Assert.Contains("Diagnostics cancelled", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Default_shell_probe_reports_a_missing_executable_without_running_a_command(bool installed)
    {
        string? checkedPath = null;
        var check = CliDiagnosticsCommand.CheckShell(path => { checkedPath = path; return installed; });
        Assert.True(Path.IsPathFullyQualified(checkedPath));
        Assert.Equal(installed ? "configured" : "optional-unavailable", check.State);
        var shell = CliDiagnosticsCommand.Describe(null, "run", false, installed).Single(tool => tool.Id == "shell");
        Assert.Equal(installed ? "available" : "configuration-required", shell.State); Assert.True(shell.RequiresAllowTool);
    }
}
