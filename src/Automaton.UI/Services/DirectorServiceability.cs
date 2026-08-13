using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

/// <summary>
/// Whether this device can actually serve a remote Director right now, cached so it can
/// be answered synchronously while the topology is being described.
///
/// Two things this exists to get right, both learned the hard way:
///
/// 1. <b>Existing is not working.</b> The Whisper implementation is an HTTP client, so
///    a device can hold one and still have no whisper-server behind it. A headless
///    install advertised the capability on that basis and then answered every clip
///    with "transcription failed".
/// 2. <b>Nothing may have asked yet.</b> The microphone arbiter builds its recognition
///    service on first use, so a machine that has not been dictated into since launch
///    looks like it has no speech stack at all - which is exactly the machine a phone
///    wants to talk to.
///
/// The answer is refreshed in the background and read from cache, because it is needed
/// on a code path that cannot wait on a network round trip.
/// </summary>
public sealed class DirectorServiceability
{
    /// <summary>How long a probe result is trusted before another is started.</summary>
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private readonly Func<IAudioTranscriber?> _transcriber;
    private readonly Func<ISpeechRenderer?> _renderer;
    private readonly object _lock = new();

    private bool _canServe;
    private DateTime _lastProbeUtc = DateTime.MinValue;

    /// <summary>
    /// The probe in flight, if any. Held as a task rather than a flag so a caller that
    /// needs the answer can await the one already running. Returning the stale value
    /// instead made "wait for the first probe before connecting" wait for nothing - the
    /// constructor's probe was always in flight by then, so registration went out with
    /// the initial false and the device advertised no Director for the life of the
    /// connection.
    /// </summary>
    private Task<bool>? _probeTask;

    public DirectorServiceability(Func<IAudioTranscriber?> transcriber, Func<ISpeechRenderer?> renderer)
    {
        AutomatonDebug.Log("DirectorServiceability: Constructor entry");

        _transcriber = transcriber ?? throw new ArgumentNullException(nameof(transcriber));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));

        // Probe once at startup so the first registration is not answered from an empty
        // cache - a slave registers moments after launch and does not ask again.
        _ = RefreshAsync();

        AutomatonDebug.Log("DirectorServiceability: Constructor exit");
    }

    /// <summary>
    /// The cached answer. Kicks off a refresh when the cache is stale, but never waits
    /// for one.
    /// </summary>
    public bool CanServe
    {
        get
        {
            bool current;
            bool stale;

            lock (_lock)
            {
                current = _canServe;
                stale = DateTime.UtcNow - _lastProbeUtc > CacheDuration && _probeTask == null;
            }

            if (stale)
            {
                _ = RefreshAsync();
            }

            return current;
        }
    }

    /// <summary>
    /// Probes for real. Speech in or speech out is enough to be worth offering.
    /// A probe already running is awaited rather than skipped, so a caller that needs
    /// the answer gets an answer.
    /// </summary>
    public Task<bool> RefreshAsync()
    {
        lock (_lock)
        {
            _probeTask ??= ProbeAsync();
            return _probeTask;
        }
    }

    private async Task<bool> ProbeAsync()
    {
        var canServe = false;

        try
        {
            var transcriber = _transcriber();
            if (transcriber != null)
            {
                canServe = await transcriber.IsAvailableAsync().ConfigureAwait(false);
            }

            // A device that can speak but not hear is still useful: a client can type
            // and be answered aloud, and the attach reply tells it dictation is out.
            if (!canServe && _renderer() != null)
            {
                canServe = true;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorServiceability.RefreshAsync: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                _canServe = canServe;
                _lastProbeUtc = DateTime.UtcNow;
                _probeTask = null;
            }
        }

        AutomatonDebug.Log($"DirectorServiceability.RefreshAsync: canServe={canServe}");
        return canServe;
    }
}
