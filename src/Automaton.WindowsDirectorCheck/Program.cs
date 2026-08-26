using Automaton.Core.Director;
using Automaton.WindowsDirector;
using Automaton.WindowsDirector.Rendering;
using Automaton.Core.Services;
using Microsoft.Xna.Framework;
using System.Drawing;
using System.Drawing.Imaging;

// Focused check for the Windows Director's own logic - the parts that are not the shared
// Director core and not the render loop. Editing and settings clamping are what a person
// notices immediately when they break, and neither needs a graphics device to check.

var failures = new List<string>();

CheckTypingAndCaret();
CheckBackspaceAndDelete();
CheckBackspaceWord();
CheckControlCharactersAreRejected();
CheckDictationSpacing();
CheckTakeEmptiesTheComposer();
CheckSettingsClampTheAutoSendPause();
CheckRoomWatchClamps();
CheckSceneCameraLooksAndWalks();
CheckScenePanelPicking();
CheckRoomChangeDetector();
CheckJpegBudget();
CheckSettingsRowsAllReachable();

if (failures.Count == 0)
{
    Console.WriteLine("PASS: Windows Director composer, settings, room-watch, scene, settings-scrolling and imaging checks passed.");
    return 0;
}

foreach (var failure in failures)
{
    Console.WriteLine($"FAIL: {failure}");
}

return 1;

void CheckTypingAndCaret()
{
    var composer = new TextComposer();
    Type(composer, "hello");

    Expect(composer.Text == "hello", $"typing: expected 'hello', got '{composer.Text}'");
    Expect(composer.Caret == 5, $"typing: expected the caret at 5, got {composer.Caret}");

    // Typing in the middle, which is the whole reason the caret is tracked separately.
    composer.MoveToStart();
    Type(composer, "oh ");
    Expect(composer.Text == "oh hello", $"typing: inserting at the caret gave '{composer.Text}'");

    composer.MoveToEnd();
    Expect(composer.Caret == composer.Text.Length, "typing: End did not reach the end");

    // The caret must never leave the text.
    composer.MoveRight();
    composer.MoveRight();
    Expect(composer.Caret == composer.Text.Length, "typing: the caret ran past the end");

    composer.MoveToStart();
    composer.MoveLeft();
    Expect(composer.Caret == 0, "typing: the caret ran before the start");
}

void CheckBackspaceAndDelete()
{
    var composer = new TextComposer();
    Type(composer, "abcd");

    composer.Backspace();
    Expect(composer.Text == "abc", $"editing: backspace gave '{composer.Text}'");

    composer.MoveToStart();
    composer.Delete();
    Expect(composer.Text == "bc", $"editing: delete gave '{composer.Text}'");

    // Neither key may do anything at the ends, and neither may throw.
    composer.MoveToStart();
    composer.Backspace();
    composer.MoveToEnd();
    composer.Delete();
    Expect(composer.Text == "bc", $"editing: an edit at the boundary changed the text to '{composer.Text}'");
}

void CheckBackspaceWord()
{
    var composer = new TextComposer();
    Type(composer, "check the worker");
    composer.BackspaceWord();

    Expect(composer.Text == "check the ", $"editing: Ctrl+Backspace gave '{composer.Text}'");

    // Trailing spaces belong to the word being deleted, or a second press only eats space.
    composer.BackspaceWord();
    Expect(composer.Text == "check ", $"editing: a second Ctrl+Backspace gave '{composer.Text}'");
}

void CheckControlCharactersAreRejected()
{
    var composer = new TextComposer();
    Type(composer, "ok");
    composer.Insert('\t');
    composer.Insert('\b');
    composer.Insert('');

    Expect(composer.Text == "ok", $"editing: a control character was inserted, giving '{composer.Text}'");
}

void CheckDictationSpacing()
{
    var composer = new TextComposer();

    composer.AppendDictation("  check the worker  ");
    Expect(composer.Text == "check the worker", $"dictation: expected trimmed words, got '{composer.Text}'");

    // A second phrase needs exactly one separating space.
    composer.AppendDictation("and report back");
    Expect(
        composer.Text == "check the worker and report back",
        $"dictation: expected one separating space, got '{composer.Text}'");

    // No double space when the text already ends in one.
    var spaced = new TextComposer();
    Type(spaced, "start ");
    spaced.AppendDictation("here");
    Expect(spaced.Text == "start here", $"dictation: expected no doubled space, got '{spaced.Text}'");

    // Nothing spoken is nothing appended.
    var untouched = new TextComposer();
    untouched.AppendDictation("   ");
    untouched.AppendDictation(null);
    Expect(untouched.Text.Length == 0, $"dictation: empty words changed the composer to '{untouched.Text}'");
}

