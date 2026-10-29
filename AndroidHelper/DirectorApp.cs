using System;
using System.Linq;
using Android.Content;
using Android.Net;
using Automaton.Core.Services;
using Automaton.Core.Director;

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
    private static DirectorVpsClient? _vps;
    private static DirectorChatClient? _chat;
    private static DirectorInboxClient? _inbox;
    private static InboxNotifications? _notifications;
    private static DirectorAudio? _audio;
    private static DirectorLiveController? _live;
    private static NetworkWatcher? _networkWatcher;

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

        DirectorSlaveClient client;
        lock (Lock)
        {
            if (_client == null)
            {
                AutomatonDebug.LogInfo("DirectorApp.Client: creating client");
                _client = new DirectorSlaveClient(settings);
            }

            client = _client;
        }

        // Registered against the process, not the client, so it survives every
        // ResetConnection and keeps nudging whichever client is current.
        WatchNetwork(context);
        return client;
    }

    /// <summary>
    /// Starts listening for the network coming back, once per process.
    ///
    /// The retry loop alone recovers eventually, but "eventually" is up to half a minute
    /// of backoff after a phone wakes up. Being told the moment a network is usable turns
    /// that into an immediate reconnect.
    /// </summary>
    private static void WatchNetwork(Context context)
    {
        lock (Lock)
        {
            if (_networkWatcher != null)
            {
                return;
            }

            AutomatonDebug.LogInfo("DirectorApp.WatchNetwork: registering the network callback");
            _networkWatcher = NetworkWatcher.Register(context.ApplicationContext ?? context);
        }
    }

    /// <summary>
    /// Asks the connection to try again now. Safe to call when it is already connected,
    /// when it has never started, and from any thread.
    /// </summary>
    public static void Nudge(string reason)
    {
        AutomatonDebug.LogInfo($"DirectorApp.Nudge: Entry - reason={reason}");

        DirectorSlaveClient? client;
        lock (Lock)
        {
            client = _client;
        }

        if (client == null)
        {
            AutomatonDebug.LogInfo("DirectorApp.Nudge: Exit - no client yet");
            return;
        }

        client.Nudge(reason);
        AutomatonDebug.LogInfo("DirectorApp.Nudge: Exit");
    }

    /// <summary>
    /// Tells the connection that a network is available again.
    ///
    /// A <c>ConnectivityManager</c> callback rather than a broadcast: the old
    /// CONNECTIVITY_ACTION broadcast is not delivered to apps targeting Android 8 or
    /// later, so a receiver here would simply never fire.
    /// </summary>
    private sealed class NetworkWatcher : ConnectivityManager.NetworkCallback
    {
        private readonly ConnectivityManager _manager;

        private NetworkWatcher(ConnectivityManager manager)
        {
            _manager = manager;
        }

        public static NetworkWatcher? Register(Context context)
        {
            AutomatonDebug.LogInfo("DirectorApp.NetworkWatcher.Register: Entry");

            if (context == null)
            {
                AutomatonDebug.LogError("DirectorApp.NetworkWatcher.Register: context is null");
                return null;
            }

            try
            {
                if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
                {
                    AutomatonDebug.LogError("DirectorApp.NetworkWatcher.Register: Exit - no connectivity manager");
                    return null;
                }

                var watcher = new NetworkWatcher(manager);
                var request = new NetworkRequest.Builder()!
                    .AddCapability(NetCapability.Internet)!
                    .Build()!;

                manager.RegisterNetworkCallback(request, watcher);

                AutomatonDebug.LogInfo("DirectorApp.NetworkWatcher.Register: Exit - registered");
                return watcher;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorApp.NetworkWatcher.Register: {ex.Message}");
                return null;
            }
        }

        public override void OnAvailable(Network network)
        {
            base.OnAvailable(network);
            AutomatonDebug.LogInfo("DirectorApp.NetworkWatcher.OnAvailable: a network came up");
            Nudge("a network became available");
        }

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities)
        {
            base.OnCapabilitiesChanged(network, networkCapabilities);

            // Wi-Fi that has associated but not yet validated fires Available before it
            // can carry anything. Validation is the point at which a connect can succeed.
            if (networkCapabilities?.HasCapability(NetCapability.Validated) != true)
            {
                return;
            }

            AutomatonDebug.Log("DirectorApp.NetworkWatcher.OnCapabilitiesChanged: a network validated");
            Nudge("a network was validated");
        }

        public override void OnLost(Network network)
        {
            base.OnLost(network);
            AutomatonDebug.LogInfo("DirectorApp.NetworkWatcher.OnLost: a network went away");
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
        var audio = Audio(context);

        lock (Lock)
        {
            if (_session != null)
            {
                return _session;
            }

            AutomatonDebug.LogInfo("DirectorApp.Session: creating session");
            _session = new DirectorSession(client, settings, audio);

            // Made with the connection, not when the chat screen first opens: a device's chats
            // broadcast before then would otherwise be missed.
            _chat ??= new DirectorChatClient(client);
            Inbox(context);
            return _session;
        }
    }

    /// <summary>
    /// The VPS on the Director's host (XADVPS.md §3). Rebuilt with the connection, like the session;
    /// it asks the device the Director picker points at, which is the one with the VPS.
    /// </summary>
    public static DirectorVpsClient Vps(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Vps: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var client = Client(context);
        var session = Session(context);
        var settings = Settings(context);

        lock (Lock)
        {
            if (_vps != null)
            {
                return _vps;
            }

            AutomatonDebug.LogInfo("DirectorApp.Vps: creating the VPS client");
            _vps = new DirectorVpsClient(client, () => VpsTarget(session), () => settings.DeviceName);
            return _vps;
        }
    }

    /// <summary>Every desktop's Inbox (XADVPS.md §0f). Rebuilt with the connection.</summary>
    public static DirectorInboxClient Inbox(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Inbox: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var client = Client(context);
        lock (Lock)
        {
            if (_inbox != null)
            {
                return _inbox;
            }

            AutomatonDebug.LogInfo("DirectorApp.Inbox: creating the Inbox client");
            _inbox = new DirectorInboxClient(client);
            _notifications = new InboxNotifications(context, _inbox, client);
            return _inbox;
        }
    }

    public static InboxNotifications Notifications(Context context)
    {
        Inbox(context);
        lock (Lock)
        {
            return _notifications!;
        }
    }

    /// <summary>Chat mode's side of the remote-chat protocol (XADVPS.md §2). Rebuilt with the connection.</summary>
    public static DirectorChatClient Chat(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Chat: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        var client = Client(context);
        lock (Lock)
        {
            if (_chat != null)
            {
                return _chat;
            }

            AutomatonDebug.LogInfo("DirectorApp.Chat: creating the chat client");
            _chat = new DirectorChatClient(client);
            return _chat;
        }
    }

    /// <summary>
    /// The Director host - the picker's device, or the first that hosts a Director - which Chat mode
    /// asks to read replies aloud in the Director's voice (XADVPS.md §2.1).
    /// </summary>
    public static string DirectorHost(Context context)
    {
        var host = VpsTarget(Session(context));
        AutomatonDebug.LogInfo($"DirectorApp.DirectorHost: '{host}'");
        return host;
    }

    /// <summary>The Director picker's device; when it is empty (the master), the first device that hosts a Director.</summary>
    private static string VpsTarget(DirectorSession session)
    {
        var target = session.TargetDeviceId;
        if (!string.IsNullOrWhiteSpace(target))
        {
            return target;
        }

        return session.DirectorDevices.FirstOrDefault()?.DeviceId ?? string.Empty;
    }

    /// <summary>Live voice (LIVEVOICE.md §10i). One per process, so it outlives the screen.</summary>
    public static DirectorLiveController Live(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Live: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        lock (Lock)
        {
            if (_live != null)
            {
                return _live;
            }

            AutomatonDebug.LogInfo("DirectorApp.Live: creating the live voice controller");
            _live = new DirectorLiveController(context.ApplicationContext ?? context);
            return _live;
        }
    }

    /// <summary>The microphone and speaker. One instance: the device has one of each.</summary>
    public static DirectorAudio Audio(Context context)
    {
        if (context == null)
        {
            AutomatonDebug.LogError("DirectorApp.Audio: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        lock (Lock)
        {
            if (_audio != null)
            {
                return _audio;
            }

            AutomatonDebug.LogInfo("DirectorApp.Audio: creating audio");
            _audio = new DirectorAudio(context.ApplicationContext ?? context);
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

        // Live voice runs on the session about to be thrown away.
        DirectorLiveController? live;
        lock (Lock)
        {
            live = _live;
        }

        live?.Stop("The connection settings changed.");

        DirectorSlaveClient? client;
        DirectorSession? session;
        DirectorVpsClient? vps;
        DirectorChatClient? chat;
        DirectorInboxClient? inbox;
        lock (Lock)
        {
            _notifications?.Dispose();
            _notifications = null;
            inbox = _inbox;
            _inbox = null;
            client = _client;
            session = _session;
            vps = _vps;
            chat = _chat;
            _client = null;
            _session = null;
            _vps = null;
            _chat = null;
        }

        chat?.Dispose();
        inbox?.Dispose();
        vps?.Dispose();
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
