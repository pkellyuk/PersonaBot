using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>
/// Makes a provider shared from another device usable in this CLI without a restart.
/// <see cref="RemoteSessionService"/> writes the shared provider into the CLI's own
/// config store (configcli.db); this bridge then copies it into the live
/// <see cref="AppConfig"/> the CLI read at startup, and posts a chat notice.
/// </summary>
internal sealed class CliProviderShareImport : IDisposable
{
    private readonly RemoteSessionService _sessions;
    private readonly IConfigService _configService;
    private readonly AppConfig _live;
    private readonly object _sync = new();
    private readonly Queue<string> _pendingNotices = new();
    private Action<string>? _notifier;
    private bool _disposed;

    /// <summary>
    /// Created before the relay connection starts, so a share that arrives while the shell
    /// is still being built is imported too; its notice waits for <see cref="AttachNotifier"/>.
    /// </summary>
    internal CliProviderShareImport(RemoteSessionService sessions, IConfigService configService, AppConfig live)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(live);
        AutomatonDebug.Log("[CLI_PROVIDER_SHARE] CliProviderShareImport: entry");

        _sessions = sessions;
        _configService = configService;
        _live = live;

        // Inbound shares are imported into this store. Without it RemoteSessionService
        // falls back to a static service provider that only the desktop and Android set.
        _sessions.ConfigService = configService;
        _sessions.ProviderShareReceived += OnProviderShareReceived;
        AutomatonDebug.Log("[CLI_PROVIDER_SHARE] CliProviderShareImport: exit, listening for provider shares");
    }

    /// <summary>Routes notices to the chat page, first delivering any that arrived before it existed.</summary>
    internal void AttachNotifier(Action<string> notifier)
    {
        ArgumentNullException.ThrowIfNull(notifier);
        AutomatonDebug.Log("[CLI_PROVIDER_SHARE] AttachNotifier: entry");
        string[] waiting;
        lock (_sync)
        {
            if (_disposed)
            {
                AutomatonDebug.Log("[CLI_PROVIDER_SHARE] AttachNotifier: exit, already disposed");
                return;
            }

            _notifier = notifier;
            waiting = _pendingNotices.ToArray();
            _pendingNotices.Clear();
        }

        foreach (var notice in waiting)
        {
            notifier(notice);
        }

        AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] AttachNotifier: exit, delivered {waiting.Length} waiting notice(s)");
    }

    /// <summary>
    /// Raised after an imported provider is in the live settings. The chat model picker and
    /// the Models page hold their own copies of the provider list; the host rebuilds them here.
    /// </summary>
    internal event Action<string>? ProvidersChanged;

    private void RaiseProvidersChanged(string providerKey)
    {
        var handler = ProvidersChanged;
        if (handler == null)
        {
            AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] RaiseProvidersChanged: no listener yet for provider={providerKey}; screens built later read the live settings");
            return;
        }

        try
        {
            handler(providerKey);
            AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] RaiseProvidersChanged: listeners refreshed for provider={providerKey}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CLI_PROVIDER_SHARE] RaiseProvidersChanged: refresh failed for provider={providerKey}: {ex.Message}");
        }
    }

    private void Notify(string message)
    {
        Action<string>? notifier;
        lock (_sync)
        {
            notifier = _notifier;
            if (notifier == null)
            {
                // Bounded: a notice is a courtesy, the import itself already happened.
                if (_pendingNotices.Count >= 32)
                {
                    _pendingNotices.Dequeue();
                }

                _pendingNotices.Enqueue(message);
                AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] Notify: chat not attached yet, notice queued ({_pendingNotices.Count} waiting)");
                return;
            }
        }

        try
        {
            notifier(message);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CLI_PROVIDER_SHARE] Notify: chat notice failed: {ex.Message}");
        }
    }

    internal void OnProviderShareReceived(object? sender, ProviderShareReceivedEventArgs e)
    {
        if (e == null)
        {
            AutomatonDebug.LogWarning("[CLI_PROVIDER_SHARE] OnProviderShareReceived: event args were null, ignored");
            return;
        }

        AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: entry provider={e.ProviderKey} from={e.SourceDeviceName} imported={e.WasImported} message={e.Message}");
        if (!e.WasImported)
        {
            // Already present, or the import failed. RemoteSessionService logged the reason
            // and reported it to the sender; tell the user here as well.
            Notify($"Provider '{e.ProviderKey}' shared from {e.SourceDeviceName} was not added: {e.Message}");
            AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: exit, not imported ({e.Message})");
            return;
        }

        try
        {
            var stored = _configService.LoadConfig();
            if (stored == null || !stored.Providers.TryGetValue(e.ProviderKey, out var provider) || provider == null)
            {
                AutomatonDebug.LogWarning($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: provider={e.ProviderKey} reported imported but is not in the stored config");
                Notify($"Provider '{e.ProviderKey}' shared from {e.SourceDeviceName} was saved, but could not be loaded. Restart the CLI to use it.");
                return;
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: exit, disposed before provider={e.ProviderKey} reached live settings");
                    return;
                }

                if (_live.Providers.ContainsKey(e.ProviderKey))
                {
                    AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: provider={e.ProviderKey} already in live settings, left unchanged");
                }
                else
                {
                    // Swap in a new dictionary rather than mutating the one readers may be
                    // enumerating on the UI thread. Order is kept; the share goes last.
                    var providers = new Dictionary<string, ProviderConfig>(_live.Providers, StringComparer.Ordinal)
                    {
                        [e.ProviderKey] = CliConfigurationEdit.Clone(provider)
                    };
                    _live.Providers = providers;
                    AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: provider={e.ProviderKey} added to live settings, providers now {providers.Count}");
                }
            }

            RaiseProvidersChanged(e.ProviderKey);
            Notify($"Provider '{e.ProviderKey}' shared from {e.SourceDeviceName} was added. Pick it with the model selector (m) or on the Models page.");
            AutomatonDebug.Log($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: exit, provider={e.ProviderKey} available");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CLI_PROVIDER_SHARE] OnProviderShareReceived: provider={e.ProviderKey} could not reach live settings: {ex.Message}");
            Notify($"Provider '{e.ProviderKey}' shared from {e.SourceDeviceName} was saved, but could not be loaded ({ex.Message}). Restart the CLI to use it.");
        }
    }

    public void Dispose()
    {
        AutomatonDebug.Log("[CLI_PROVIDER_SHARE] Dispose: entry");
        lock (_sync)
        {
            if (_disposed)
            {
                AutomatonDebug.Log("[CLI_PROVIDER_SHARE] Dispose: exit, already disposed");
                return;
            }

            _disposed = true;
        }

        _sessions.ProviderShareReceived -= OnProviderShareReceived;
        if (ReferenceEquals(_sessions.ConfigService, _configService))
        {
            _sessions.ConfigService = null;
        }

        AutomatonDebug.Log("[CLI_PROVIDER_SHARE] Dispose: exit");
    }
}