void CheckTakeEmptiesTheComposer()
{
    var composer = new TextComposer();
    Type(composer, "  send me  ");

    var taken = composer.Take();

    Expect(taken == "send me", $"send: expected the trimmed message, got '{taken}'");
    Expect(composer.Text.Length == 0, "send: the composer still held the message after it was taken");
    Expect(composer.Caret == 0, "send: the caret was not reset after the message was taken");

    // Taking twice must not send the same words again.
    Expect(composer.Take().Length == 0, "send: taking a second time produced text again");
}

// The settings file is hand-editable, so a value from outside the supported range has to
// come back inside it rather than producing a timer that fires instantly or never.
void CheckSettingsClampTheAutoSendPause()
{
    Expect(
        DirectorAutoSend.ClampPauseMs(0) == DirectorAutoSend.PauseMinimumMs,
        "settings: a zero pause was not clamped up");
    Expect(
        DirectorAutoSend.ClampPauseMs(int.MaxValue) == DirectorAutoSend.PauseMaximumMs,
        "settings: a huge pause was not clamped down");
    Expect(
        WindowsDirectorSettings.SystemDefaultInputDevice < 0,
        "settings: the system-default input device must be negative to mean WAVE_MAPPER");
}

void Expect(bool condition, string failure)
{
    if (!condition)
    {
        failures.Add(failure);
    }
}

static void Type(TextComposer composer, string text)
{
    foreach (var character in text)
    {
        composer.Insert(character);
    }
}


// --------------------------------------------------------------------- the room watch

void CheckRoomWatchClamps()
{
    // Zero is what a settings file written before these fields existed deserialises to,
    // and it must mean "never set" rather than "as fast as possible". Getting this wrong
    // would silently opt every existing install into a five-second camera.
    Expect(
        RoomWatchDefaults.ClampSnapshotSeconds(0) == RoomWatchDefaults.SnapshotSecondsDefault,
        "room watch: an unset snapshot interval did not fall back to the default");
    Expect(
        RoomWatchDefaults.ClampChangeThreshold(0) == RoomWatchDefaults.ChangeThresholdDefault,
        "room watch: an unset change threshold did not fall back to the default");
    Expect(
        RoomWatchDefaults.ClampReanchorMinutes(0) == RoomWatchDefaults.ReanchorMinutesDefault,
        "room watch: an unset re-anchor interval did not fall back to the default");
    Expect(
        RoomWatchDefaults.ClampMouseLookSensitivity(0) == RoomWatchDefaults.MouseLookSensitivityDefault,
        "room watch: an unset mouse sensitivity did not fall back to the default");

    // A value that was set, but set badly, is brought inside the range rather than replaced.
    // The fastest interval must survive being clamped. It is the whole point of the floor
    // being one second, and a stray Math.Max would silently undo it.
    Expect(
        RoomWatchDefaults.ClampSnapshotSeconds(RoomWatchDefaults.SnapshotSecondsMinimum)
            == RoomWatchDefaults.SnapshotSecondsMinimum,
        "room watch: the fastest snapshot interval was not accepted");
    Expect(
        RoomWatchDefaults.ClampSnapshotSeconds(-4) == RoomWatchDefaults.SnapshotSecondsDefault,
        "room watch: a negative snapshot interval did not fall back to the default");
    Expect(
        RoomWatchDefaults.ClampSnapshotSeconds(100_000) == RoomWatchDefaults.SnapshotSecondsMaximum,
        "room watch: a snapshot interval above the maximum was not lowered to it");
    Expect(
        RoomWatchDefaults.ClampChangeThreshold(9_000) == RoomWatchDefaults.ChangeThresholdMaximum,
        "room watch: a change threshold above the maximum was not lowered to it");
    Expect(
        RoomWatchDefaults.ClampReanchorMinutes(9_000) == RoomWatchDefaults.ReanchorMinutesMaximum,
        "room watch: a re-anchor interval above the maximum was not lowered to it");

    // A sensible value passes through untouched.
    Expect(
        RoomWatchDefaults.ClampSnapshotSeconds(45) == 45,
        "room watch: a valid snapshot interval was altered");
}

