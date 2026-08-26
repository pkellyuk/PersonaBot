using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector;

/// <summary>
/// The room watch, as the client half sees it: a camera, a timer, and the latest frame.
///
/// Everything here is about getting a picture and putting it on a panel. Deciding whether
/// a picture is worth remarking on is the host's job and happens nowhere in this file -
/// the client's only judgement is the cheap one, "has anything moved at all", which exists
/// so that a still room costs nothing rather than a vision turn every few seconds.
/// </summary>
public sealed partial class DirectorGame
{
    /// <summary>
    /// Longest edge of the frame that crosses the wire.
    ///
    /// A webcam hands over 1920 pixels of room; a vision model reading "is anything
    /// different" does not need them, and the difference between 1920 and 1024 is most of
    /// the upload. Small enough to be cheap, large enough that a mug moved on a desk is
    /// still several pixels rather than one.
    /// </summary>
    private const int SentFrameMaximumEdge = 1024;

    private RoomCamera? _camera;
    private readonly RoomChangeDetector _changeDetector = new();

    /// <summary>
    /// Face detection and identity, or null when the models are not installed.
    ///
    /// Optional on purpose. The weights are 39MB and are not carried in the repository,
    /// so a fresh checkout watches the room perfectly well and simply cannot tell anyone
    /// apart. Every use of this is null-guarded rather than the feature being gated.
    /// </summary>
    private FaceRecognition? _faces;

    /// <summary>Who this camera has seen. Lives here because the faces do.</summary>
    private FaceRoster? _roster;

    /// <summary>Counts the frames sent this session, so the host can see a gap.</summary>
    private long _roomSequence;

    /// <summary>Monotonic milliseconds of the last frame actually sent, for the re-anchor.</summary>
    private double _lastRoomSendMs = double.NegativeInfinity;

    /// <summary>
    /// The cameras Windows can see, refreshed asynchronously and read synchronously.
    ///
    /// WinRT enumerates devices with an await and the settings screen is redrawn every
    /// frame, so the list cannot be fetched at the point it is drawn. It is refreshed when
    /// the settings screen opens, which is the only time anyone looks at it.
    /// </summary>
    private IReadOnlyList<RoomCameraDevice> _cameras = [];

    /// <summary>The most recent frame, as a texture on the room panel. Owned by the loop.</summary>
    private Texture2D? _roomTexture;

    /// <summary>Monotonic milliseconds of the last capture attempt, for the interval timer.</summary>
    private double _lastRoomCaptureMs = double.NegativeInfinity;

    /// <summary>True while a capture is in flight, so the timer does not stack requests.</summary>
    private bool _roomCaptureRunning;

    /// <summary>What the room panel says about itself under the picture.</summary>
    private string _roomStatus = "No camera. Choose one in Settings, F10.";

    private void InitializeRoomWatch()
    {
        AutomatonDebug.LogInfo("DirectorGame.InitializeRoomWatch: Entry");

        _camera = new RoomCamera(() => _settings.RoomCameraName);
        _camera.Problem += reason => Post(() =>
        {
            AddProblem(reason);
            _roomStatus = "The camera failed. See the transcript.";
        });

        // Loaded once. The detector is small but SFace is 39MB, and paying that on every
        // snapshot would make a twenty-second interval into a memory churn.
        _faces = FaceRecognition.TryLoad(_settings.FaceModelDirectory);
        _roster = new FaceRoster(_settings.FaceRosterPath);

        DescribeIdleRoomStatus();
        RefreshCameras();

        AutomatonDebug.LogInfo(
            $"DirectorGame.InitializeRoomWatch: Exit - camera='{_settings.RoomCameraName}', " +
            $"faceRecognition={(_faces == null ? "off" : "on")}, known={_roster.People.Count}");
    }

