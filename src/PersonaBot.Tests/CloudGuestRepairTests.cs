using System.Reflection;
using PersonaBot;
using Xunit;

/// <summary>
/// Display :0 stays PersonaBot's: a login screen a bot's package brought in (SDDM here) took it, so the
/// Ubuntu machine never became ready. New machines mask login screens at first boot; older ones are
/// repaired during start-up.
/// </summary>
public sealed class CloudGuestRepairTests
{
    private static string ProvisionScript()
    {
        using var stream = typeof(CloudRuntime).Assembly.GetManifestResourceStream("PersonaBot.Guest.cloud-provision.sh")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    [Fact]
    public void NewMachinesGetTheSameDropInAsTheRepair()
    {
        var script = ProvisionScript();
        foreach (var line in CloudGuestRepair.DropIn.Replace("\r\n", "\n").Split('\n'))
            Assert.Contains(line, script);
        Assert.Contains("for u in " + CloudGuestRepair.DisplayManagers + "; do systemctl mask", script);
    }

    [Fact]
    public void TheDropInEscapesItsVariableForSystemd()
    {
        // systemd expands $u in Exec lines itself; $$u passes a literal $u to the shell.
        Assert.Contains("\"$$u.service\"", CloudGuestRepair.DropIn);
        Assert.DoesNotContain("\"$u.service\"", CloudGuestRepair.DropIn);
        Assert.Contains("sddm", CloudGuestRepair.DisplayManagers);
    }

    [Fact]
    public void TheRepairMasksInstallsTheDropInAndRestartsTheDesktop()
    {
        var script = CloudGuestRepair.DisplayManagerScript.Replace("\r\n", "\n");
        Assert.Contains("systemctl mask --now \"$u.service\"", script);
        Assert.Contains("one-display.conf <<'PERSONABOT_EOF'\n[Service]", script);
        Assert.Contains("\nPERSONABOT_EOF\n", script);
        Assert.Contains("systemctl --no-block restart personabot-desktop.service", script);
    }

    [Fact]
    public void EveryStartEnsuresTheMasksWithoutLeavingTheConsole()
    {
        // SDDM doesn't always win the race for :0, so the masks go in on every start, not only after a failure.
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        Assert.Contains("if test -f /etc/systemd/system/personabot-desktop.service.d/one-display.conf; then", script);
        Assert.Contains("systemctl mask \"$u.service\"", script);
        Assert.DoesNotContain("restart", script);
        // The scripts run in the root console's own shell: exit would log it out.
        Assert.DoesNotMatch(@"(^|[\s;&|])exit(\s|$)", script);
        Assert.DoesNotMatch(@"(^|[\s;&|])exit(\s|$)", CloudGuestRepair.DisplayManagerScript);
    }

    [Fact]
    public void TheMarkerIsWhatXinitWrites()
    {
        const string fromTheLog = "[   43.869787] xinit[1028]: _XSERVTransMakeAllCOTSServerListeners: server already running";
        Assert.Contains(CloudGuestRepair.DisplayTakenMarker, fromTheLog);
    }

    [Fact]
    public void BotsAreToldNotToInstallAnotherDesktop()
    {
        var profile = GuestProfile.ForCloudMachine("Ubuntu 24.04 minimal · x86-64", "x86-64", "Windows", emulated: true);
        Assert.Contains("--no-install-recommends", profile.PackageHint);
        Assert.Contains("sddm", profile.PackageHint);
    }
}
