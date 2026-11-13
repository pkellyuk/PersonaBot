using System.Runtime.CompilerServices;
using PersonaBot;

/// <summary>
/// Before any test runs: PersonaBot's data folder and Automaton's home both point at a temporary folder,
/// so no test can read or write the real %LOCALAPPDATA%\PersonaBot or %USERPROFILE%\.automaton.
/// </summary>
internal static class TestDataFolder
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "personabot-tests-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(Root);
        Settings.DataDirectory = Root;
        PersonaBotDatabase.ConfigureAutomatonHome();
    }
}
