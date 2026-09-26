using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

// Focused check for the shared Director client core: the rules the Android Helper and
// the Windows Director both depend on and neither can see being broken until a
// conversation goes wrong in front of a human.

var failures = new List<string>();

CheckDictationOrdering();
CheckOutOfOrderDictation();
CheckUnmatchedTranscriptIsDropped();
CheckFailedDictationDoesNotBlockTheQueue();
CheckTargetFallsBackWhenStoredHostIsAbsent();
CheckNoHostMeansNotAttached();
CheckClientNeverOffersItself();
CheckMasterIdAndEmptyAreOneTarget();
CheckAutoSendClamp();
CheckAutoSendRefusesToArm();
CheckAutoSendCountsDownAndFiresOnce();
CheckLiveAudioFlowsOnlyOnceAccepted();
CheckRefusedLiveSendsNothing();
CheckLiveSpeechAndFlushReachTheClient();
CheckLiveEndsWhenTheHostStopsOrTheLineDrops();
CheckStoppingLiveTellsTheHostAndIgnoresALateAnswer();

if (failures.Count == 0)
{
    Console.WriteLine("PASS: Director client dictation ordering, target reconciliation, auto-send and live voice checks passed.");
    return 0;
}

foreach (var failure in failures)
{
    Console.WriteLine($"FAIL: {failure}");
}

return 1;

// ---------------------------------------------------------------- dictation ordering

// Two presses transcribed in the order they were spoken assemble in that order.
void CheckDictationOrdering()
{
    var (session, transport, appended, _) = NewSession();

    var first = Dictate(session, transport);
    var second = Dictate(session, transport);

    transport.RaiseTranscript(first, "the first thing");
    transport.RaiseTranscript(second, "the second thing");

    Expect(
        appended.SequenceEqual(["the first thing", "the second thing"]),
        $"ordering: expected both presses in press order, got [{string.Join(" | ", appended)}]");
}

// The reason the slot queue exists: a short second press can transcribe before a long
// first one, and the words must still come out in the order they were spoken.
void CheckOutOfOrderDictation()
{
    var (session, transport, appended, _) = NewSession();

    var first = Dictate(session, transport);
    var second = Dictate(session, transport);

    transport.RaiseTranscript(second, "spoken second");
    Expect(
        appended.Count == 0,
        "ordering: the second press was released before the first had come back");

    transport.RaiseTranscript(first, "spoken first");
    Expect(
        appended.SequenceEqual(["spoken first", "spoken second"]),
        $"ordering: out-of-order transcripts did not reassemble, got [{string.Join(" | ", appended)}]");
}

// A reply that matches no reserved slot is a stale reply from before a reconnect, or an
// answer to something we never asked. Appending it would put words in the wrong place.
void CheckUnmatchedTranscriptIsDropped()
{
    var (session, transport, appended, failed) = NewSession();

    var only = Dictate(session, transport);
    transport.RaiseTranscript("an-envelope-id-nobody-reserved", "words from nowhere");

    Expect(
        appended.Count == 0 && failed.Count == 0,
        "ordering: an unmatched transcript was not dropped");

    transport.RaiseTranscript(only, "the real words");
    Expect(
        appended.SequenceEqual(["the real words"]),
        "ordering: the real transcript did not arrive after an unmatched one was dropped");
}

// A press that fails is reported and removed, rather than wedging every later press
// behind a slot that will never complete.
void CheckFailedDictationDoesNotBlockTheQueue()
{
    var (session, transport, appended, failed) = NewSession();

    var first = Dictate(session, transport);
    var second = Dictate(session, transport);

    transport.RaiseTranscript(first, text: string.Empty, error: "the recogniser was not running");
    transport.RaiseTranscript(second, "still got through");

    Expect(
        failed.Contains("the recogniser was not running"),
        "ordering: a failed press was not reported");
    Expect(
        appended.SequenceEqual(["still got through"]),
        $"ordering: a failed press blocked the one behind it, got [{string.Join(" | ", appended)}]");
}

// ------------------------------------------------------------ target reconciliation

