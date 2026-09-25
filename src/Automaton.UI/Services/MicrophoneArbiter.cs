using System;
using System.Collections.Generic;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.Services;

/// <summary>
/// Who currently holds the microphone.
/// </summary>
public enum MicrophoneOwner
{
    /// <summary>Nobody - the device is free.</summary>
    None,

    /// <summary>The chat composer's dictation button.</summary>
    Composer,

    /// <summary>Live voice (LIVEVOICE.md §5), which records through its own echo-cancelled stream.</summary>
    LiveVoice,

    /// <summary>The Voice Director's conversation loop.</summary>
    Director
}

/// <summary>
/// The single owner of the machine's capture device.
///
/// <see cref="VoiceRecognitionServiceFactory.Create"/> returns a *new* service on
/// every call, and each instance opens the WaveIn device itself. Two callers
/// therefore meant two opens of one device, with no arbitration and no way for
/// either to know the other existed. Everything that wants the microphone now goes
/// through here instead: one underlying service, one holder at a time, and a lease
/// that stops delivering events the moment it is released.
///
/// Device enumeration does not need a lease - see <see cref="AvailableDevices"/>.
/// </summary>
public sealed class MicrophoneArbiter
{
    private static readonly Lazy<MicrophoneArbiter> LazyInstance = new(() => new MicrophoneArbiter());

    /// <summary>
    /// The process-wide arbiter. Static to match the existing
    /// <see cref="VoiceRecognitionServiceFactory"/> style, and because the capture
    /// device is itself a process-wide resource.
    /// </summary>
    public static MicrophoneArbiter Instance => LazyInstance.Value;

    private readonly object _lock = new();
    private IVoiceRecognitionService? _service;
    private MicrophoneLease? _lease;

    /// <summary>
    /// Raised whenever the microphone changes hands, with the new owner
    /// (<see cref="MicrophoneOwner.None"/> when it is released). Lets a displaced
    /// holder update its UI and take the device back later.
    /// Fired outside the arbiter's lock.
    /// </summary>
    public event Action<MicrophoneOwner>? OwnerChanged;

    private MicrophoneArbiter()
    {
        AutomatonDebug.Log("[MicArbiter] Constructed");
    }

    /// <summary>Who holds the microphone right now.</summary>
    public MicrophoneOwner CurrentOwner
    {
        get
        {
            lock (_lock)
            {
                return _lease?.Owner ?? MicrophoneOwner.None;
            }
        }
    }

    /// <summary>
    /// The active service's capture-gating support, or null when the configured
    /// provider cannot suspend capture without closing the device. Callers must
    /// handle null - only the Whisper provider implements it.
    /// </summary>
    public ICaptureGating? CaptureGating
    {
        get
        {
            lock (_lock)
            {
                return _service as ICaptureGating;
            }
        }
    }

    /// <summary>
    /// The active service's in-memory transcription support, or null when the
    /// configured provider cannot transcribe a clip handed to it. Used to serve a
    /// remote client's dictation; it never touches the capture device, so it needs no
    /// lease and does not disturb whoever holds one.
    /// </summary>
    public IAudioTranscriber? Transcriber
    {
        get
        {
            lock (_lock)
            {
                return _service as IAudioTranscriber;
            }
        }
    }

    /// <summary>True when the underlying service is capturing.</summary>
    public bool IsListening
    {
        get
        {
            lock (_lock)
            {
                return _service?.IsListening ?? false;
            }
        }
    }

    /// <summary>
    /// Input devices reported by the active provider. Enumerating devices does not
    /// disturb capture, so this deliberately needs no lease - it is what the Settings
    /// view wants, and it previously built a whole throwaway service to get it.
    /// </summary>
    public IReadOnlyList<MicrophoneDevice> AvailableDevices
    {
        get
        {
            lock (_lock)
            {
                return EnsureServiceLocked().AvailableDevices;
            }
        }
    }

