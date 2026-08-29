using System.Text;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>What one frame turned into.</summary>
/// <param name="Changed">True when the room differs from what was remembered.</param>
/// <param name="Noteworthy">True when the change is worth interrupting a person over.</param>
/// <param name="Comment">What to say, when it is noteworthy. Empty otherwise.</param>
/// <param name="State">What is now believed about the room.</param>
public sealed record RoomObservation(bool Changed, bool Noteworthy, string Comment, string State, string SceneCaption);

/// <summary>
/// Watches the room a Director client's camera is pointed at, and remembers what is in it.
///
/// Runs beside the Director rather than inside it. A frame every few minutes pushed into
/// <c>director/main</c> would bury the conversation in photographs the Director never
/// asked for - the same problem <c>ToolImageMessages.DefaultRetainedImages</c> exists to
/// cap at two - and it would mean every remark about a coffee cup permanently occupied
/// context that the Director needs for its actual job.
///
/// So the watch keeps its own memory, one paragraph long, and each frame is a single
/// stateless turn: here is what you believed, here is a new photograph, what do you
/// believe now and is any of it worth saying. Nothing accumulates, so the hundredth frame
/// costs exactly what the first one did. The Director itself learns about the room only
/// through a remark that was judged worth making, or by asking - see <c>RoomStateTool</c>.
/// </summary>
public sealed class RoomWatchService
{
    /// <summary>
    /// How long one observation may take before it is abandoned.
    ///
    /// A vision turn on a local model is slower than a text turn but is still a single
    /// short answer. Past this the endpoint is not slow, it is not coming back - and a
    /// room watch that hangs would hold its gate closed against every frame after it.
    /// </summary>
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Observations kept alongside the state paragraph.
    ///
    /// Enough for the model to avoid repeating itself - "the light is still on" twice in
    /// five minutes is worse than silence - and few enough that the prompt stays the same
    /// size whether the watch has been running for a minute or a week.
    /// </summary>
    private const int RetainedObservations = 6;

    /// <summary>Characters of remembered state carried into the next turn.</summary>
    private const int MaximumStateCharacters = 1_200;

    private readonly Func<(IAIProvider Provider, string Model)> _resolveModel;

    /// <summary>
    /// Sends a name to whichever client owns the roster. Null when nobody is attached.
    ///
    /// A function rather than a reference to the host, because the watch has no business
    /// knowing what a transport is - and the attached client changes while it runs.
    /// </summary>
    public Func<string, string, Task<bool>>? NamePersonAsync { get; set; }

    /// <summary>
    /// One observation at a time.
    ///
    /// The state is read at the start of a turn and replaced at the end of it, so two
    /// overlapping turns would each build on the state the other was about to discard and
    /// one of them would simply be lost.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly object _stateLock = new();
    private readonly List<string> _observations = [];

    /// <summary>
    /// Who the client recognised most recently, and when.
    ///
    /// Kept so "who is in the room?" can be answered without waiting for the next frame,
    /// and so "that one is Operator" has something to attach a name to. Ids only - the faces
    /// themselves never leave the machine the camera is on.
    /// </summary>
    private readonly List<DirectorViewPerson> _lastSeenPeople = [];

    private DateTime _lastSeenPeopleAtUtc;

    /// <summary>
    /// Whether the watching camera can recognise faces at all.
    ///
    /// The difference between "I do not see anyone I know" and "I have no way to know
    /// anyone", which the Director was getting wrong: asked whether it could recognise a
    /// face it said no, while the camera beside it was matching that same face against a
    /// roster and had been told his name.
    /// </summary>
    private bool _faceRecognitionAvailable;
    private string _state = string.Empty;
    private DateTime _stateUpdatedAtUtc;
    private long _framesSeen;

    /// <param name="resolveModel">
    /// Supplies the provider and model to look through. A function rather than an
    /// instance because the Director's endpoint is configuration that can change while
    /// the host is running, and a watch holding a provider built at startup would keep
    /// talking to an endpoint the user has since moved.
    /// </param>
    public RoomWatchService(Func<(IAIProvider Provider, string Model)> resolveModel)
    {
        AutomatonDebug.LogInfo("RoomWatchService: Constructor entry");

        _resolveModel = resolveModel ?? throw new ArgumentNullException(nameof(resolveModel));

        AutomatonDebug.LogInfo("RoomWatchService: Constructor exit");
    }

    /// <summary>True once a frame has been looked at, so there is something to report.</summary>
    public bool HasSeenTheRoom
    {
        get
        {
            lock (_stateLock)
            {
                return !string.IsNullOrWhiteSpace(_state);
            }
        }
    }