// -------------------------------------------------------------------------- the scene

void CheckSceneCameraLooksAndWalks()
{
    var camera = new SceneCamera();
    var restingYaw = camera.Yaw;
    var restingPosition = camera.Position;

    // Moving the mouse right turns right, and the sign of that is the difference between
    // a view that follows the hand and one that fights it.
    camera.Look(120, 0, 100);
    Expect(camera.Yaw < restingYaw, "camera: moving the mouse right did not turn right");

    camera.Reset();
    Expect(
        Math.Abs(camera.Yaw - restingYaw) < 0.0001f,
        "camera: reset did not restore the resting yaw");
    Expect(
        Vector3.Distance(camera.Position, restingPosition) < 0.0001f,
        "camera: reset did not restore the resting position");

    // Straight up must stay reachable-but-not-reached: at exactly vertical the look-at
    // matrix degenerates and the whole scene flips over.
    camera.Look(0, -100_000, 400);
    Expect(camera.Pitch < MathHelper.PiOver2, "camera: looking up was not stopped short of vertical");
    camera.Look(0, 200_000, 400);
    Expect(camera.Pitch > -MathHelper.PiOver2, "camera: looking down was not stopped short of vertical");

    // Walking follows the facing flattened onto the floor, so looking at the ceiling and
    // pressing W must not lift the viewer off it.
    camera.Reset();
    camera.Look(0, -400, 100);
    var before = camera.Position;
    camera.Walk(1f, 0f, 0f, 1f, running: false);
    Expect(
        Math.Abs(camera.Position.Y - before.Y) < 0.0001f,
        "camera: walking forward while looking up changed the height");
    Expect(
        Vector3.Distance(camera.Position, before) > 0.5f,
        "camera: walking forward did not move the viewer");

    // Diagonals must not be faster than straight lines.
    camera.Reset();
    var start = camera.Position;
    camera.Walk(1f, 0f, 0f, 1f, running: false);
    var straight = Vector3.Distance(camera.Position, start);

    camera.Reset();
    camera.Walk(1f, 1f, 0f, 1f, running: false);
    var diagonal = Vector3.Distance(camera.Position, start);
    Expect(
        Math.Abs(diagonal - straight) < 0.01f,
        $"camera: a diagonal travelled {diagonal:F3} against {straight:F3} straight");
}

void CheckScenePanelPicking()
{
    // A panel one unit wide facing the viewer, sitting at the origin.
    var panel = new ScenePanel(
        "check",
        200,
        100,
        2f,
        Vector3.Zero,
        0f,
        new Vector3(-5f, -5f, -5f),
        new Vector3(5f, 5f, 5f),
        1f);

    // Straight at the middle of it lands in the middle of the surface.
    var hit = panel.TryPick(new Vector3(0f, 0f, 5f), -Vector3.UnitZ, out var pixel, out var distance);
    Expect(hit, "panel: a ray aimed at the centre did not hit");
    Expect(pixel.X == 100 && pixel.Y == 50, $"panel: the centre mapped to {pixel.X},{pixel.Y} rather than 100,50");
    Expect(Math.Abs(distance - 5f) < 0.001f, $"panel: the hit was reported at {distance:F3} rather than 5");

    // Past the edge is a miss, not a clamped hit - otherwise every click anywhere on
    // screen would land on some pixel of some panel.
    Expect(
        !panel.TryPick(new Vector3(4f, 0f, 5f), -Vector3.UnitZ, out _, out _),
        "panel: a ray past the edge was reported as a hit");

    // Behind the viewer is a miss too.
    Expect(
        !panel.TryPick(new Vector3(0f, 0f, 5f), Vector3.UnitZ, out _, out _),
        "panel: a ray pointing away from the panel was reported as a hit");

    // An invisible panel is out of the picking entirely, which is what lets a panel be
    // hidden without every hit test learning about it.
    panel.Visible = false;
    Expect(
        !panel.TryPick(new Vector3(0f, 0f, 5f), -Vector3.UnitZ, out _, out _),
        "panel: a hidden panel was still pickable");
}