    /// <summary>
    /// Takes the microphone for <paramref name="owner"/>, or returns null if someone
    /// else already holds it. Dispose the lease (or call
    /// <see cref="MicrophoneLease.Release"/>) to give it back.
    ///
    /// Re-acquiring for the owner that already holds it returns the existing lease,
    /// so a double-acquire is not an error.
    /// </summary>
    public MicrophoneLease? TryAcquire(MicrophoneOwner owner)
    {
        AutomatonDebug.Log($"[MicArbiter] TryAcquire - entry, owner={owner}");

        if (owner == MicrophoneOwner.None)
        {
            AutomatonDebug.LogWarning("[MicArbiter] TryAcquire - exit, refusing to lease to MicrophoneOwner.None");
            return null;
        }

        lock (_lock)
        {
            if (_lease != null)
            {
                if (_lease.Owner == owner)
                {
                    AutomatonDebug.Log($"[MicArbiter] TryAcquire - exit, {owner} already holds the lease");
                    return _lease;
                }

                AutomatonDebug.LogWarning($"[MicArbiter] TryAcquire - exit, denied: held by {_lease.Owner}");
                return null;
            }

            var service = EnsureServiceLocked();
            _lease = new MicrophoneLease(this, owner, service);

            AutomatonDebug.Log($"[MicArbiter] TryAcquire - exit, granted to {owner}");
            return _lease;
        }
    }

    /// <summary>
    /// Takes the microphone for <paramref name="owner"/>, revoking whoever holds it.
    /// Unlike <see cref="TryAcquire"/> this always succeeds.
    ///
    /// This is how the Voice Director takes the device from the chat composer: the
    /// human turned the Director on, which is an unambiguous instruction about who
    /// they want listening. The displaced holder's lease goes inert immediately, so it
    /// cannot keep acting on audio that is no longer meant for it, and it learns via
    /// <see cref="OwnerChanged"/>.
    /// </summary>
    public MicrophoneLease Preempt(MicrophoneOwner owner)
    {
        AutomatonDebug.Log($"[MicArbiter] Preempt - entry, owner={owner}");

        if (owner == MicrophoneOwner.None)
        {
            throw new ArgumentException("Cannot preempt on behalf of MicrophoneOwner.None", nameof(owner));
        }

        MicrophoneLease? displaced = null;
        MicrophoneLease granted;
        IVoiceRecognitionService service;

        lock (_lock)
        {
            if (_lease != null && _lease.Owner == owner)
            {
                AutomatonDebug.Log($"[MicArbiter] Preempt - exit, {owner} already holds the lease");
                return _lease;
            }

            displaced = _lease;
            service = EnsureServiceLocked();
            granted = new MicrophoneLease(this, owner, service);
            _lease = granted;
        }

        if (displaced != null)
        {
            AutomatonDebug.Log($"[MicArbiter] Preempt - revoking lease held by {displaced.Owner}");

            // Stop capture before the incoming holder starts it, so the device is not
            // left running under settings the new owner never chose.
            if (service.IsListening)
            {
                service.Stop();
            }

            displaced.Invalidate();
        }

        OwnerChanged?.Invoke(owner);

        AutomatonDebug.Log($"[MicArbiter] Preempt - exit, granted to {owner}");
        return granted;
    }

    /// <summary>
    /// Gives the microphone back. Stops capture if it was running, so a released
    /// lease can never leave a hot microphone behind with nobody listening.
    /// Releasing a lease that is no longer current is a no-op.
    /// </summary>
    internal void Release(MicrophoneLease lease)
    {
        if (lease == null)
        {
            AutomatonDebug.LogWarning("[MicArbiter] Release called with null lease");
            return;
        }

        AutomatonDebug.Log($"[MicArbiter] Release - entry, owner={lease.Owner}");

        IVoiceRecognitionService? service = null;

        lock (_lock)
        {
            if (!ReferenceEquals(_lease, lease))
            {
                AutomatonDebug.Log("[MicArbiter] Release - exit, lease is not current");
                return;
            }

            service = _service;
            _lease = null;
        }

        lease.Invalidate();

        if (service != null && service.IsListening)
        {
            AutomatonDebug.Log("[MicArbiter] Release - stopping capture left running by the departing owner");
            service.Stop();
        }

        OwnerChanged?.Invoke(MicrophoneOwner.None);

        AutomatonDebug.Log("[MicArbiter] Release - exit");
    }