    /// <summary>
    /// What is currently believed about the room, written for a person to read.
    ///
    /// This is what <c>RoomStateTool</c> hands the Director when it is asked what it can
    /// see, and it is deliberately prose rather than the JSON the model produced: the
    /// Director is going to say some of it out loud.
    /// </summary>
    public string DescribeRoom()
    {
        lock (_stateLock)
        {
            if (string.IsNullOrWhiteSpace(_state))
            {
                return "I have not seen the room. No camera has sent me a picture of it.";
            }

            var description = new StringBuilder();
            description.AppendLine(
                $"As of {_stateUpdatedAtUtc.ToLocalTime():HH:mm} " +
                $"({DescribeAge(DateTime.UtcNow - _stateUpdatedAtUtc)}), the room looks like this:");
            description.AppendLine(_state);

            if (_observations.Count > 0)
            {
                description.AppendLine();
                description.AppendLine("Recently noticed:");
                foreach (var observation in _observations)
                {
                    description.AppendLine($"- {observation}");
                }
            }

            return description.ToString().TrimEnd();
        }
    }

    /// <summary>Forgets the room. Used when the watching client detaches for good.</summary>
    public void Forget()
    {
        lock (_stateLock)
        {
            AutomatonDebug.LogInfo($"RoomWatchService.Forget: dropping state after {_framesSeen} frame(s)");
            _state = string.Empty;
            _observations.Clear();
            _lastSeenPeople.Clear();
            _framesSeen = 0;
        }
    }

    /// <summary>
    /// Who was in the room the last time the camera looked, written for a person to read.
    ///
    /// Separate from the room description because it answers a different question, and
    /// because it is the honest place to say "someone is there but too far away to know
    /// who" rather than letting the model guess from a blurry shape.
    /// </summary>
    public string DescribePeople()
    {
        lock (_stateLock)
        {
            if (_lastSeenPeopleAtUtc == default)
            {
                return "No camera has sent me anything about who is in the room.";
            }

            // Stated outright, every time. This is the Director's only way of knowing it
            // has this ability: nothing in its training says it can, and asked directly
            // it will say it cannot and then reach for guesswork about shirt colours.
            var capability = _faceRecognitionAvailable
                ? "I can recognise faces. The camera compares each face it sees against people it has " +
                  "already met, so I know when it is the same person again, and I can be told their name."
                : "I cannot recognise faces at the moment - the camera is not doing face recognition, so " +
                  "I can only describe who I see, not know them.";

            var when = $"As of {_lastSeenPeopleAtUtc.ToLocalTime():HH:mm}";

            if (_lastSeenPeople.Count == 0)
            {
                return _faceRecognitionAvailable
                    ? $"{capability} {when}, I did not recognise anyone in the room."
                    : capability;
            }

            var described = _lastSeenPeople.Select(person => string.IsNullOrWhiteSpace(person.Name)
                ? $"{person.Id}, who I have met before but nobody has named yet"
                : $"{person.Name} ({person.Id})");

            return $"{capability} {when}, the people I recognised were: {string.Join(", ", described)}.";
        }
    }

    /// <summary>
    /// Looks at one frame and decides what, if anything, is worth saying about it.
    ///
    /// Returns null when the frame could not be looked at - no model, an endpoint that
    /// did not answer, an answer that was not usable. Null is not an error the caller
    /// should surface: a room watch that cannot see is a feature that is off, not a fault
    /// worth interrupting a conversation with.
    /// </summary>
    /// <param name="jpeg">The encoded frame.</param>
    /// <param name="body">The header the client sent with it.</param>
    public async Task<RoomObservation?> ObserveAsync(
        byte[] jpeg,
        DirectorViewBody body,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo(
            $"RoomWatchService.ObserveAsync: Entry - bytes={jpeg?.Length ?? -1}, " +
            $"reason={body?.Reason ?? "(null)"}, sequence={body?.Sequence ?? -1}");

        if (jpeg == null || jpeg.Length == 0)
        {
            AutomatonDebug.LogError("RoomWatchService.ObserveAsync: Exit - there is no image to look at");
            return null;
        }

        if (body == null)
        {
            AutomatonDebug.LogError("RoomWatchService.ObserveAsync: Exit - body is null");
            return null;
        }

        // A frame arriving while one is being looked at is dropped rather than queued.
        // The queued one would be describing a room that has already moved on by the time
        // it ran, and the next snapshot is only seconds away.
        if (!await _gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            AutomatonDebug.LogInfo("RoomWatchService.ObserveAsync: Exit - an observation is already running");
            return null;
        }

        var started = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            string previousState;
            List<string> previousObservations;
            lock (_stateLock)
            {
                previousState = _state;
                previousObservations = [.. _observations];
                _framesSeen++;
            }

            var (provider, model) = _resolveModel();
            if (provider == null || string.IsNullOrWhiteSpace(model))
            {
                AutomatonDebug.LogWarning("RoomWatchService.ObserveAsync: Exit - no model is configured to look with");
                return null;
            }

            var messages = BuildMessages(jpeg, body, previousState, previousObservations);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ObservationTimeout);

