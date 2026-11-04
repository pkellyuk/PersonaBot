using System.Runtime.CompilerServices;
using Automaton.Cli.Services;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Tests;

internal static class CliTestEnvironment
{
    internal static string HomeDirectory { get; } = Path.Combine(
        Path.GetTempPath(), "Automaton.Cli.Tests", Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        // The upstream constructor's Debug.Assert rejects useFakeClipboard:true.
        // Set its internal behavior property after safe default construction.
        Terminal.Gui.FakeDriver.FakeBehaviors = new Terminal.Gui.FakeDriver.Behaviors();
        typeof(Terminal.Gui.FakeDriver.Behaviors).GetProperty(nameof(Terminal.Gui.FakeDriver.Behaviors.UseFakeClipboard))!
            .SetValue(Terminal.Gui.FakeDriver.FakeBehaviors, true);
        AutomatonPaths.ConfigureHomeDirectory(HomeDirectory);
        if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(HomeDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        CliDatabaseBootstrap.Configure();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(HomeDirectory))
                {
                    Directory.Delete(HomeDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
                // A testhost still holding a handle may leave its unique temp profile.
            }
            catch (UnauthorizedAccessException)
            {
            }
        };
    }
}