    /// <summary>
    /// Rebuilds the underlying service from the factory's current provider and
    /// options, keeping any existing lease valid.
    ///
    /// This is what makes a settings change take effect without a restart. The
    /// factory's options are only read when a service is constructed, so pushing new
    /// options at it did nothing for a service that already existed.
    /// </summary>
    public void ApplyFactorySettings()
    {
        AutomatonDebug.Log("[MicArbiter] ApplyFactorySettings - entry");

        MicrophoneLease? lease;
        IVoiceRecognitionService? old;
        bool wasListening;
        string? deviceId;

        lock (_lock)
        {
            old = _service;
            lease = _lease;

            if (old == null)
            {
                AutomatonDebug.Log("[MicArbiter] ApplyFactorySettings - exit, no service built yet (next acquire picks up the new settings)");
                return;
            }

            wasListening = old.IsListening;
            deviceId = old.SelectedDeviceId;

            if (wasListening)
            {
                old.Stop();
            }

            _service = VoiceRecognitionServiceFactory.Create();

            if (!string.IsNullOrEmpty(deviceId))
            {
                _service.SelectedDeviceId = deviceId;
            }

            lease?.Rebind(_service);
        }

        (old as IDisposable)?.Dispose();

        if (wasListening)
        {
            AutomatonDebug.Log("[MicArbiter] ApplyFactorySettings - restarting capture on the rebuilt service");
            lock (_lock)
            {
                _service?.Start();
            }
        }

        AutomatonDebug.Log($"[MicArbiter] ApplyFactorySettings - exit, wasListening={wasListening}, device={deviceId ?? "(default)"}");
    }

    private IVoiceRecognitionService EnsureServiceLocked()
    {
        if (_service != null)
        {
            return _service;
        }

        AutomatonDebug.Log($"[MicArbiter] Creating recognition service, provider={VoiceRecognitionServiceFactory.CurrentProvider}");
        _service = VoiceRecognitionServiceFactory.Create();
        return _service;
    }
}

/// <summary>
/// A holder's handle on the microphone. Forwards the underlying service's events for
/// as long as the holder owns the device, and goes inert the moment it is released -
/// so a stale subscriber cannot keep receiving transcriptions meant for someone else.
/// </summary>
public sealed class MicrophoneLease : IDisposable
{
    private readonly MicrophoneArbiter _arbiter;
    private readonly object _lock = new();
    private IVoiceRecognitionService? _service;
    private bool _released;

    public MicrophoneOwner Owner { get; }

    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;

    internal MicrophoneLease(MicrophoneArbiter arbiter, MicrophoneOwner owner, IVoiceRecognitionService service)
    {
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        Owner = owner;

        Subscribe(service);
        AutomatonDebug.Log($"[MicLease] Created for {owner}");
    }

    /// <summary>False once released - every method below becomes a no-op.</summary>
    public bool IsValid
    {
        get
        {
            lock (_lock)
            {
                return !_released;
            }
        }
    }

    public bool IsListening
    {
        get
        {
            lock (_lock)
            {
                return !_released && (_service?.IsListening ?? false);
            }
        }
    }

    public IReadOnlyList<MicrophoneDevice> AvailableDevices
    {
        get
        {
            lock (_lock)
            {
                return _service?.AvailableDevices ?? Array.Empty<MicrophoneDevice>();
            }
        }
    }

    public string? SelectedDeviceId
    {
        get
        {
            lock (_lock)
            {
                return _service?.SelectedDeviceId;
            }
        }
        set
        {
            lock (_lock)
            {
                if (_released || _service == null)
                {
                    AutomatonDebug.LogWarning($"[MicLease] SelectedDeviceId set on a released lease ({Owner}) - ignored");
                    return;
                }

                _service.SelectedDeviceId = value;
            }
        }
    }

    public void Start()
    {
        AutomatonDebug.Log($"[MicLease] Start - entry, owner={Owner}");

        lock (_lock)
        {
            if (_released || _service == null)
            {
                AutomatonDebug.LogWarning($"[MicLease] Start - exit, lease for {Owner} is released");
                return;
            }

            _service.Start();
        }

        AutomatonDebug.Log($"[MicLease] Start - exit, owner={Owner}");
    }