            var response = await provider.GenerateResponseAsync(
                    messages,
                    // No tools. This turn answers a question about a photograph; a tool
                    // registry would only give it ways to wander off and do something else.
                    tools: [],
                    model,

                    // Low, because this is a comparison and not a creative act. A warm
                    // model invents changes that are not in the picture, which for a watch
                    // whose whole job is "did anything change" is the one failure that
                    // matters.
                    temperature: 0.15,

                    // Room enough for a paragraph of description and a sentence of
                    // remark, with slack: the run that taught us about reasoning_content
                    // hit a 150-token ceiling mid-thought and returned nothing at all.
                    maxTokens: 900,
                    cancellationToken: deadline.Token)
                .ConfigureAwait(false);

            // The answer, and then the reasoning if the answer had nothing usable in it.
            //
            // Learned from a real run: a model whose thinking was not turned off spent its
            // whole budget reasoning, described the room correctly in reasoning_content,
            // and returned an empty content. The Director's own server is started with
            // thinking off so this should not arise - but "should not" is not "cannot",
            // and having looked at the room it would be daft to throw the answer away
            // because it arrived in the other field.
            var observation = Parse(response?.Text, previousState)
                              ?? Parse(response?.Reasoning, previousState);
            if (observation == null)
            {
                AutomatonDebug.LogWarning(
                    $"RoomWatchService.ObserveAsync: Exit - the answer was not usable after " +
                    $"{started.ElapsedMilliseconds}ms: '{Truncate(response?.Text, 300)}'");
                return null;
            }

            RememberPeople(body);
            Remember(observation);

