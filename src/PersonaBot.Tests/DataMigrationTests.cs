using PersonaBot;
using Xunit;

/// <summary>
/// Moving a WAITER install's data to the PersonaBot folder (Settings.MigrateData). Every test works in
/// its own temporary folder; none touches the real %LOCALAPPDATA%.
/// </summary>
public sealed class DataMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "personabot-migration-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];
    private string Legacy => Path.Combine(_root, "WAITER");
    private string Target => Path.Combine(_root, "PersonaBot");

    public DataMigrationTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private void CreateLegacyInstall()
    {
        Directory.CreateDirectory(Path.Combine(Legacy, "Vm"));
        Directory.CreateDirectory(Path.Combine(Legacy, "Chats"));
        File.WriteAllText(Path.Combine(Legacy, "settings.json"), "{\"Model\":\"old\"}");
        File.WriteAllText(Path.Combine(Legacy, "Vm", "desktop.qcow2"), "disk");
        File.WriteAllText(Path.Combine(Legacy, "mac.log"), "old log");
    }

    [Fact]
    public void NoOldFolderIsAFreshInstall()
    {
        Assert.Equal("fresh install", Settings.MigrateData(Legacy, Target, _log.Add));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void OldFolderMovesWhole()
    {
        CreateLegacyInstall();
        Assert.Equal("moved", Settings.MigrateData(Legacy, Target, _log.Add));
        Assert.False(Directory.Exists(Legacy));
        Assert.Equal("{\"Model\":\"old\"}", File.ReadAllText(Path.Combine(Target, "settings.json")));
        Assert.Equal("disk", File.ReadAllText(Path.Combine(Target, "Vm", "desktop.qcow2")));
    }

    [Fact]
    public void StrayLogInNewFolderDoesNotBlockTheMove()
    {
        // The case found on the first real run: a log written before the renamed app ever started.
        CreateLegacyInstall();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "mac.log"), "new log");

        Assert.Equal("merged", Settings.MigrateData(Legacy, Target, _log.Add));

        Assert.Equal("{\"Model\":\"old\"}", File.ReadAllText(Path.Combine(Target, "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(Target, "Chats")));
        Assert.Equal("disk", File.ReadAllText(Path.Combine(Target, "Vm", "desktop.qcow2")));
        Assert.Equal("new log", File.ReadAllText(Path.Combine(Target, "mac.log")));
        // Only the clashing log is left behind, so the old folder survives with just that file.
        Assert.Equal(["mac.log"], Directory.GetFileSystemEntries(Legacy).Select(Path.GetFileName));
    }

    [Fact]
    public void NewFolderWithSettingsIsLeftAlone()
    {
        CreateLegacyInstall();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "settings.json"), "{\"Model\":\"new\"}");

        Assert.Equal("already migrated", Settings.MigrateData(Legacy, Target, _log.Add));

        Assert.Equal("{\"Model\":\"new\"}", File.ReadAllText(Path.Combine(Target, "settings.json")));
        Assert.True(File.Exists(Path.Combine(Legacy, "settings.json")));
    }

    [Fact]
    public void EveryStepIsLogged()
    {
        CreateLegacyInstall();
        Settings.MigrateData(Legacy, Target, _log.Add);
        Assert.Contains(_log, line => line.Contains("enter", StringComparison.Ordinal));
        Assert.Contains(_log, line => line.Contains("exit", StringComparison.Ordinal));
    }
}
