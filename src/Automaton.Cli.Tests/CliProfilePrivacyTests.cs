using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class CliProfilePrivacyTests
{
    [Fact]
    public void Windows_keeps_existing_permission_policy_without_inspecting_a_missing_directory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var missing = Path.Combine(CliTestEnvironment.HomeDirectory, "missing-privacy-" + Guid.NewGuid().ToString("N"));
        Assert.Null(CliProfilePrivacy.Reason(missing)); Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void A_private_Unix_ancestor_protects_an_existing_child_without_changing_its_mode()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("automaton-private-test-").FullName;
        try
        {
            var child = Path.Combine(root, "existing"); Directory.CreateDirectory(child);
            File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var before = File.GetUnixFileMode(child);
            Assert.Null(CliProfilePrivacy.Reason(child)); Assert.Equal(before, File.GetUnixFileMode(child));
        }
        finally { Directory.Delete(root, true); }
    }
}