// A stored target survives restarts and can name a device on another network entirely.
void CheckTargetFallsBackWhenStoredHostIsAbsent()
{
    var settings = NewSettings();
    settings.TargetDeviceId = "a-device-from-another-network";

    var (_, transport, _, _) = NewSession(settings);
    transport.RaiseTopology(Host("desk-1", "Desk"), Host("desk-2", "Spare"));

    Expect(
        settings.TargetDeviceId == "desk-1",
        $"reconcile: expected a fallback to the first host, got '{settings.TargetDeviceId}'");
    Expect(
        transport.Sent.Any(s => s.Type == ConnectionMessageTypes.DirectorAttach && s.Target == "desk-1"),
        "reconcile: no attach was sent to the fallback host");
}

// Talking into the void is worse than saying nothing.
void CheckNoHostMeansNotAttached()
{
    var (session, transport, _, _) = NewSession();
    var refusals = new List<string>();
    session.AttachResult += (accepted, message) =>
    {
        if (!accepted)
        {
            refusals.Add(message);
        }
    };

    transport.RaiseTopology();

    Expect(!session.IsAttached, "reconcile: attached with no host present");
    Expect(refusals.Count == 1, "reconcile: no host present was not reported");
}

// A capability, not a role - and never this client, which advertises director_client.
void CheckClientNeverOffersItself()
{
    var settings = NewSettings();
    var (session, transport, _, _) = NewSession(settings);

    var self = Host(settings.DeviceId, "This client");
    var headless = new ConnectedDeviceInfo
    {
        DeviceId = "headless-1",
        DeviceName = "Headless box",
        Capabilities = ["tree"]
    };

    transport.RaiseTopology(self, headless, Host("desk-1", "Desk"));

    Expect(
        session.DirectorDevices.Select(d => d.DeviceId).SequenceEqual(["desk-1"]),
        "reconcile: the offered hosts included this client or a device that cannot host a Director");
}

// "" and the master's own id are two spellings of the same device. Treating them as
// different fires a second attach at the host we just attached to.
void CheckMasterIdAndEmptyAreOneTarget()
{
    var settings = NewSettings();
    var transport = new FakeTransport { MasterDeviceId = "master-1" };
    using var session = new DirectorSession(transport, settings, new SilentAudio());

    transport.RaiseTopology(Host("master-1", "The master"));
    var attachesAfterTopology = transport.Sent.Count(s => s.Type == ConnectionMessageTypes.DirectorAttach);

    // The picker settling on the master, spelled as its device id.
    session.TargetDeviceId = "master-1";

    Expect(
        transport.Sent.Count(s => s.Type == ConnectionMessageTypes.DirectorAttach) == attachesAfterTopology,
        "target: selecting the master by id re-attached to the host we were already on");
    Expect(
        !transport.Sent.Any(s => s.Type == ConnectionMessageTypes.DirectorDetach),
        "target: selecting the master by id detached from it");
}

// ------------------------------------------------------------------------ auto-send

// A value written by an older build, or by hand, must not produce a timer that fires
// instantly or never.
void CheckAutoSendClamp()
{
    Expect(DirectorAutoSend.ClampPauseMs(0) == DirectorAutoSend.PauseMinimumMs, "auto-send: zero was not clamped up");
    Expect(DirectorAutoSend.ClampPauseMs(-5000) == DirectorAutoSend.PauseMinimumMs, "auto-send: a negative pause was not clamped up");
    Expect(DirectorAutoSend.ClampPauseMs(int.MaxValue) == DirectorAutoSend.PauseMaximumMs, "auto-send: a huge pause was not clamped down");
    Expect(DirectorAutoSend.ClampPauseMs(2500) == 2500, "auto-send: a valid pause was altered");
}

// Every reason a message is not allowed to send itself.
void CheckAutoSendRefusesToArm()
{
    ExpectStatus(Conditions() with { Enabled = false }, DirectorAutoSendStatus.Off, "turned off");
    ExpectStatus(Conditions() with { IsRecording = true }, DirectorAutoSendStatus.Listening, "still recording");
    ExpectStatus(Conditions() with { PendingDictationCount = 1 }, DirectorAutoSendStatus.WaitingForTranscript, "a transcript still outstanding");
    ExpectStatus(Conditions() with { HasComposedText = false }, DirectorAutoSendStatus.Armed, "nothing composed");
    ExpectStatus(Conditions() with { IsAttached = false }, DirectorAutoSendStatus.NotAttached, "not attached");
    ExpectStatus(Conditions(), DirectorAutoSendStatus.CountingDown, "everything ready");

    void ExpectStatus(DirectorAutoSendConditions conditions, DirectorAutoSendStatus expected, string what)
    {
        var actual = new DirectorAutoSend().Touch(conditions, nowMs: 1_000).Status;
        Expect(actual == expected, $"auto-send: with {what} expected {expected}, got {actual}");
    }
}

