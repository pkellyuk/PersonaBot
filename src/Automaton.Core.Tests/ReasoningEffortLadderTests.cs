using System.Collections.Generic;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The thinking ladder belongs to the model, not the app. DeepSeek's hosted API defines
/// none/low/high/max; llama.cpp accepts whatever the model's chat template branches on.
/// A level the far side does not define is ignored rather than rejected, so a button
/// offering the wrong rungs appears to work and silently does nothing — which is what a
/// single global ladder produced.
/// </summary>
public sealed class ReasoningEffortLadderTests
{
    [Fact]
    public void AProviderWithNoLadderKeepsTheDefaultOne()
    {
        Assert.Equal(ReasoningEffortSettings.CycleOrder, ReasoningEffortSettings.LevelsFor(new ProviderConfig()));
        Assert.Equal(ReasoningEffortSettings.CycleOrder, ReasoningEffortSettings.LevelsFor(null));
        Assert.Equal(
            ReasoningEffortSettings.CycleOrder,
            ReasoningEffortSettings.LevelsFor(new ProviderConfig { ReasoningEffortLevels = new List<string>() }));
    }

    [Fact]
    public void AProviderCanNameItsOwnLadder()
    {
        var deepseek = new ProviderConfig
        {
            ReasoningEffortLevels = new List<string> { "none", "low", "high", "max" }
        };

        var ladder = ReasoningEffortSettings.LevelsFor(deepseek);

        Assert.Equal(new[] { "none", "low", "high", "max" }, ladder);
        Assert.Equal("low", ReasoningEffortSettings.Next("none", ladder));
        Assert.Equal("high", ReasoningEffortSettings.Next("low", ladder));
        Assert.Equal("max", ReasoningEffortSettings.Next("high", ladder));
        Assert.Equal("none", ReasoningEffortSettings.Next("max", ladder));
    }

    [Fact]
    public void ALevelFromAnotherModelRestartsTheCycleRatherThanFallingOffTheEnd()
    {
        // A chat set to xhigh on llama.cpp and then pointed at DeepSeek, whose ladder has
        // no such rung. The button has to keep working.
        var ladder = new List<string> { "none", "low", "high", "max" };

        Assert.Equal("none", ReasoningEffortSettings.Next("xhigh", ladder));
        Assert.Equal("none", ReasoningEffortSettings.Next(null, ladder));
        Assert.Equal("none", ReasoningEffortSettings.Next("nonsense", ladder));
    }

    [Theory]
    [InlineData("none, low, high, max", new[] { "none", "low", "high", "max" })]
    [InlineData("  LOW ,High ", new[] { "low", "high" })]
    [InlineData("low, low, high", new[] { "low", "high" })]
    [InlineData("low, banana, high", new[] { "low", "high" })]
    public void ConfiguredLaddersAreValidatedAndTidied(string configured, string[] expected)
    {
        Assert.Equal(expected, ReasoningEffortSettings.ParseLevels(configured));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("banana, nonsense")]
    public void ALadderWithNothingUsableMeansUseTheDefault(string? configured)
    {
        Assert.Null(ReasoningEffortSettings.ParseLevels(configured));
    }

    [Fact]
    public void MaxIsAKnownLevelAndSurvivesApplication()
    {
        Assert.Equal("max", ReasoningEffortSettings.Normalize("Max"));

        var applied = ReasoningEffortSettings.ApplyTo(
            new ProviderConfig { ReasoningEffortLevels = new List<string> { "none", "max" } },
            "max");

        Assert.Equal("max", applied.RequestParameters["reasoning_effort"].GetString());

        // The ladder itself must survive the copy, or the next turn silently reverts to the
        // default one - the same trap every other field on this config has.
        Assert.Equal(new[] { "none", "max" }, applied.ReasoningEffortLevels);
    }

    [Fact]
    public void ASummaryIsAskedForWithoutThinkingOnlyWhereTheEndpointIsKnownToTakeIt()
    {
        // The provider names its ladder and "none" is on it: thinking goes off.
        var named = ReasoningEffortSettings.WithThinkingOff(
            new ProviderConfig { ReasoningEffortLevels = new List<string> { "none", "low", "high", "max" } });
        Assert.NotNull(named);
        Assert.Equal("none", named!.RequestParameters["reasoning_effort"].GetString());

        // Its requests already carry a level: the field is understood, so it can be set to none.
        var sending = ReasoningEffortSettings.WithThinkingOff(
            ReasoningEffortSettings.ApplyTo(new ProviderConfig(), "high"));
        Assert.Equal("none", sending!.RequestParameters["reasoning_effort"].GetString());

        // Nothing says the endpoint knows the field, or its ladder has no off rung: left alone.
        Assert.Null(ReasoningEffortSettings.WithThinkingOff(new ProviderConfig()));
        Assert.Null(ReasoningEffortSettings.WithThinkingOff(
            new ProviderConfig { ReasoningEffortLevels = new List<string> { "low", "high" } }));
        Assert.Null(ReasoningEffortSettings.WithThinkingOff(null));
    }
}