            AutomatonDebug.LogInfo(
                $"RoomWatchService.ObserveAsync: Exit - changed={observation.Changed}, " +
                $"noteworthy={observation.Noteworthy}, {started.ElapsedMilliseconds}ms, " +
                $"comment='{Truncate(observation.Comment, 120)}'");
            return observation;
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning(
                $"RoomWatchService.ObserveAsync: Exit - gave up after {started.ElapsedMilliseconds}ms");
            return null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"RoomWatchService.ObserveAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Builds the one-shot conversation: the instructions, then the picture.</summary>
    private static List<Message> BuildMessages(
        byte[] jpeg,
        DirectorViewBody body,
        string previousState,
        IReadOnlyList<string> previousObservations)
    {
        var asked = string.Equals(body.Reason, DirectorViewReasons.Manual, StringComparison.Ordinal);

        var instructions = new StringBuilder();
        instructions.AppendLine(
            "You are the eyes of an assistant that watches one room through a fixed webcam. " +
            "You are shown what you previously believed about that room and one new photograph of it. " +
            "Work out what is there now, and whether anything has changed that a person would want mentioned.");
        instructions.AppendLine();
        instructions.AppendLine("Reply with a single JSON object and nothing else:");
        instructions.AppendLine("{");
        instructions.AppendLine("  \"state\": \"one paragraph describing the room as it is in this photograph\",");
        instructions.AppendLine("  \"changed\": true or false,");
        instructions.AppendLine("  \"noteworthy\": true or false,");
        instructions.AppendLine("  \"comment\": \"one short sentence, spoken to the person, or empty\",");
        instructions.AppendLine("  \"sceneCaption\": \"a concise 3-12 word sentence describing this photograph\"");
        instructions.AppendLine("}");
        instructions.AppendLine();
        instructions.AppendLine(
            "'noteworthy' is a high bar, because saying so interrupts someone. Set it true for: " +
            "a person arriving or leaving; an animal; something appearing, vanishing or moving that " +
            "a person would notice; lights going on or off; anything that looks wrong - something " +
            "knocked over, spilled, left running, or a door left open.");
        instructions.AppendLine(
            "Set it false for: the same person simply shifting position or moving their hands; " +
            "small movements; the light drifting; camera noise or focus changes; and anything you " +
            "have already remarked on in the notes below. When in doubt, set it false.");
        instructions.AppendLine(
            "Never describe or comment on how a person looks. Report what is happening in the room, not who is in it.");
        instructions.AppendLine(
            "Keep 'comment' to one plain sentence, as if spoken across the room. No preamble and no JSON inside it.");

        if (asked)
        {
            // A person pressed the button. Answering "nothing has changed" is a perfectly
            // good answer to that, where silence looks like the feature is broken.
            instructions.AppendLine();
            instructions.AppendLine(
                "A person has just asked you to look, so set 'noteworthy' true and answer them in " +
                "'comment' even if nothing has changed - in that case say plainly what you can see.");
        }

        var context = new StringBuilder();
        if (string.IsNullOrWhiteSpace(previousState))
        {
            context.AppendLine(
                "You have not seen this room before. Describe it, set 'changed' false, and set " +
                "'noteworthy' false unless something in it plainly needs attention.");
        }
        else
        {
            context.AppendLine("This is what you previously believed about the room:");
            context.AppendLine(previousState);

            if (previousObservations.Count > 0)
            {
                context.AppendLine();
                context.AppendLine("You have already remarked on these, so do not repeat them:");
                foreach (var observation in previousObservations)
                {
                    context.AppendLine($"- {observation}");
                }
            }
        }

        if (body.People.Count > 0 || body.UnidentifiedFaces > 0)
        {
            context.AppendLine();
            context.AppendLine("The camera recognises faces, and in this photograph it found:");

            foreach (var person in body.People)
            {
                var who = string.IsNullOrWhiteSpace(person.Name)
                    ? $"{person.Id}, whose name nobody has told you"
                    : $"{person.Name} ({person.Id})";
                var certainty = person.IsNew ? "someone it has not seen before" : $"confidence {person.Confidence:F2}";
                context.AppendLine($"- {who}, {certainty}");
            }

            if (body.UnidentifiedFaces > 0)
            {
                context.AppendLine(
                    $"- and {body.UnidentifiedFaces} face(s) it could see but not identify, which means too far " +
                    "away or turned away. Say someone is there; do not guess who.");
            }

            context.AppendLine(
                "Trust these over your own impression of who is in the picture. Use a name when you have one.");
        }

        context.AppendLine();
        context.AppendLine(
            $"The photograph below was taken at {body.CapturedAt.ToLocalTime():HH:mm:ss}. " +
            $"A local comparison of it against the previous frame measured movement of " +
            $"{body.MotionScore:F1} and a brightness change of {body.BrightnessDelta:F1}, " +
            "on a scale where a still room is near zero. That measurement is a hint, not a verdict.");

        return
        [
            new Message
            {
                Role = "system",
                Content = instructions.ToString().TrimEnd()
            },
            new Message
            {
                Role = "user",
                Content = context.ToString().TrimEnd(),

                // The image rides on the user message, which is the only role the
                // OpenAI-compatible schema accepts an image_url part on. llama-server
                // answers 400 rather than degrading if it appears anywhere else.
                Attachments =
                [
                    new ChatAttachment
                    {
                        FileName = $"room-{body.Sequence}.jpg",
                        MediaType = string.IsNullOrWhiteSpace(body.MediaType) ? DirectorViewFormats.Jpeg : body.MediaType,
                        Kind = ChatAttachmentKind.Image,
                        ByteSize = jpeg.Length,
                        Base64Data = Convert.ToBase64String(jpeg)
                    }
                ]
            }
        ];
    }

    /// <summary>Records who the client recognised in this frame.</summary>
    private void RememberPeople(DirectorViewBody body)
    {
        lock (_stateLock)
        {
            _lastSeenPeople.Clear();
            _lastSeenPeople.AddRange(body.People);
            _lastSeenPeopleAtUtc = body.CapturedAt;
            _faceRecognitionAvailable = body.FaceRecognitionAvailable;
        }
    }

    /// <summary>
    /// Attaches a name to somebody the camera has seen.
    ///
    /// The roster is on the client, so this is a request travelling the other way down
    /// the same socket the frames came up. Returns what to tell the human.
    /// </summary>
    public async Task<string> NameAsync(string id, string name)
    {
        AutomatonDebug.LogInfo($"RoomWatchService.NameAsync: Entry - id='{id}', name='{name}'");

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return "I need both which person and what to call them.";
        }

        id = id.Trim();
        name = name.Trim();

        lock (_stateLock)
        {
            var known = _lastSeenPeople.FirstOrDefault(person =>
                string.Equals(person.Id, id, StringComparison.OrdinalIgnoreCase));

            if (known != null)
            {
                // Update the local copy immediately so the answer to "who is here" is
                // right straight away rather than after the next frame arrives.
                known.Name = name;
            }
        }

