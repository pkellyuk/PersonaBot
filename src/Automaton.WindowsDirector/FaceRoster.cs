using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.WindowsDirector;

/// <summary>One person the roster has learned, and the faces it knows them by.</summary>
public sealed class RosterPerson
{
    /// <summary>Stable, opaque, and the only thing that ever crosses the wire.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>What to call them, once somebody says. Empty until then.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Several embeddings per person, not one.
    ///
    /// A single stored face is a single pose under a single light, and the same person in
    /// a different chair drifts away from it. Keeping a handful of views and matching
    /// against the best of them is what makes recognition survive an ordinary day.
    /// </summary>
    [JsonPropertyName("faces")]
    public List<float[]> Faces { get; set; } = [];

    [JsonPropertyName("firstSeen")]
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("lastSeen")]
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

/// <summary>
/// Who the camera has seen, kept on the machine the camera is attached to.
///
/// This is the only place face data exists. Embeddings are written here and nowhere else:
/// they are not sent to the Director host, not carried in a view frame, and not included
/// in anything the model is shown. What leaves this machine is an id - "p1" - and, once
/// somebody has said it, a name.
///
/// Matching is deliberately conservative. Recognising nobody is a mild disappointment;
/// confidently greeting the wrong person is the failure that makes the whole feature feel
/// untrustworthy, so the bar for claiming a match is set above the model's own threshold
/// and faces too small to judge never get here at all.
/// </summary>
public sealed class FaceRoster
{
    /// <summary>
    /// How similar a face must be to a stored one to count as that person.
    ///
    /// Above SFace's published 0.363, on purpose. Measured in the room this was built
    /// for, the same person across three hours and a change of pose scored 0.51, so 0.45
    /// still recognises them while leaving real distance from the threshold where a
    /// stranger could slip through.
    /// </summary>
    public const float MatchThreshold = 0.45f;

    /// <summary>
    /// Below the match threshold but too close to call a stranger.
    ///
    /// The measured gap between "same person on another day" (0.51) and the threshold
    /// (0.45) is thin, so an ordinary frame of a known person - turned slightly, lit
    /// differently - lands just under it now and then. Minting a new person for each of
    /// those fills the roster with ghosts of somebody it already knows, which is exactly
    /// what happened in the field: one named person and two spurious singletons.
    ///
    /// A face in this band is reported as seen but unidentified. Saying "someone is
    /// there" is honest; inventing a stranger who is really the owner of the house is not.
    /// </summary>
    public const float AmbiguousThreshold = 0.30f;

    /// <summary>
    /// A new view is only worth storing if it adds something. A face nearly identical to
    /// one already held teaches nothing and would fill the roster with the same moment.
    /// </summary>
    private const float NoveltyCeiling = 0.85f;

    /// <summary>Views kept per person, oldest dropped first.</summary>
    private const int MaximumFacesPerPerson = 8;

    private readonly object _lock = new();
    private readonly string _path;
    private List<RosterPerson> _people = [];
    private int _nextId = 1;

    public FaceRoster(string path)
    {
        AutomatonDebug.LogInfo($"FaceRoster: Constructor entry - path='{path}'");

        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();

        AutomatonDebug.LogInfo($"FaceRoster: Constructor exit - {_people.Count} person(s) known");
    }

    /// <summary>Everyone known, for the settings screen and for naming.</summary>
    public IReadOnlyList<RosterPerson> People
    {
        get
        {
            lock (_lock)
            {
                return [.. _people];
            }
        }
    }

