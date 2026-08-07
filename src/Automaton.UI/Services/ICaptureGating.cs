using System;

namespace Automaton.UI.Services;

/// <summary>
/// Optional capability on a recognition service: the ability to stop feeding
/// captured audio to the recogniser without closing the capture device.
///
/// This exists for half-duplex voice. When the app speaks, its own voice reaches
/// an open microphone and is transcribed back as if the user had said it. Stopping
/// and restarting the service around every utterance would work, but it tears down
/// and reopens the WaveIn device and discards the noise-floor calibration each time,
/// which costs a second of dead microphone on every sentence spoken.
///
/// Suspension keeps the device open and the calibration intact, and simply discards
/// the audio. It is not implemented by every provider - see
/// <see cref="MicrophoneArbiter.CaptureGating"/>, which is null when the active
/// provider cannot do this.
/// </summary>
public interface ICaptureGating
{
    /// <summary>
    /// Discards captured audio until <see cref="ResumeCapture"/> is called. Idempotent.
    /// Any utterance already in progress is flushed for transcription rather than lost.
    /// The device stays open, so <c>AudioLevelChanged</c> keeps firing while suspended.
    /// </summary>
    /// <param name="reason">Short description for the log, e.g. "tts speaking".</param>
    void SuspendCapture(string reason);

    /// <summary>
    /// Resumes normal capture. Idempotent. Speech-detection accumulators are reset so
    /// audio from before the suspension is never stitched onto audio from after it.
    /// The noise-floor calibration is deliberately kept - the device never closed.
    /// </summary>
    /// <param name="reason">Short description for the log, e.g. "tts finished".</param>
    void ResumeCapture(string reason);

    /// <summary>True while captured audio is being discarded.</summary>
    bool IsCaptureSuspended { get; }

    /// <summary>
    /// Raised while suspended when the input level stays well above the speech
    /// threshold for long enough to be someone talking over the app rather than the
    /// app's own voice leaking back in. Consumers use this to stop speaking and hand
    /// the floor back to the user ("barge-in").
    ///
    /// Raised at most once per suspension, from a capture thread - marshal to the UI
    /// thread before touching UI state.
    /// </summary>
    event EventHandler? BargeInDetected;
}
