using PersonaBot;
using Xunit;

/// <summary>Every name PersonaBot writes into a machine comes from <see cref="GuestNames"/>; none uses the product's old name.</summary>
public sealed class GuestNamesTests
{
    [Fact]
    public void EveryGuestScriptUsesPersonaBotsNames()
    {
        var config = CloudImages.BuildCloudConfig("ubuntu-24.04");
        var encoded = config.Split('\n').Single(l => l.TrimStart().StartsWith("content: ", StringComparison.Ordinal)).Trim()["content: ".Length..];
        var firstBoot = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        foreach (var (name, script) in new[]
        {
            ("desktop scripts", CloudGuestRepair.DesktopScripts),
            ("start-up repair", CloudGuestRepair.EnsureScript),
            ("first boot", firstBoot),
            ("cloud-config", config),
            ("sound", CloudSound.GuestScript),
            ("shared graphics", CloudRuntime.SharedGraphicsScript),
            ("Tiny Core desktop", GuestDesktop.InstallScript),
        })
        {
            Assert.False(script.Contains("waiter", StringComparison.OrdinalIgnoreCase), $"The {name} script uses the old name.");
        }
        Assert.Contains($"name: {GuestNames.DesktopUser}", config);
        Assert.Contains($"condition: test -f {GuestNames.ProvisionedMarker}", config);
        Assert.Contains(GuestNames.BootReady, CloudGuestRepair.DesktopScripts);
        Assert.Contains($"runuser -u {GuestNames.DesktopUser} --", CloudGuestRepair.DesktopScripts);
    }

    [Fact]
    public void MarkersAndCheckpointTagsAreRecognised()
    {
        Assert.True(GuestNames.SaysBootReady("boot\n" + GuestNames.BootReady + "\n"));
        Assert.False(GuestNames.SaysBootReady("cloud-init finished\n"));
        Assert.True(GuestNames.SaysProvisionFailed(GuestNames.ProvisionFailed + " line=3 exit=1"));
        var tag = SnapshotStore.NewTag();
        Assert.StartsWith(GuestNames.CheckpointTagPrefix, tag);
        Assert.True(GuestNames.IsCheckpointTag(tag));
        Assert.False(GuestNames.IsCheckpointTag("someone-else-" + Guid.NewGuid().ToString("N")));
        Assert.False(GuestNames.IsCheckpointTag(GuestNames.CheckpointTagPrefix + "not-hex"));
        Assert.Equal("/home/tc/.mozilla/firefox/personabot", GuestNames.BrowserProfile("/home/tc/"));
    }
}