        var send = NamePersonAsync;
        if (send == null)
        {
            AutomatonDebug.LogWarning("RoomWatchService.NameAsync: Exit - no client is attached to tell");
            return "I cannot reach the camera to remember that right now.";
        }

        var sent = await send(id, name).ConfigureAwait(false);

        AutomatonDebug.LogInfo($"RoomWatchService.NameAsync: Exit - sent={sent}");
        return sent
            ? $"I will remember that {id} is {name}."
            : "I could not reach the camera to remember that.";
    }

    /// <summary>Replaces the remembered state, and keeps the remark if there was one.</summary>
    private void Remember(RoomObservation observation)
    {
        if (observation == null)
        {
            AutomatonDebug.LogError("RoomWatchService.Remember: observation is null");
            return;
        }

        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(observation.State))
            {
                _state = Truncate(observation.State, MaximumStateCharacters);
                _stateUpdatedAtUtc = DateTime.UtcNow;
            }

            if (!observation.Noteworthy || string.IsNullOrWhiteSpace(observation.Comment))
            {
                return;
            }

            _observations.Add($"{DateTime.Now:HH:mm} {observation.Comment}");
            if (_observations.Count > RetainedObservations)
            {
                _observations.RemoveRange(0, _observations.Count - RetainedObservations);
            }
        }
    }

    /// <summary>
    /// Reads the model's answer, tolerating the wrapping models put around JSON.
    ///
    /// Returns null rather than guessing when there is no object in it at all. A watch
    /// that invented an observation from unparseable output would put words in the
    /// Director's mouth, and the Director says them out loud.
    /// </summary>
    private static RoomObservation? Parse(string? answer, string previousState)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return null;
        }

        var json = ExtractObject(answer);
        if (json == null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var state = ReadString(root, "state");
            var comment = ReadString(root, "comment");
            var sceneCaption = NormalizeSceneCaption(ReadString(root, "sceneCaption"));
            var changed = ReadBoolean(root, "changed");
            var noteworthy = ReadBoolean(root, "noteworthy");

            // A remark with nothing in it is not a remark. Without this, a model that
            // sets the flag and forgets the sentence produces an empty spoken line.
            if (noteworthy && string.IsNullOrWhiteSpace(comment))
            {
                AutomatonDebug.LogWarning("RoomWatchService.Parse: noteworthy was set with no comment, treating it as not noteworthy");
                noteworthy = false;
            }

            return new RoomObservation(
                changed,
                noteworthy,
                comment.Trim(),
                string.IsNullOrWhiteSpace(state) ? previousState : state.Trim(),
                sceneCaption);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"RoomWatchService.Parse: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Scene captions are drawn by a small ASCII atlas on the Windows client. Keep the
    /// model's answer short and atlas-safe rather than letting a malformed response turn
    /// the scene into a transcript.
    /// </summary>
    private static string NormalizeSceneCaption(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var caption = new StringBuilder(120);
        var previousWasWhitespace = false;
        foreach (var character in value.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                if (caption.Length > 0)
                {
                    previousWasWhitespace = true;
                }
                continue;
            }

            if (character < ' ' || character > '~')
            {
                continue;
            }

            if (previousWasWhitespace)
            {
                caption.Append(' ');
                previousWasWhitespace = false;
            }

            caption.Append(character);
            if (caption.Length == 120)
            {
                break;
            }
        }

        return caption.ToString().Trim();
    }

    /// <summary>The first balanced JSON object in the text, ignoring braces inside strings.</summary>
    private static string? ExtractObject(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (character == '\\' && inString)
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
            {
                continue;
            }

            if (character == '{')
            {
                depth++;
                continue;
            }

            if (character != '}')
            {
                continue;
            }

            depth--;
            if (depth == 0)
            {
                return text[start..(index + 1)];
            }
        }

        AutomatonDebug.LogWarning("RoomWatchService.ExtractObject: the answer opened an object it never closed");
        return null;
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>
    /// Reads a boolean, accepting the string forms models produce when they forget the
    /// schema. Anything else is false, which is the quiet answer.
    /// </summary>
    private static bool ReadBoolean(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            JsonValueKind.Number => value.TryGetInt32(out var number) && number != 0,
            _ => false
        };
    }

    private static string DescribeAge(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        if (age < TimeSpan.FromHours(1))
        {
            var minutes = (int)age.TotalMinutes;
            return $"{minutes} minute{(minutes == 1 ? string.Empty : "s")} ago";
        }

        var hours = (int)age.TotalHours;
        return $"{hours} hour{(hours == 1 ? string.Empty : "s")} ago";
    }

    private static string Truncate(string? text, int maximum)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= maximum ? text : text[..maximum] + "…";
    }
}