    /// <summary>
    /// Finds who this face belongs to, adding them if they are new.
    ///
    /// Returns the person and how confident the match was. A face that matches nobody
    /// becomes a new person with a fresh id, which is what lets the room watch say
    /// "someone new" without anybody having to teach it anything first.
    /// </summary>
    public (RosterPerson? Person, float Similarity) Identify(float[] embedding)
    {
        if (embedding == null || embedding.Length == 0)
        {
            throw new ArgumentException("There is no embedding to identify.", nameof(embedding));
        }

        lock (_lock)
        {
            RosterPerson? best = null;
            var bestSimilarity = 0f;

            foreach (var person in _people)
            {
                // Best of that person's stored views, not the average: a face matching any
                // one remembered angle is that person, and averaging would let a poor view
                // drag a good match under the threshold.
                foreach (var known in person.Faces)
                {
                    var similarity = FaceRecognition.Similarity(embedding, known);
                    if (similarity > bestSimilarity)
                    {
                        bestSimilarity = similarity;
                        best = person;
                    }
                }
            }

            if (best != null && bestSimilarity >= MatchThreshold)
            {
                best.LastSeenUtc = DateTime.UtcNow;
                Remember(best, embedding, bestSimilarity);
                Save();

                AutomatonDebug.LogInfo(
                    $"FaceRoster.Identify: matched {best.Label} at {bestSimilarity:F3}");
                return (best, bestSimilarity);
            }

            if (best != null && bestSimilarity >= AmbiguousThreshold)
            {
                // Close to somebody known, but not close enough to claim it. Neither
                // recognised nor a stranger - the caller reports a face it could not
                // identify, and the roster stays clean.
                AutomatonDebug.LogInfo(
                    $"FaceRoster.Identify: {bestSimilarity:F3} against {best.Label} is in the ambiguous band, " +
                    "reporting an unidentified face rather than inventing a person");
                return (null, bestSimilarity);
            }

            var created = new RosterPerson
            {
                Id = $"p{_nextId++}",
                Faces = [embedding]
            };
            _people.Add(created);
            Save();

            AutomatonDebug.LogInfo(
                $"FaceRoster.Identify: nobody matched (best {bestSimilarity:F3}), added {created.Id}");
            return (created, bestSimilarity);
        }
    }

    /// <summary>
    /// Gives a known person a name. Returns false when the id is not one we hold.
    /// </summary>
    public bool Name(string id, string name)
    {
        AutomatonDebug.LogInfo($"FaceRoster.Name: Entry - id='{id}', name='{name}'");

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            AutomatonDebug.LogWarning("FaceRoster.Name: Exit - id or name is empty");
            return false;
        }

        lock (_lock)
        {
            var person = _people.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));

            if (person == null)
            {
                AutomatonDebug.LogWarning($"FaceRoster.Name: Exit - '{id}' is not on the roster");
                return false;
            }

            person.Name = name.Trim();
            Save();

            AutomatonDebug.LogInfo($"FaceRoster.Name: Exit - {person.Id} is now '{person.Name}'");
            return true;
        }
    }

    /// <summary>Removes everyone. The one control that must always be within reach.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            AutomatonDebug.LogInfo($"FaceRoster.Clear: forgetting {_people.Count} person(s)");
            _people = [];
            _nextId = 1;
            Save();
        }
    }

    /// <summary>
    /// Keeps a new view of a face already known, when it adds something.
    ///
    /// Called with the lock held.
    /// </summary>
    private void Remember(RosterPerson person, float[] embedding, float similarity)
    {
        if (similarity >= NoveltyCeiling)
        {
            // Near enough to a view already held that it teaches nothing.
            return;
        }

        person.Faces.Add(embedding);
        if (person.Faces.Count > MaximumFacesPerPerson)
        {
            // The oldest goes. Keeping the newest views means the roster follows a
            // haircut or a new pair of glasses instead of being anchored to the first
            // day it ever saw someone.
            person.Faces.RemoveAt(0);
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                AutomatonDebug.LogInfo($"FaceRoster.Load: no roster at {_path}, starting empty");
                return;
            }

            var json = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            _people = JsonSerializer.Deserialize<List<RosterPerson>>(json) ?? [];

            // Ids are "p<number>". Continue past the highest rather than reusing one,
            // because an id that changes meaning is worse than a gap in the sequence.
            foreach (var person in _people)
            {
                if (person.Id.Length > 1 &&
                    int.TryParse(person.Id.AsSpan(1), out var number) &&
                    number >= _nextId)
                {
                    _nextId = number + 1;
                }
            }
        }
        catch (Exception ex)
        {
            // A corrupt roster is forgotten rather than fatal. Faces are re-learned in a
            // day; a client that will not start is a problem straight away.
            AutomatonDebug.LogError($"FaceRoster.Load: {ex.GetType().Name}: {ex.Message}. Starting empty.");
            _people = [];
        }
    }

    /// <summary>Called with the lock held.</summary>
    private void Save()
    {
        try
        {
            var folder = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            // Written beside the real file and moved into place, as the settings are, so a
            // process that dies mid-write leaves the previous roster intact.
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_people));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FaceRoster.Save: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