// ------------------------------------------------------------------- the change gate

void CheckRoomChangeDetector()
{
    var detector = new RoomChangeDetector();

    // The first frame has nothing to compare against and must always be sent: it is what
    // the host builds its whole idea of the room from.
    var room = Photograph(seed: 1, brightnessShift: 0, blockShift: 0);
    var first = detector.Compare(room);
    Expect(first.IsFirst, "gate: the first frame was not reported as the first");
    Expect(
        RoomChangeDetector.IsWorthSending(first, RoomWatchDefaults.ChangeThresholdDefault),
        "gate: the first frame was not judged worth sending");

    // The identical frame again is the still-room case, and the whole reason the gate
    // exists. It must cost nothing.
    var identical = detector.Compare(room);
    Expect(!identical.IsFirst, "gate: the second frame was reported as the first");
    Expect(identical.Motion < 0.5, $"gate: an identical frame scored {identical.Motion:F3} of motion");
    Expect(
        !RoomChangeDetector.IsWorthSending(identical, RoomWatchDefaults.ChangeThresholdDefault),
        "gate: an identical frame was judged worth sending");

    // A uniform lightening is a lamp or the sun, not movement. Brightness must catch it
    // and motion must not, or every cloud passing the window reads as the room moving.
    detector.Forget();
    detector.Compare(Photograph(seed: 1, brightnessShift: 0, blockShift: 0));
    var brighter = detector.Compare(Photograph(seed: 1, brightnessShift: 30, blockShift: 0));
    Expect(
        brighter.Brightness > 20,
        $"gate: a 30-level lightening was measured as {brighter.Brightness:F2}");
    Expect(
        brighter.Motion < RoomWatchDefaults.ChangeThresholdDefault,
        $"gate: a uniform lightening was reported as {brighter.Motion:F2} of motion");
    Expect(
        RoomChangeDetector.IsWorthSending(brighter, RoomWatchDefaults.ChangeThresholdDefault),
        "gate: a light going on was not judged worth sending");

    // Something moving in the frame is motion, with the overall brightness unchanged.
    detector.Forget();
    detector.Compare(Photograph(seed: 1, brightnessShift: 0, blockShift: 0));
    var moved = detector.Compare(Photograph(seed: 1, brightnessShift: 0, blockShift: 20));
    Expect(
        moved.Motion > RoomWatchDefaults.ChangeThresholdDefault,
        $"gate: a moved block scored only {moved.Motion:F2} of motion");
    Expect(
        RoomChangeDetector.IsWorthSending(moved, RoomWatchDefaults.ChangeThresholdDefault),
        "gate: a moved block was not judged worth sending");

    // Rubbish in must not become movement out: an undecodable frame is not a changed room.
    detector.Forget();
    var nonsense = detector.Compare([0x01, 0x02, 0x03, 0x04]);
    Expect(!nonsense.IsFirst, "gate: an undecodable frame was adopted as a baseline");
    Expect(
        !RoomChangeDetector.IsWorthSending(nonsense, RoomWatchDefaults.ChangeThresholdDefault),
        "gate: an undecodable frame was judged worth sending");
}

// --------------------------------------------------------------------- the byte budget

void CheckJpegBudget()
{
    // A full-size webcam frame, which is what actually arrives, against the budget the
    // proxy at the far end imposes.
    var frame = Photograph(seed: 7, brightnessShift: 0, blockShift: 0, width: 1920, height: 1080);
    var sent = JpegBudgetEncoder.Reencode(frame, 1024, JpegBudgetEncoder.DefaultMaxBytes, "check");

    Expect(
        sent.Length <= JpegBudgetEncoder.DefaultMaxBytes,
        $"budget: a 1920x1080 frame came out at {sent.Length / 1024}KB, over the " +
        $"{JpegBudgetEncoder.DefaultMaxBytes / 1024}KB budget");
    Expect(sent.Length > 0 && sent[0] == 0xFF && sent[1] == 0xD8, "budget: the result is not a JPEG");

    using var check = Image.FromStream(new MemoryStream(sent));
    Expect(
        Math.Max(check.Width, check.Height) == 1024,
        $"budget: the longest edge came out at {Math.Max(check.Width, check.Height)} rather than 1024");

    // Never upscaled: a small camera's frame must not be inflated to the edge budget.
    var small = Photograph(seed: 7, brightnessShift: 0, blockShift: 0, width: 320, height: 240);
    var keptSmall = JpegBudgetEncoder.Reencode(small, 1024, JpegBudgetEncoder.DefaultMaxBytes, "check");
    using var smallCheck = Image.FromStream(new MemoryStream(keptSmall));
    Expect(
        smallCheck.Width == 320 && smallCheck.Height == 240,
        $"budget: a 320x240 frame was resized to {smallCheck.Width}x{smallCheck.Height}");
}

