using System.Text;
using System.Text.RegularExpressions;

namespace Automaton.Core.Voice;

/// <summary>
/// Cuts a reply that is still streaming into pieces worth speaking (LIVEVOICE.md §2.6), so speech
/// can start on the first sentence while the model writes the rest:
/// <list type="bullet">
/// <item>at the end of a sentence, but not after an abbreviation ("e.g.", "Dr.") or inside a number ("3.5");</item>
/// <item>the first piece early - at a comma or clause break once about 6 words are waiting - so the
/// first sound comes fast; later pieces at a clause break once 12 or more words wait;</item>
/// <item>at any space once 30 words wait, so a run-on sentence still flows.</item>
/// </list>
/// What is not spoken: think blocks (<c>&lt;think&gt;…&lt;/think&gt;</c>), code blocks (said once as
/// "I've put the code in the chat."), URLs ("a link"), and markdown markup. Pure, and fed deltas
/// of any size, including tags split across deltas.
/// </summary>
public sealed partial class SentenceChunker
{
    public const string CodeNotice = "I've put the code in the chat.";

    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "e.g", "i.e", "etc", "vs", "mr", "mrs", "ms", "dr", "st", "no", "fig", "approx", "inc", "ltd", "jr", "sr", "u.s", "u.k", "a.m", "p.m"
    };

    private readonly StringBuilder _raw = new();
    private readonly StringBuilder _speakable = new();
    private bool _inThink;
    private bool _inCode;
    private bool _codeAnnounced;
    private bool _firstPieceSent;

    public int FirstPieceWords { get; init; } = 6;
    public int ClauseWords { get; init; } = 12;
    public int MaxWords { get; init; } = 30;

    /// <summary>Adds streamed text; returns the pieces now ready to speak (often none).</summary>
    public IReadOnlyList<string> Add(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return [];
        }

        _raw.Append(delta);
        ConsumeRaw(final: false);
        return Cut(final: false);
    }

    /// <summary>The reply is finished: returns whatever is left.</summary>
    public IReadOnlyList<string> Flush()
    {
        ConsumeRaw(final: true);
        return Cut(final: true);
    }

    /// <summary>Starts over for the next reply (after a barge-in, for example).</summary>
    public void Reset()
    {
        _raw.Clear();
        _speakable.Clear();
        _inThink = false;
        _inCode = false;
        _codeAnnounced = false;
        _firstPieceSent = false;
    }

    /// <summary>
    /// Moves raw text into the speakable buffer, dropping think blocks and code. Holds back anything
    /// that might be the start of a tag or fence split across deltas.
    /// </summary>
    private void ConsumeRaw(bool final)
    {
        while (_raw.Length > 0)
        {
            var text = _raw.ToString();
            if (_inThink)
            {
                var end = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    // Keep only a tail that could be the start of "</think>".
                    Keep(text, final ? 0 : Math.Min(text.Length, "</think>".Length - 1));
                    return;
                }

                _inThink = false;
                _raw.Remove(0, end + "</think>".Length);
                continue;
            }

            if (_inCode)
            {
                var end = text.IndexOf("```", StringComparison.Ordinal);
                if (end < 0)
                {
                    Keep(text, final ? 0 : 2);
                    return;
                }

                _inCode = false;
                _raw.Remove(0, end + 3);

                // The rest of the fence line (a language name, perhaps) is not spoken either.
                var newline = _raw.ToString().IndexOf('\n');
                if (newline >= 0)
                {
                    _raw.Remove(0, newline + 1);
                }

                continue;
            }

            var think = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            var fence = text.IndexOf("```", StringComparison.Ordinal);
            var next = think < 0 ? fence : fence < 0 ? think : Math.Min(think, fence);
            if (next < 0)
            {
                // A partial "<think>" or "```" at the very end waits for the next delta.
                var hold = final ? 0 : PossibleOpeningAtEnd(text);
                _speakable.Append(text, 0, text.Length - hold);
                _raw.Remove(0, text.Length - hold);
                return;
            }

            _speakable.Append(text, 0, next);
            if (next == think)
            {
                _inThink = true;
                _raw.Remove(0, next + "<think>".Length);
            }
            else
            {
                _inCode = true;
                _raw.Remove(0, next + 3);
                if (!_codeAnnounced)
                {
                    _codeAnnounced = true;
                    _speakable.Append(' ').Append(CodeNotice).Append(' ');
                }
            }
        }
    }

    private void Keep(string text, int tail)
    {
        _raw.Clear();
        if (tail > 0)
        {
            _raw.Append(text, text.Length - tail, tail);
        }
    }

    private static int PossibleOpeningAtEnd(string text)
    {
        foreach (var opening in new[] { "<think>", "```" })
        {
            for (var length = Math.Min(opening.Length - 1, text.Length); length > 0; length--)
            {
                if (text.EndsWith(opening[..length], StringComparison.OrdinalIgnoreCase))
                {
                    return length;
                }
            }
        }

        return 0;
    }

    private IReadOnlyList<string> Cut(bool final)
    {
        var pieces = new List<string>();
        while (true)
        {
            var text = _speakable.ToString();
            var cut = FindCut(text, final);
            if (cut <= 0)
            {
                break;
            }

            var piece = Clean(text[..cut]);
            _speakable.Remove(0, cut);
            if (piece.Length > 0)
            {
                pieces.Add(piece);
                _firstPieceSent = true;
            }
        }

        if (final)
        {
            var rest = Clean(_speakable.ToString());
            _speakable.Clear();
            if (rest.Length > 0)
            {
                pieces.Add(rest);
                _firstPieceSent = true;
            }
        }

        return pieces;
    }

    /// <summary>Where to cut <paramref name="text"/>, or 0 to wait for more.</summary>
    private int FindCut(string text, bool final)
    {
        // A sentence end or a paragraph break, followed by whitespace we have already seen.
        for (var i = 0; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c == '\n' && text[i + 1] == '\n' && CountWords(text[..i]) > 0)
            {
                return i + 2;
            }

            if (c is '.' or '!' or '?' or ':' or ';' && char.IsWhiteSpace(text[i + 1]) && IsSentenceEnd(text, i) && CountWords(text[..i]) > 0)
            {
                return i + 1;
            }
        }

        var words = CountWords(text);
        var clauseAt = _firstPieceSent ? ClauseWords : FirstPieceWords;
        if (words >= clauseAt)
        {
            // A clause break after enough words: a comma or dash followed by a space.
            var wordCount = 0;
            for (var i = 0; i < text.Length - 1; i++)
            {
                if (char.IsWhiteSpace(text[i]) && i > 0 && !char.IsWhiteSpace(text[i - 1]))
                {
                    wordCount++;
                }

                if ((text[i] is ',' or '—' || (text[i] == '-' && i > 0 && text[i - 1] == ' ')) && char.IsWhiteSpace(text[i + 1]) && wordCount + 1 >= clauseAt)
                {
                    return i + 1;
                }
            }
        }

        if (words >= MaxWords)
        {
            // A run-on: cut after the MaxWords-th word.
            var seen = 0;
            for (var i = 1; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]) && !char.IsWhiteSpace(text[i - 1]) && ++seen == MaxWords)
                {
                    return i;
                }
            }
        }

        return 0;
    }

    private static bool IsSentenceEnd(string text, int index)
    {
        if (text[index] != '.')
        {
            return true;
        }

        // "3.5" never reaches here (no whitespace after the dot); "e.g. " and "Dr. " do.
        var start = index;
        while (start > 0 && (char.IsLetter(text[start - 1]) || text[start - 1] == '.'))
        {
            start--;
        }

        var word = text[start..index];
        if (Abbreviations.Contains(word))
        {
            return false;
        }

        // "1. " at the start of a line is a list marker, not a one-word sentence.
        var digits = index;
        while (digits > 0 && char.IsDigit(text[digits - 1]))
        {
            digits--;
        }

        if (digits < index && (digits == 0 || text[digits - 1] == '\n' || (text[digits - 1] == ' ' && LineIsBlankBefore(text, digits - 1))))
        {
            return false;
        }

        // A single capital letter and a dot is an initial ("J. Smith").
        return !(word.Length == 1 && char.IsUpper(word[0]));
    }

    /// <summary>Whether everything on the line before <paramref name="index"/> is whitespace (an indented list).</summary>
    private static bool LineIsBlankBefore(string text, int index)
    {
        for (var i = index; i >= 0; i--)
        {
            if (text[i] == '\n')
            {
                return true;
            }

            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetterOrDigit));

    /// <summary>What a person would say for this markdown.</summary>
    internal static string Clean(string text)
    {
        var s = text;
        s = MarkdownLink().Replace(s, "$1");
        s = Url().Replace(s, "a link");
        s = InlineCode().Replace(s, "$1");
        s = Heading().Replace(s, string.Empty);
        s = ListMarker().Replace(s, string.Empty);
        s = s.Replace("**", string.Empty).Replace("__", string.Empty);
        s = Emphasis().Replace(s, "$1");
        s = s.Replace("|", ", ").Replace("#", string.Empty);
        s = Whitespace().Replace(s, " ").Trim();
        return s;
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex Url();

    [GeneratedRegex(@"`([^`]*)`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"(?m)^\s{0,3}#{1,6}\s*")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?m)^\s*(?:[-*+]|\d+[.)])\s+")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"(?<![\w*])[*_]([^*_\n]+)[*_](?![\w*])")]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>A word and when it is spoken, in seconds from the start of its piece of audio.</summary>
public sealed record WordTiming(string Word, double Start, double End);

/// <summary>
/// Which words have actually been heard (LIVEVOICE.md §4): every piece of speech is recorded with
/// where it starts in the playback stream and its word timings, and the playback position then says
/// how far the listener got - what an interrupted reply is cut back to.
/// </summary>
public sealed class SpokenTextTracker
{
    private readonly object _gate = new();
    private readonly List<(long StartSample, int SampleRate, string Text, IReadOnlyList<WordTiming> Words, long Samples)> _pieces = new();

    /// <summary>
    /// Records a piece queued to play from <paramref name="startSample"/> (in the playback stream's
    /// samples at <paramref name="sampleRate"/>), lasting <paramref name="samples"/> samples.
    /// </summary>
    public void Add(string text, IReadOnlyList<WordTiming> words, long startSample, long samples, int sampleRate)
    {
        lock (_gate)
        {
            _pieces.Add((startSample, sampleRate, text ?? string.Empty, words ?? [], samples));
        }
    }

    /// <summary>
    /// The text heard by <paramref name="playedSample"/>: every earlier piece in full, and the words
    /// of the current piece that had started. Without timings a piece counts as heard once half played.
    /// </summary>
    public string HeardBy(long playedSample)
    {
        lock (_gate)
        {
            var heard = new List<string>();
            foreach (var piece in _pieces)
            {
                if (playedSample >= piece.StartSample + piece.Samples)
                {
                    heard.Add(piece.Text);
                    continue;
                }

                if (playedSample <= piece.StartSample)
                {
                    break;
                }

                var seconds = (playedSample - piece.StartSample) / (double)piece.SampleRate;
                if (piece.Words.Count > 0)
                {
                    var words = piece.Words.Where(w => w.Start < seconds).Select(w => w.Word).ToList();
                    if (words.Count > 0)
                    {
                        heard.Add(string.Join(' ', words));
                    }
                }
                else if (playedSample - piece.StartSample >= piece.Samples / 2)
                {
                    heard.Add(piece.Text);
                }

                break;
            }

            return JoinWords(heard);
        }
    }

    /// <summary>
    /// Joins words, attaching punctuation to the word before it: Kokoro times "," and "." as
    /// words of their own, and a plain join gave "Sure , the next" in the phase 6 test.
    /// </summary>
    private static string JoinWords(IEnumerable<string> words)
    {
        var text = new System.Text.StringBuilder();
        foreach (var word in words.SelectMany(w => w.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
        {
            var punctuation = !word.Any(char.IsLetterOrDigit);
            if (text.Length > 0 && !punctuation)
            {
                text.Append(' ');
            }

            text.Append(word);
        }

        return text.ToString();
    }

    /// <summary>Everything that was queued, heard or not.</summary>
    public string AllText
    {
        get
        {
            lock (_gate)
            {
                return string.Join(' ', _pieces.Select(p => p.Text)).Trim();
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pieces.Clear();
        }
    }
}