    /// <summary>
    /// Takes a snapshot on the configured interval.
    ///
    /// Driven from <c>_elapsedMs</c> rather than wall-clock time, for the reason the
    /// auto-send countdown is: a clock correction moving time backwards mid-interval would
    /// otherwise stall the watch until the clock caught up again.
    /// </summary>
    private void UpdateRoomWatch()
    {
        if (!_settings.RoomWatchEnabled)
        {
            return;
        }

        if (_roomCaptureRunning)
        {
            return;
        }

        var intervalMs = _settings.RoomSnapshotSeconds * 1000.0;
        if (_elapsedMs - _lastRoomCaptureMs < intervalMs)
        {
            return;
        }

        CaptureRoomFrame("the snapshot interval", DirectorViewReasons.Interval);
    }

    /// <summary>
    /// Asks the camera for a frame. Returns immediately; the frame arrives on the loop.
    /// </summary>
    /// <param name="trigger">Why the shot was taken, for the log.</param>
    /// <param name="reason">
    /// What the host should be told about why it arrived. A frame a person asked for is
    /// answered even when nothing moved; a frame the timer produced is not.
    /// </param>
    private void CaptureRoomFrame(string trigger, string reason = DirectorViewReasons.Manual)
    {
        AutomatonDebug.LogInfo($"DirectorGame.CaptureRoomFrame: Entry - trigger={trigger}");

        var camera = _camera;
        if (camera == null)
        {
            AutomatonDebug.LogError("DirectorGame.CaptureRoomFrame: Exit - no camera");
            return;
        }

        if (!_settings.RoomWatchEnabled)
        {
            AddProblem("No room camera is configured. Choose one in Settings, F10.");
            AutomatonDebug.LogInfo("DirectorGame.CaptureRoomFrame: Exit - the room watch is off");
            return;
        }

        if (_roomCaptureRunning)
        {
            AutomatonDebug.LogInfo("DirectorGame.CaptureRoomFrame: Exit - a capture is already running");
            return;
        }

        // Marked before the interval is stamped, so a camera that takes several seconds
        // cannot have a second request queued behind it by the timer.
        _roomCaptureRunning = true;
        _lastRoomCaptureMs = _elapsedMs;
        _roomStatus = "Looking…";

        _ = CaptureRoomFrameAsync(camera, trigger, reason);

        AutomatonDebug.LogInfo("DirectorGame.CaptureRoomFrame: Exit - capture started");
    }

    private async Task CaptureRoomFrameAsync(RoomCamera camera, string trigger, string reason)
    {
        if (camera == null)
        {
            AutomatonDebug.LogError("DirectorGame.CaptureRoomFrameAsync: camera is null");
            return;
        }

        try
        {
            var frame = await camera.CaptureAsync();

            // Everything below touches graphics resources and drawing state, so it crosses
            // back to the loop rather than running on whichever thread WinRT finished on.
            Post(() =>
            {
                _roomCaptureRunning = false;

                if (frame == null)
                {
                    DescribeIdleRoomStatus();
                    return;
                }

                AdoptRoomFrame(frame);
            });

            if (frame == null)
            {
                // The camera already said why, through its Problem event.
                AutomatonDebug.LogWarning($"DirectorGame.CaptureRoomFrameAsync: {trigger} produced no frame");
                return;
            }

            // Off the loop on purpose. Decoding a thumbnail, re-encoding the frame and
            // writing it to a socket are all work the render thread has no business doing
            // between two frames it is meant to be drawing.
            await ConsiderSendingRoomFrameAsync(frame, reason);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.CaptureRoomFrameAsync: {trigger}: {ex.GetType().Name}: {ex.Message}");
            Post(() =>
            {
                _roomCaptureRunning = false;
                AddProblem($"The room camera failed: {ex.Message}");
                _roomStatus = "The camera failed. See the transcript.";
            });
        }
    }

