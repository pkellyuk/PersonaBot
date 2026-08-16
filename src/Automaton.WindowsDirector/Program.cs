using Automaton.Core.Services;

namespace Automaton.WindowsDirector;

/// <summary>
/// Entry point for the Windows Director.
///
/// A client, not a host: it connects outward to an Automaton master exactly as the
/// Android Helper does, advertises <c>director_client</c>, and runs no project work of
/// its own. See WINDOWSDIRECTOR.md.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AutomatonDebug.LogInfo("Program.Main: Entry");

        try
        {
            var settings = WindowsDirectorSettings.Load();

            using var game = new DirectorGame(settings);
            game.Run();
        }
        catch (Exception ex)
        {
            // A crash before the window exists is otherwise completely silent: there is
            // no console attached to a WinExe and no window to show it in.
            AutomatonDebug.LogError($"Program.Main: {ex.GetType().Name}: {ex.Message}");
            AutomatonDebug.LogError(ex.StackTrace ?? "(no stack trace)");
            throw;
        }

        AutomatonDebug.LogInfo("Program.Main: Exit");
    }
}
