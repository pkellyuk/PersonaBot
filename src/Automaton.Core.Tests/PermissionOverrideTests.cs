using System.Text.Json;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The global permission override in Settings (25 Sep 2026): none leaves each chat's Perm
/// setting in charge, ask makes every chat ask, all allows everything with no dialogs.
/// </summary>
public sealed class PermissionOverrideTests
{
    [Theory]
    [InlineData(PermissionOverride.None, false, false)]
    [InlineData(PermissionOverride.None, true, true)]
    [InlineData(PermissionOverride.Ask, false, false)]
    [InlineData(PermissionOverride.Ask, true, false)]
    [InlineData(PermissionOverride.All, false, true)]
    [InlineData(PermissionOverride.All, true, true)]
    public void TheOverrideDecidesBeforeTheChat(string overrideValue, bool chatIsFull, bool allowed)
    {
        Assert.Equal(allowed, PermissionOverride.AllowsWithoutAsking(overrideValue, chatIsFull));
    }

    [Theory]
    [InlineData(null, PermissionOverride.None)]
    [InlineData("", PermissionOverride.None)]
    [InlineData("  ALL ", PermissionOverride.All)]
    [InlineData("Ask", PermissionOverride.Ask)]
    [InlineData("everything", PermissionOverride.None)]
    public void UnknownValuesMeanNoOverride(string? stored, string expected)
    {
        Assert.Equal(expected, PermissionOverride.Normalize(stored));
    }

    [Fact]
    public void ItIsOffByDefault_AndRoundTripsThroughTheSavedConfig()
    {
        Assert.Equal(PermissionOverride.None, new AppConfig().PermissionOverride);

        var json = JsonSerializer.Serialize(new AppConfig { PermissionOverride = PermissionOverride.All });
        Assert.Contains("\"permissionOverride\":\"all\"", json);
        Assert.Equal(PermissionOverride.All, JsonSerializer.Deserialize<AppConfig>(json)!.PermissionOverride);

        // A config saved before the setting existed loads with no override.
        Assert.Equal(PermissionOverride.None, JsonSerializer.Deserialize<AppConfig>("{}")!.PermissionOverride);
    }
}