    /// <summary>Turns the encoded frame into the texture the room panel draws. Loop only.</summary>
    private void AdoptRoomFrame(RoomFrame frame)
    {
        if (frame == null)
        {
            AutomatonDebug.LogError("DirectorGame.AdoptRoomFrame: frame is null");
            return;
        }

        if (frame.Jpeg == null || frame.Jpeg.Length == 0)
        {
            AutomatonDebug.LogError("DirectorGame.AdoptRoomFrame: the frame carries no bytes");
            return;
        }

        try
        {
            using var stream = new MemoryStream(frame.Jpeg, writable: false);
            var texture = Texture2D.FromStream(GraphicsDevice, stream);

            // The outgoing texture is disposed only once its replacement exists, so a
            // decode that throws leaves the last good frame on the panel rather than a
            // hole where the room used to be.
            _roomTexture?.Dispose();
            _roomTexture = texture;
            _roomStatus = $"Seen at {frame.CapturedAt.ToLocalTime():HH:mm:ss}";

            AutomatonDebug.LogInfo(
                $"DirectorGame.AdoptRoomFrame: {texture.Width}x{texture.Height} from {frame.Jpeg.Length} byte(s)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.AdoptRoomFrame: {ex.GetType().Name}: {ex.Message}");
            AddProblem($"That camera frame could not be decoded: {ex.Message}");
            _roomStatus = "The last frame could not be decoded.";
        }
    }

    /// <summary>
    /// Runs the local gate and, if the frame passes it, sends it to the Director host.
    ///
    /// This is where almost every frame stops. A still room produces a frame that differs
    /// from the last only by sensor noise, and sending that would buy a vision turn and a
    /// remark about nothing.
    /// </summary>
    private async Task ConsiderSendingRoomFrameAsync(RoomFrame frame, string reason)
    {
        if (frame == null)
        {
            AutomatonDebug.LogError("DirectorGame.ConsiderSendingRoomFrameAsync: frame is null");
            return;
        }

        var session = _session;
        if (session == null)
        {
            AutomatonDebug.LogWarning("DirectorGame.ConsiderSendingRoomFrameAsync: Exit - there is no session");
            return;
        }

        if (!_attached)
        {
            // Not worth a Problem line: the watch keeps running and keeps the panel
            // current, it simply has nobody to tell until the client attaches.
            AutomatonDebug.Log("DirectorGame.ConsiderSendingRoomFrameAsync: Exit - not attached to a Director");
            return;
        }

        try
        {
            var change = _changeDetector.Compare(frame.Jpeg);
            var sendReason = ResolveSendReason(change, reason);
            if (sendReason == null)
            {
                AutomatonDebug.Log(
                    "DirectorGame.ConsiderSendingRoomFrameAsync: Exit - nothing changed " +
                    $"(motion={change.Motion:F2}, brightness={change.Brightness:F2}, " +
                    $"threshold={_settings.RoomChangeThreshold})");
                return;
            }

            var payload = JpegBudgetEncoder.Reencode(frame.Jpeg, SentFrameMaximumEdge, context: "room view");
            var sequence = Interlocked.Increment(ref _roomSequence);

            // Recognition runs on the full frame, not the shrunk payload: a face is small
            // enough already without throwing away half its pixels first.
            var (people, unidentified) = RecogniseFaces(frame.Jpeg);

            var body = new DirectorViewBody
            {
                CapturedAt = frame.CapturedAt,
                Sequence = sequence,
                Reason = sendReason,
                MotionScore = change.Motion,
                BrightnessDelta = change.Brightness,
                SpeakComments = _settings.RoomSpeakComments,
                People = people,
                UnidentifiedFaces = unidentified,
                FaceRecognitionAvailable = _settings.RecogniseFaces && _faces != null
            };

            var texture = _roomTexture;
            if (texture != null)
            {
                body.Width = texture.Width;
                body.Height = texture.Height;
            }

            var sent = await session.SendViewAsync(body, payload);

            Post(() =>
            {
                _lastRoomSendMs = _elapsedMs;
                _roomStatus = sent
                    ? $"Sent at {frame.CapturedAt.ToLocalTime():HH:mm:ss} - {sendReason}"
                    : "That frame could not be sent.";
            });

            AutomatonDebug.LogInfo(
                $"DirectorGame.ConsiderSendingRoomFrameAsync: Exit - sequence={sequence}, reason={sendReason}, " +
                $"{payload.Length / 1024}KB, sent={sent}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.ConsiderSendingRoomFrameAsync: {ex.GetType().Name}: {ex.Message}");
            Post(() => AddProblem($"That camera frame could not be sent: {ex.Message}"));
        }
    }

