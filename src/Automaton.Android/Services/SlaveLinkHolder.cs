using System;
using Automaton.Core.Services;

namespace Automaton.Android.Services;

/// <summary>
/// The one place the slave link can be reached from outside the Avalonia app.
///
/// The link itself is a pair of DI singletons owned by <c>App</c>, and a foreground
/// service cannot resolve them: it is created by Android, not by the container, and on a
/// sticky restart it may run before any of the app exists. So the app registers the live
/// instances here as it builds them, and the service asks this holder rather than
/// constructing anything of its own. Two SlaveConnectionServices would mean two
/// registrations with the master for one device, which is exactly the disagreement this
/// avoids.
///
/// <see cref="Attached"/> exists for the restart case: the service can be up before the
/// app has finished starting, and needs to know when there is finally something to hold.
/// </summary>
public static class SlaveLinkHolder
{
    private static readonly object Gate = new();
    private static SlaveConnectionService? _connection;
    private static AndroidScreenViewCoordinator? _screenView;

    /// <summary>Raised once the app has handed over its live link services.</summary>
    public static event EventHandler? Attached;

    /// <summary>
    /// Whether the configured connection mode wants the link held.
    ///
    /// Kept here because the activity has no way into the DI container, and it is the
    /// activity that has to ask for the service: from Android 12 a foreground service
    /// cannot be started from the background, and this process can be alive with no
    /// activity at all when the accessibility service is enabled.
    /// </summary>
    public static bool ShouldHold { get; set; }

    /// <summary>True once the app's link services are reachable from here.</summary>
    public static bool IsAttached
    {
        get
        {
            lock (Gate)
            {
                return _connection != null;
            }
        }
    }

    /// <summary>Registers the app's live link services. Called as the app starts.</summary>
    public static void Attach(SlaveConnectionService connection, AndroidScreenViewCoordinator screenView)
    {
        AutomatonDebug.LogInfo("SlaveLinkHolder.Attach: Entry");

        if (connection == null)
        {
            AutomatonDebug.LogError("SlaveLinkHolder.Attach: connection is null");
            return;
        }

        if (screenView == null)
        {
            AutomatonDebug.LogError("SlaveLinkHolder.Attach: screenView is null");
            return;
        }

        lock (Gate)
        {
            _connection = connection;
            _screenView = screenView;
        }

        AutomatonDebug.LogInfo("SlaveLinkHolder.Attach: attached, raising Attached");

        try
        {
            Attached?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A subscriber that throws must not take the app's startup with it.
            AutomatonDebug.LogError($"SlaveLinkHolder.Attach: subscriber threw - {ex.Message}");
        }

        AutomatonDebug.LogInfo("SlaveLinkHolder.Attach: Exit");
    }

    /// <summary>
    /// Starts the link if it is not already running. Both calls are no-ops when the link
    /// is up, so it is safe to call this alongside the runtime coordinator's own start.
    /// </summary>
    /// <returns>False when there is nothing attached yet.</returns>
    public static bool StartLink()
    {
        AutomatonDebug.LogInfo("SlaveLinkHolder.StartLink: Entry");

        SlaveConnectionService? connection;
        AndroidScreenViewCoordinator? screenView;

        lock (Gate)
        {
            connection = _connection;
            screenView = _screenView;
        }

        if (connection == null || screenView == null)
        {
            AutomatonDebug.LogInfo("SlaveLinkHolder.StartLink: Exit - nothing attached");
            return false;
        }

        try
        {
            connection.Start();
            screenView.Start();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SlaveLinkHolder.StartLink: {ex.Message}");
            return false;
        }

        AutomatonDebug.LogInfo("SlaveLinkHolder.StartLink: Exit - started");
        return true;
    }
}
