using System;
using Android.Content;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Process-wide holder for the settings and the connection.
///
/// The connection deliberately outlives any single activity: rotating the screen or
/// stepping into Settings must not drop the socket and re-authenticate. Surviving the
/// process being backgrounded is a different problem and needs a foreground service -
/// that is a later increment, and until it lands the socket dies with the process.
/// </summary>
public static class DirectorApp
{
    private static readonly object Lock = new();

    private static DirectorSettings? _settings;
    private static DirectorSlaveClient? _client;
    private static DirectorSession? _session;
    private static DirectorAudio? _audio;

    public static DirectorSettings Settings(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Settings: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        lock (Lock)
        {
            if (_settings != null)
            {
                return _settings;
            }

            AutomatonDebug.LogInfo("DirectorApp.Settings: creating settings");
            _settings = new DirectorSettings(context.ApplicationContext ?? context);
            AutomatonDebug.VerboseEnabled = _settings.VerboseLogging;
            return _settings;
        }
    }

    public static DirectorSlaveClient Client(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Client: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var settings = Settings(context);

        lock (Lock)
        {
            if (_client != null)
            {
                return _client;
            }

            AutomatonDebug.LogInfo("DirectorApp.Client: creating client");
            _client = new DirectorSlaveClient(settings);
            return _client;
        }
    }

    /// <summary>
    /// The Director conversation on top of the connection. Rebuilt with the client, so
    /// a settings change cannot leave it talking over a socket that no longer exists.
    /// </summary>
    public static DirectorSession Session(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Session: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var client = Client(context);
        var settings = Settings(context);
        var audio = Audio();

        lock (Lock)
        {
            if (_session != null)
            {
                return _session;
            }

            AutomatonDebug.LogInfo("DirectorApp.Session: creating session");
            _session = new DirectorSession(client, settings, audio);
            return _session;
        }
    }

    /// <summary>The microphone and speaker. One instance: the device has one of each.</summary>
    public static DirectorAudio Audio()
    {
        lock (Lock)
        {
            if (_audio != null)
            {
                return _audio;
            }

            AutomatonDebug.LogInfo("DirectorApp.Audio: creating audio");
            _audio = new DirectorAudio();
            return _audio;
        }
    }

    /// <summary>
    /// Drops the connection so the next <see cref="Client"/> call builds a new one.
    /// Used after settings change - server, port and key are read at connect time, and
    /// a live socket is authenticated with the old ones.
    /// </summary>
    public static void ResetConnection()
    {
        AutomatonDebug.LogInfo("DirectorApp.ResetConnection: Entry");

        DirectorSlaveClient? client;
        DirectorSession? session;
        lock (Lock)
        {
            client = _client;
            session = _session;
            _client = null;
            _session = null;
        }

        session?.Dispose();

        if (client == null)
        {
            AutomatonDebug.LogInfo("DirectorApp.ResetConnection: Exit - no client");
            return;
        }

        _ = client.StopAsync();
        AutomatonDebug.LogInfo("DirectorApp.ResetConnection: Exit - stopped");
    }
}