    /// <summary>
    /// Finds and identifies faces in a frame.
    ///
    /// Returns the people recognised and a count of faces that were seen but could not be
    /// identified. The second number matters as much as the first: it is the difference
    /// between "the room is empty" and "someone is over there but too far away to know".
    ///
    /// Never throws. Face recognition failing is a reason to say less about the room, not
    /// a reason to stop watching it.
    /// </summary>
    private (List<DirectorViewPerson> People, int Unidentified) RecogniseFaces(byte[] jpeg)
    {
        if (!_settings.RecogniseFaces)
        {
            return ([], 0);
        }

        var recognition = _faces;
        var roster = _roster;
        if (recognition == null || roster == null || jpeg == null || jpeg.Length == 0)
        {
            return ([], 0);
        }

        try
        {
            using var frame = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgb24>(jpeg);
            var detected = recognition.Detect(frame);
            if (detected.Count == 0)
            {
                return ([], 0);
            }

            var people = new List<DirectorViewPerson>();
            var unidentified = 0;

            foreach (var face in detected)
            {
                var embedding = recognition.Embed(frame, face);
                if (embedding == null)
                {
                    // Seen, too small or too turned away to name. Counted, not guessed at.
                    unidentified++;
                    continue;
                }

                var (person, similarity) = roster.Identify(embedding);
                if (person == null)
                {
                    // Recognisable as a face, too close to somebody known to call a
                    // stranger and not close enough to name.
                    unidentified++;
                    continue;
                }

                // A person matched twice in one frame is one detection being counted
                // twice, not twins.
                if (people.Any(existing => string.Equals(existing.Id, person.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                people.Add(new DirectorViewPerson
                {
                    Id = person.Id,
                    Name = person.Name,
                    Confidence = similarity,
                    IsNew = similarity < FaceRoster.MatchThreshold
                });
            }

            AutomatonDebug.LogInfo(
                $"DirectorGame.RecogniseFaces: {people.Count} identified " +
                $"({string.Join(", ", people.Select(p => $"{p.Id}{(string.IsNullOrEmpty(p.Name) ? string.Empty : $"={p.Name}")}"))}), " +
                $"{unidentified} too small to name");

            return (people, unidentified);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.RecogniseFaces: {ex.GetType().Name}: {ex.Message}");
            return ([], 0);
        }
    }

    /// <summary>
    /// Applies a name the Director learned in conversation.
    ///
    /// The roster is here because the faces are here, but names are learned over there -
    /// somebody tells the Director "that is Operator" and it has to reach the machine that
    /// holds the face.
    /// </summary>
    private void NamePerson(string id, string name)
    {
        AutomatonDebug.LogInfo($"DirectorGame.NamePerson: Entry - id='{id}', name='{name}'");

        var roster = _roster;
        if (roster == null)
        {
            AutomatonDebug.LogWarning("DirectorGame.NamePerson: Exit - there is no roster");
            return;
        }

        if (roster.Name(id, name))
        {
            AddSystem($"Noted: {id} is {name}.");
        }
        else
        {
            AddProblem($"'{id}' is not someone this camera has seen.");
        }

        AutomatonDebug.LogInfo("DirectorGame.NamePerson: Exit");
    }

    /// <summary>
    /// Why this frame should be sent, or null when it should not be.
    ///
    /// Three ways past the gate, in the order they are worth having: a person asked, so
    /// answer them; the picture moved; or nothing has been sent for long enough that what
    /// the host remembers of the room is going stale.
    /// </summary>
    private string? ResolveSendReason(RoomChange change, string requestedReason)
    {
        if (string.Equals(requestedReason, DirectorViewReasons.Manual, StringComparison.Ordinal))
        {
            return DirectorViewReasons.Manual;
        }

        if (RoomChangeDetector.IsWorthSending(change, _settings.RoomChangeThreshold))
        {
            return DirectorViewReasons.Interval;
        }

        var reanchorMs = _settings.RoomReanchorMinutes * 60_000.0;
        if (_elapsedMs - _lastRoomSendMs >= reanchorMs)
        {
            return DirectorViewReasons.Reanchor;
        }

        return null;
    }

    /// <summary>Shows what the Director said about the room, under the picture.</summary>
    private void NoteRoomRemark(string remark)
    {
        if (string.IsNullOrWhiteSpace(remark))
        {
            AutomatonDebug.LogWarning("DirectorGame.NoteRoomRemark: the remark is empty");
            return;
        }

        _roomStatus = remark.Trim();

        AutomatonDebug.LogInfo($"DirectorGame.NoteRoomRemark: '{_roomStatus}'");
    }

    /// <summary>Refreshes the camera list the settings screen reads. Fire and forget.</summary>
    private void RefreshCameras()
    {
        _ = RefreshCamerasAsync();
    }

    private async Task RefreshCamerasAsync()
    {
        try
        {
            var cameras = await RoomCamera.ListDevicesAsync();
            Post(() =>
            {
                _cameras = cameras;

                // A camera that was chosen and is now gone is worth saying once, here,
                // rather than only when a snapshot fails several seconds later.
                DescribeIdleRoomStatus();
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.RefreshCamerasAsync: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Sets the room panel's caption for the case where there is no picture to describe.
    /// Never overwrites a caption that is describing a frame we actually have.
    /// </summary>
    private void DescribeIdleRoomStatus()
    {
        if (_roomTexture != null)
        {
            return;
        }

        if (!_settings.RoomWatchEnabled)
        {
            _roomStatus = "No camera. Choose one in Settings, F10.";
            return;
        }

        var configured = _settings.RoomCameraName;
        var present = _cameras.Any(camera =>
            string.Equals(camera.Name, configured, StringComparison.OrdinalIgnoreCase));

        _roomStatus = present || _cameras.Count == 0
            ? $"Watching through {configured}. F3 looks now."
            : $"'{configured}' is not present.";
    }

    /// <summary>
    /// Applies a settings change. A changed camera means the open pipeline is wrong, and a
    /// wrong pipeline keeps producing the old camera's pictures until it is closed.
    /// </summary>
    private void ReconfigureRoomWatch()
    {
        AutomatonDebug.LogInfo($"DirectorGame.ReconfigureRoomWatch: Entry - camera='{_settings.RoomCameraName}'");

        _camera?.Close();

        // The next interval tick should act on the new settings rather than waiting out
        // the remainder of an interval that belonged to the old ones.
        _lastRoomCaptureMs = double.NegativeInfinity;

        // A different camera sees a different room. Comparing its first frame against the
        // old camera's last one would report the change of camera as a change of room.
        _changeDetector.Forget();

        if (!_settings.RoomWatchEnabled)
        {
            _roomTexture?.Dispose();
            _roomTexture = null;
        }

        DescribeIdleRoomStatus();
        RefreshCameras();

        AutomatonDebug.LogInfo("DirectorGame.ReconfigureRoomWatch: Exit");
    }

    private void DisposeRoomWatch()
    {
        _camera?.Dispose();
        _camera = null;
        _faces?.Dispose();
        _faces = null;
        _roomTexture?.Dispose();
        _roomTexture = null;
    }
}