// It fires once, at the deadline, and does not fire again on the next tick.
void CheckAutoSendCountsDownAndFiresOnce()
{
    var autoSend = new DirectorAutoSend();
    var armed = autoSend.Touch(Conditions() with { PauseMs = 2000 }, nowMs: 10_000);

    Expect(armed.Status == DirectorAutoSendStatus.CountingDown, "auto-send: did not arm when it should have");
    Expect(autoSend.IsCountingDown, "auto-send: armed but not counting down");

    var midway = autoSend.Tick(11_000);
    Expect(!midway.ShouldSend, "auto-send: sent before the pause elapsed");
    Expect(midway.RemainingMs == 1000, $"auto-send: expected 1000ms remaining, got {midway.RemainingMs}");

    var atDeadline = autoSend.Tick(12_000);
    Expect(atDeadline.ShouldSend, "auto-send: did not send when the pause elapsed");

    var afterwards = autoSend.Tick(12_250);
    Expect(!afterwards.ShouldSend, "auto-send: sent twice for one countdown");
    Expect(!autoSend.IsCountingDown, "auto-send: still counting down after firing");

    // Cancelling mid-countdown must leave nothing armed.
    autoSend.Touch(Conditions(), nowMs: 20_000);
    autoSend.Cancel();
    Expect(!autoSend.Tick(99_000).ShouldSend, "auto-send: a cancelled countdown still fired");
}

static DirectorAutoSendConditions Conditions() => new()
{
    Enabled = true,
    PauseMs = DirectorAutoSend.PauseDefaultMs,
    IsRecording = false,
    PendingDictationCount = 0,
    HasComposedText = true,
    IsAttached = true
};

// ------------------------------------------------------------------------- plumbing

// ---------------------------------------------------------------- live voice (LIVEVOICE.md §10i)

// Audio is sent only once the host has accepted, and frames are numbered from zero in order.
void CheckLiveAudioFlowsOnlyOnceAccepted()
{
    var (session, transport, _, _) = NewSession();
    var started = new List<(bool, string)>();
    session.LiveStarted += (accepted, message) => started.Add((accepted, message));

    Expect(!session.SendLiveAudioAsync([1, 2]).GetAwaiter().GetResult(), "live: audio was sent before live voice started");
    Expect(session.StartLiveAsync(DirectorLiveEcho.Platform, "speaker").GetAwaiter().GetResult(), "live: the start was not sent");
    Expect(transport.Sent.Last().Type == ConnectionMessageTypes.DirectorLiveStart, "live: director_live_start was not the message sent");
    Expect(!session.SendLiveAudioAsync([1, 2]).GetAwaiter().GetResult(), "live: audio was sent before the host accepted");

    transport.Raise(ConnectionMessageTypes.DirectorLiveStarted, new DirectorLiveStartedBody { Accepted = true, Message = "Starting" });
    Expect(session.IsLive && started.SequenceEqual([(true, "Starting")]), "live: an accepted start did not make the session live");

    session.SendLiveAudioAsync([1, 2]).GetAwaiter().GetResult();
    session.SendLiveAudioAsync([3, 4]).GetAwaiter().GetResult();
    var seqs = transport.Sent.Where(m => m.Type == ConnectionMessageTypes.DirectorLiveAudio).Select(m => ((DirectorLiveAudioBody)m.Body).Seq).ToList();
    Expect(seqs.SequenceEqual([0L, 1L]), $"live: frames were numbered [{string.Join(",", seqs)}], not [0,1]");
}