/// <summary>
/// A repeatable stand-in for a photograph: enough varied detail that it compresses like a
/// real scene rather than like a flat colour, plus two knobs the gate is measured with.
/// </summary>
byte[] Photograph(int seed, int brightnessShift, int blockShift, int width = 640, int height = 480)
{
    var random = new Random(seed);
    using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);

    for (var y = 0; y < height; y++)
    {
        for (var x = 0; x < width; x++)
        {
            var value = Math.Clamp(
                (int)(120 + 60 * Math.Sin(x / 9.0) * Math.Cos(y / 11.0)) + random.Next(-14, 15) + brightnessShift,
                0,
                255);
            bitmap.SetPixel(x, y, System.Drawing.Color.FromArgb(value, value, value));
        }
    }

    // One solid block, moved by blockShift. This is the "something in the room moved"
    // signal, and it is deliberately local so it barely shifts the overall brightness.
    using (var graphics = Graphics.FromImage(bitmap))
    {
        graphics.FillRectangle(
            Brushes.White,
            new System.Drawing.Rectangle(width / 4 + blockShift * (width / 128), height / 3, width / 6, height / 4));
    }

    using var stream = new MemoryStream();
    bitmap.Save(stream, ImageFormat.Png);
    return stream.ToArray();
}


// ------------------------------------------------------- every settings row is reachable

void CheckSettingsRowsAllReachable()
{
    // The panel is a fixed height and the room watch added six rows to it. Every row must
    // still be reachable by moving the focus, or a setting exists that nobody can change -
    // which is exactly how "Room camera" would have looked to a user on the old build.
    var settings = WindowsDirectorSettings.Load();
    var screen = new SettingsScreen(
        settings,
        () => [(-1, "Default")],
        () => [new RoomCameraDevice("id", "A Camera")]);

    var count = screen.Fields.Count;

    // The real geometry: a 720-tall surface, the panel inset, the heading, the divider and
    // the footer. Mirrors DrawSettings so the arithmetic is checked rather than assumed.
    const int SurfaceHeight = 720;
    const int RowHeight = 38;
    const int FooterHeight = 86;

    var panelHeight = Math.Min(SurfaceHeight - 60, 70 + count * RowHeight + FooterHeight);
    var panelTop = Math.Max(20, (SurfaceHeight - panelHeight) / 2);
    var panelBottom = panelTop + panelHeight;

    // Heading line plus the paddings DrawSettings applies before the first row.
    var rowsTop = panelTop + 14 + 22 + 12 + 10;
    var visibleRows = Math.Max(1, (panelBottom - FooterHeight - rowsTop) / RowHeight);

    Expect(visibleRows >= 1, "settings: no rows fit in the panel at all");

    // Walking the focus from top to bottom must put every single row on screen at some
    // point, and no row may ever be drawn past the footer.
    var seen = new HashSet<int>();
    for (var focus = 0; focus < count; focus++)
    {
        var first = count <= visibleRows ? 0 : Math.Max(0, Math.Min(focus - 1, count - visibleRows));
        var last = Math.Min(count, first + visibleRows);

        Expect(
            focus >= first && focus < last,
            $"settings: with the focus on row {focus}, the visible window was {first}..{last - 1}");

        Expect(
            rowsTop + (last - first) * RowHeight <= panelBottom - FooterHeight,
            $"settings: the visible rows for focus {focus} run into the footer");

        for (var index = first; index < last; index++)
        {
            seen.Add(index);
        }
    }

    Expect(
        seen.Count == count,
        $"settings: only {seen.Count} of {count} rows can ever be brought on screen");

    // And the row this whole exercise was about is actually there.
    Expect(
        screen.Fields.Any(field => field.Label == "Room camera"),
        "settings: there is no 'Room camera' row at all");
}
