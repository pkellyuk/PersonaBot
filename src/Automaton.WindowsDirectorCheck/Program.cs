using Automaton.Core.Director;
using Automaton.WindowsDirector;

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

if (failures.Count == 0)
{
    Console.WriteLine("PASS: Windows Director composer and settings checks passed.");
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