// A refused start leaves the session off, and says why.
void CheckRefusedLiveSendsNothing()
{
    var (session, transport, _, _) = NewSession();
    var started = new List<(bool, string)>();
    session.LiveStarted += (accepted, message) => started.Add((accepted, message));

    session.StartLiveAsync(DirectorLiveEcho.Platform, "speaker").GetAwaiter().GetResult();
    transport.Raise(ConnectionMessageTypes.DirectorLiveStarted, new DirectorLiveStartedBody { Accepted = false, Message = "Attach first" });

    Expect(!session.IsLive, "live: a refused start left the session live");
    Expect(started.SequenceEqual([(false, "Attach first")]), "live: the refusal was not reported");
    Expect(!session.SendLiveAudioAsync([1, 2]).GetAwaiter().GetResult(), "live: audio was sent after a refusal");
}

// Speech and flushes reach the client while live, and not after.
void CheckLiveSpeechAndFlushReachTheClient()
{
    var (session, transport, _, _) = NewSession();
    var speech = new List<(long, int)>();
    var flushes = new List<int>();
    var heard = new List<string>();
    session.LiveSpeech += (body, pcm) => speech.Add((body.StartSample, pcm.Length));
    session.LiveFlush += flushes.Add;
    session.LiveHeard += heard.Add;
    GoLive(session, transport);

    transport.RaiseBinary(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.DirectorLiveSpeech, transport.MasterDeviceId,
        new DirectorLiveSpeechBody { Generation = 0, StartSample = 0, Text = "Hello." }), new byte[4800]);
    transport.Raise(ConnectionMessageTypes.DirectorLiveFlush, new DirectorLiveFlushBody { Generation = 1 });
    transport.Raise(ConnectionMessageTypes.DirectorLiveHeard, new DirectorLiveHeardBody { Text = "Stop there." });

    Expect(speech.SequenceEqual([(0L, 4800)]), "live: the speech did not arrive with its header");
    Expect(flushes.SequenceEqual([1]), "live: the flush did not arrive with its generation");
    Expect(heard.SequenceEqual(["Stop there."]), "live: the heard turn did not arrive");

    session.StopLiveAsync("done").GetAwaiter().GetResult();
    transport.RaiseBinary(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.DirectorLiveSpeech, transport.MasterDeviceId,
        new DirectorLiveSpeechBody { Generation = 1 }), new byte[4800]);
    Expect(speech.Count == 1, "live: speech was passed on after live voice stopped");
}

// The host stopping, or the connection dropping, ends live voice once each time.
void CheckLiveEndsWhenTheHostStopsOrTheLineDrops()
{
    var (session, transport, _, _) = NewSession();
    var stopped = new List<string>();
    session.LiveStopped += stopped.Add;

    GoLive(session, transport);
    transport.Raise(ConnectionMessageTypes.DirectorLiveStop, new DirectorLiveStopBody { Reason = "Another device took over" });
    transport.Raise(ConnectionMessageTypes.DirectorLiveStop, new DirectorLiveStopBody { Reason = "twice" });
    Expect(!session.IsLive && stopped.SequenceEqual(["Another device took over"]), $"live: a host stop was reported as [{string.Join(" | ", stopped)}]");

    GoLive(session, transport);
    transport.RaiseStatus(DirectorConnectionState.Retrying, "gone");
    Expect(!session.IsLive && stopped.Count == 2 && stopped[1].Contains("lost"), "live: a dropped connection did not end live voice");
}

// Stopping from the client tells the host, and an answer to a start that has since been
// stopped does not turn live voice back on.
void CheckStoppingLiveTellsTheHostAndIgnoresALateAnswer()
{
    var (session, transport, _, _) = NewSession();

    session.StartLiveAsync(DirectorLiveEcho.Platform, "speaker").GetAwaiter().GetResult();
    session.StopLiveAsync("changed my mind").GetAwaiter().GetResult();
    Expect(transport.Sent.Last().Type == ConnectionMessageTypes.DirectorLiveStop, "live: stopping did not tell the host");

    transport.Raise(ConnectionMessageTypes.DirectorLiveStarted, new DirectorLiveStartedBody { Accepted = true });
    Expect(!session.IsLive, "live: a late acceptance turned live voice back on");
}

static void GoLive(DirectorSession session, FakeTransport transport)
{
    session.StartLiveAsync(DirectorLiveEcho.Platform, "speaker").GetAwaiter().GetResult();
    transport.Raise(ConnectionMessageTypes.DirectorLiveStarted, new DirectorLiveStartedBody { Accepted = true });
}

void Expect(bool condition, string failure)
{
    if (!condition)
    {
        failures.Add(failure);
    }
}