    public void Stop()
    {
        AutomatonDebug.Log($"[MicLease] Stop - entry, owner={Owner}");

        lock (_lock)
        {
            if (_released || _service == null)
            {
                AutomatonDebug.LogWarning($"[MicLease] Stop - exit, lease for {Owner} is released");
                return;
            }

            _service.Stop();
        }

        AutomatonDebug.Log($"[MicLease] Stop - exit, owner={Owner}");
    }

    public void Toggle()
    {
        AutomatonDebug.Log($"[MicLease] Toggle - entry, owner={Owner}");

        lock (_lock)
        {
            if (_released || _service == null)
            {
                AutomatonDebug.LogWarning($"[MicLease] Toggle - exit, lease for {Owner} is released");
                return;
            }

            _service.Toggle();
        }

        AutomatonDebug.Log($"[MicLease] Toggle - exit, owner={Owner}");
    }

    /// <summary>Hands the microphone back. Safe to call more than once.</summary>
    public void Release()
    {
        _arbiter.Release(this);
    }

    public void Dispose()
    {
        Release();
    }

    /// <summary>
    /// Points the lease at a rebuilt service, e.g. after a settings change. The
    /// holder's event subscriptions survive - it never learns the service underneath
    /// it was replaced.
    /// </summary>
    internal void Rebind(IVoiceRecognitionService service)
    {
        if (service == null)
        {
            AutomatonDebug.LogWarning($"[MicLease] Rebind called with null service for {Owner} - ignored");
            return;
        }

        lock (_lock)
        {
            if (_released)
            {
                return;
            }

            if (_service != null)
            {
                Unsubscribe(_service);
            }

            _service = service;
            Subscribe(service);
        }

        AutomatonDebug.Log($"[MicLease] Rebound to a new service, owner={Owner}");
    }

    internal void Invalidate()
    {
        lock (_lock)
        {
            if (_released)
            {
                return;
            }

            _released = true;

            if (_service != null)
            {
                Unsubscribe(_service);
                _service = null;
            }
        }

        AutomatonDebug.Log($"[MicLease] Invalidated, owner={Owner}");
    }

    private void Subscribe(IVoiceRecognitionService service)
    {
        service.TextRecognized += OnTextRecognized;
        service.TextHypothesized += OnTextHypothesized;
        service.ListeningStateChanged += OnListeningStateChanged;
        service.AudioLevelChanged += OnAudioLevelChanged;
        service.VoiceStatusChanged += OnVoiceStatusChanged;
        service.SpeechEndedAfterSilence += OnSpeechEndedAfterSilence;
    }

    private void Unsubscribe(IVoiceRecognitionService service)
    {
        service.TextRecognized -= OnTextRecognized;
        service.TextHypothesized -= OnTextHypothesized;
        service.ListeningStateChanged -= OnListeningStateChanged;
        service.AudioLevelChanged -= OnAudioLevelChanged;
        service.VoiceStatusChanged -= OnVoiceStatusChanged;
        service.SpeechEndedAfterSilence -= OnSpeechEndedAfterSilence;
    }

    // Forwarders drop everything once released, so a holder that has handed the
    // microphone back cannot act on audio captured for the next holder.
    private void OnTextRecognized(object? sender, string text)
    {
        if (!IsValid)
        {
            return;
        }

        TextRecognized?.Invoke(this, text);
    }

    private void OnTextHypothesized(object? sender, string text)
    {
        if (!IsValid)
        {
            return;
        }

        TextHypothesized?.Invoke(this, text);
    }

    private void OnListeningStateChanged(object? sender, EventArgs e)
    {
        if (!IsValid)
        {
            return;
        }

        ListeningStateChanged?.Invoke(this, e);
    }

    private void OnAudioLevelChanged(object? sender, float level)
    {
        if (!IsValid)
        {
            return;
        }

        AudioLevelChanged?.Invoke(this, level);
    }

    private void OnVoiceStatusChanged(object? sender, string status)
    {
        if (!IsValid)
        {
            return;
        }

        VoiceStatusChanged?.Invoke(this, status);
    }

    private void OnSpeechEndedAfterSilence(object? sender, EventArgs e)
    {
        if (!IsValid)
        {
            return;
        }

        SpeechEndedAfterSilence?.Invoke(this, e);
    }
}