static (DirectorSession Session, FakeTransport Transport, List<string> Appended, List<string> Failed) NewSession(
    FakeSettings? settings = null)
{
    var transport = new FakeTransport();
    var session = new DirectorSession(transport, settings ?? NewSettings(), new SilentAudio());

    var appended = new List<string>();
    var failed = new List<string>();
    session.DictationAppended += appended.Add;
    session.DictationFailed += failed.Add;

    return (session, transport, appended, failed);
}

static FakeSettings NewSettings() => new();

static ConnectedDeviceInfo Host(string deviceId, string deviceName) => new()
{
    DeviceId = deviceId,
    DeviceName = deviceName,
    Capabilities = [DirectorProtocol.Capability]
};

// One press of the talk button. Returns the envelope id its transcript must reply to.
static string Dictate(DirectorSession session, FakeTransport transport)
{
    session.DictateAsync([1, 2, 3, 4], durationMs: 500).GetAwaiter().GetResult();
    return transport.Sent.Last(s => s.Type == ConnectionMessageTypes.DirectorUtterance).EnvelopeId;
}

/// <summary>A transport that never opens a socket and remembers what it was asked to send.</summary>
internal sealed class FakeTransport : IDirectorTransport
{
    private IReadOnlyList<ConnectedDeviceInfo> _devices = [];

    public List<SentMessage> Sent { get; } = [];

    public bool IsConnected { get; set; } = true;
    public string MasterDeviceId { get; set; } = "master-1";
    public IReadOnlyList<ConnectedDeviceInfo> Devices => _devices;

    public event Action<DirectorConnectionState, string>? StatusChanged;
    public event Action<IReadOnlyList<ConnectedDeviceInfo>>? TopologyChanged;
    public event Action<ConnectionEnvelope>? EnvelopeReceived;
    public event Action<ConnectionEnvelope, byte[]>? BinaryReceived;

    public Task<string?> SendAsync(
        string type,
        object body,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(Record(type, targetDeviceId, body));
    }

    public Task<string?> SendBinaryAsync(
        string type,
        object body,
        byte[] payload,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(Record(type, targetDeviceId, body));
    }

    public void RaiseTopology(params ConnectedDeviceInfo[] devices)
    {
        _devices = devices;
        TopologyChanged?.Invoke(devices);
    }

    public void RaiseStatus(DirectorConnectionState state, string message) => StatusChanged?.Invoke(state, message);

    public void RaiseTranscript(string replyTo, string text, string? error = null)
    {
        EnvelopeReceived?.Invoke(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.DirectorTranscript,
            MasterDeviceId,
            new DirectorTranscriptBody { Text = text, Error = error },
            replyTo: replyTo));
    }

    public void RaiseBinary(ConnectionEnvelope envelope, byte[] payload) => BinaryReceived?.Invoke(envelope, payload);

    /// <summary>A message from the host.</summary>
    public void Raise<TBody>(string type, TBody body) =>
        EnvelopeReceived?.Invoke(ConnectionMessageSerializer.CreateEnvelope(type, MasterDeviceId, body));

    private string Record(string type, string? targetDeviceId, object body)
    {
        var envelopeId = Guid.NewGuid().ToString();
        Sent.Add(new SentMessage(type, targetDeviceId, envelopeId, body));
        return envelopeId;
    }

    internal sealed record SentMessage(string Type, string? Target, string EnvelopeId, object Body);
}

/// <summary>Settings in memory. The real ones are SharedPreferences or a JSON file.</summary>
internal sealed class FakeSettings : IDirectorClientSettings
{
    public string Server { get; set; } = "master.local";
    public int Port { get; set; } = 9443;
    public string SharedKey { get; set; } = "shared-key";
    public string DeviceName { get; set; } = "Check client";
    public string DeviceId { get; set; } = "this-client";
    public string Platform => "check";
    public string TargetDeviceId { get; set; } = string.Empty;
    public bool IsComplete => !string.IsNullOrWhiteSpace(Server) && Port > 0 && !string.IsNullOrWhiteSpace(SharedKey);
}

/// <summary>Playback is not what these checks are about.</summary>
internal sealed class SilentAudio : IDirectorAudioPlayer
{
    public Task PlayAsync(byte[] wav, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
