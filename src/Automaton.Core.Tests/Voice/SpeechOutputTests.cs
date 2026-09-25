using System.Text.Json.Nodes;
using Automaton.Core.Voice;
using Xunit;

namespace Automaton.Core.Tests.Voice;

/// <summary>Phase 5 (LIVEVOICE.md §2.5, §2.6, §4): the sentence chunker, heard-text tracking, and Kokoro.</summary>
public sealed class SpeechOutputTests
{
    /// <summary>Feeds <paramref name="reply"/> as the model would, a few characters at a time.</summary>
    private static List<string> Stream(string reply, int step = 3, SentenceChunker? chunker = null)
    {
        chunker ??= new SentenceChunker();
        var pieces = new List<string>();
        for (var i = 0; i < reply.Length; i += step)
        {
            pieces.AddRange(chunker.Add(reply.Substring(i, Math.Min(step, reply.Length - i))));
        }

        pieces.AddRange(chunker.Flush());
        return pieces;
    }

    [Fact]
    public void Sentences_AreCutAsTheyComplete()
    {
        var chunker = new SentenceChunker();

        Assert.Empty(chunker.Add("The music server is running"));
        Assert.Equal(new[] { "The music server is running." }, chunker.Add(". It has twelve"));
        Assert.Equal(new[] { "It has twelve songs." }, chunker.Add(" songs. "));
        Assert.Empty(chunker.Flush());
    }

    [Fact]
    public void TheFirstPiece_IsCutEarly_AtAClause()
    {
        var pieces = Stream("Sure, I checked the server just now, and everything is running as expected on the second card.");

        Assert.Equal("Sure, I checked the server just now,", pieces[0]);
        Assert.Equal("and everything is running as expected on the second card.", pieces[1]);
    }

    [Fact]
    public void LaterPieces_WaitForALongerClause()
    {
        var pieces = Stream("Done. Then I looked at the library, which has twelve songs, and the newest one is a synthwave track.");

        Assert.Equal(new[] { "Done.", "Then I looked at the library, which has twelve songs, and the newest one is a synthwave track." }, pieces);
    }

    [Theory]
    [InlineData("Use flac, e.g. for quality. Then stop.", new[] { "Use flac, e.g. for quality.", "Then stop." })]
    [InlineData("It took 3.5 seconds. Fine.", new[] { "It took 3.5 seconds.", "Fine." })]
    [InlineData("Ask Dr. Smith about it. Now.", new[] { "Ask Dr. Smith about it.", "Now." })]
    [InlineData("Really? Yes!", new[] { "Really?", "Yes!" })]
    public void Abbreviations_AndNumbers_DoNotEndASentence(string reply, string[] expected)
    {
        Assert.Equal(expected, Stream(reply));
    }

    [Fact]
    public void ThinkBlocks_AreNotSpoken_EvenSplitAcrossDeltas()
    {
        var pieces = Stream("<think>The user wants rain music. I should check.</think>Making it now. It takes a minute.", step: 2);

        Assert.Equal(new[] { "Making it now.", "It takes a minute." }, pieces);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public void AReplyThatOpensWithThinking_IsSpoken_AtAnyDeltaSize(int step)
    {
        var pieces = Stream("<think>The user asked about the server.</think>Sure, the music server is running on the second card. Your library has twelve songs.", step);

        Assert.Equal(new[] { "Sure, the music server is running on the second card.", "Your library has twelve songs." }, pieces);
    }

    [Fact]
    public void CodeBlocks_AreAnnouncedOnce_NotRead()
    {
        var reply = "Here is the fix.\n\n```csharp\nvar x = 1;\nConsole.WriteLine(x);\n```\n\nAnd another:\n```\nls -la\n```\nThat's all.";

        var pieces = Stream(reply, step: 4);

        Assert.Equal(1, pieces.Count(p => p.Contains(SentenceChunker.CodeNotice)));
        Assert.DoesNotContain(pieces, p => p.Contains("Console") || p.Contains("ls -la") || p.Contains("csharp"));
        Assert.Equal("That's all.", pieces[^1]);
    }

    [Fact]
    public void Markdown_IsSpokenAsText()
    {
        Assert.Equal("Songs Night Drive and Rain Day are ready.", SentenceChunker.Clean("## Songs\n- **Night Drive** and *Rain Day* are `ready`."));
        Assert.Equal("See the docs or a link now.", SentenceChunker.Clean("See [the docs](https://x.y/z) or https://example.com/a?b=c now."));
    }

    [Fact]
    public void AListIsSpokenItemByItem()
    {
        var pieces = Stream("Three things:\n\n1. Start the server.\n2. Make a song.\n3. Play it.");

        Assert.Equal(new[] { "Three things:", "Start the server.", "Make a song.", "Play it." }, pieces);
    }

    [Fact]
    public void ARunOn_IsCutAtTheWordLimit()
    {
        var words = string.Join(' ', Enumerable.Range(1, 70).Select(i => $"word{i}"));

        var pieces = Stream(words, chunker: new SentenceChunker { MaxWords = 30 });

        Assert.Equal(3, pieces.Count);
        Assert.Equal(30, pieces[0].Split(' ').Length);
        Assert.Equal(30, pieces[1].Split(' ').Length);
        Assert.Equal(10, pieces[2].Split(' ').Length);
    }

    [Fact]
    public void Heard_IsWhatHadPlayed_WordByWord()
    {
        var tracker = new SpokenTextTracker();
        tracker.Add("The server is up.", [new("The", 0.0, 0.1), new("server", 0.1, 0.5), new("is", 0.5, 0.6), new("up.", 0.6, 0.9)], startSample: 0, samples: 48000, sampleRate: 48000);
        tracker.Add("Making the song now.", [new("Making", 0.0, 0.3), new("the", 0.3, 0.4), new("song", 0.4, 0.7), new("now.", 0.7, 1.0)], startSample: 48000, samples: 48000, sampleRate: 48000);

        Assert.Equal(string.Empty, tracker.HeardBy(0));
        Assert.Equal("The server", tracker.HeardBy(48000 * 3 / 10));
        Assert.Equal("The server is up.", tracker.HeardBy(48000));
        Assert.Equal("The server is up. Making the", tracker.HeardBy(48000 + 48000 * 35 / 100));
        Assert.Equal("The server is up. Making the song now.", tracker.HeardBy(10 * 48000));
        Assert.Equal("The server is up. Making the song now.", tracker.AllText);
    }

    [Fact]
    public void Heard_AttachesPunctuationToTheWordBeforeIt()
    {
        // Kokoro times "," as a word of its own; a plain join said "Sure , the next".
        var tracker = new SpokenTextTracker();
        tracker.Add("Sure, the next one.", [new("Sure", 0.0, 0.3), new(",", 0.3, 0.35), new("the", 0.4, 0.5), new("next", 0.5, 0.8), new("one", 0.8, 1.0), new(".", 1.0, 1.05)], 0, 48000 * 2, 48000);

        Assert.Equal("Sure, the next", tracker.HeardBy(48000 * 7 / 10));
    }

    [Fact]
    public void Heard_WithoutTimings_CountsAPieceOnceHalfPlayed()
    {
        var tracker = new SpokenTextTracker();
        tracker.Add("One.", [], 0, 1000, 1000);

        Assert.Equal(string.Empty, tracker.HeardBy(400));
        Assert.Equal("One.", tracker.HeardBy(500));
    }

    [Fact]
    public void KokoroResponse_IsDecoded()
    {
        short[] pcm = [0, 16384, -16384];
        var bytes = pcm.SelectMany(v => BitConverter.GetBytes(v)).ToArray();
        var body = new JsonObject
        {
            ["audio"] = Convert.ToBase64String(bytes),
            ["audio_format"] = "pcm",
            ["timestamps"] = new JsonArray(
                new JsonObject { ["word"] = "The", ["start_time"] = -0.0035, ["end_time"] = 0.07 },
                new JsonObject { ["word"] = "music", ["start_time"] = 0.07, ["end_time"] = 0.47 })
        };

        var audio = KokoroTextToSpeech.Parse(body);

        Assert.Equal(24000, audio.SampleRate);
        Assert.Equal(new[] { 0f, 0.5f, -0.5f }, audio.Samples);
        Assert.Equal(new WordTiming("The", 0, 0.07), audio.Words[0]);
        Assert.Equal("music", audio.Words[1].Word);
    }

    [Fact]
    public void TheKokoroPlan_UsesItsVenv_OnTheChosenCard()
    {
        using var folder = new Music.TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, ".venv", "Scripts"));
        File.WriteAllText(Path.Combine(folder.Path, ".venv", "Scripts", "python.exe"), "");
        Directory.CreateDirectory(Path.Combine(folder.Path, "api", "src"));
        File.WriteAllText(Path.Combine(folder.Path, "api", "src", "main.py"), "");
        var config = new LiveVoiceConfig { TtsFolder = folder.Path };

        var gpu = TextToSpeechServer.Plan(config, "cuda:0", out _)!;
        var cpu = TextToSpeechServer.Plan(config, "cpu", out _)!;

        Assert.Equal(new[] { "-m", "uvicorn", "api.src.main:app", "--host", "127.0.0.1", "--port", "8085" }, gpu.Arguments);
        Assert.Equal("0", gpu.Environment["CUDA_VISIBLE_DEVICES"]);
        Assert.Equal("true", gpu.Environment["USE_GPU"]);
        Assert.Equal("false", cpu.Environment["USE_GPU"]);
        Assert.False(cpu.Environment.ContainsKey("CUDA_VISIBLE_DEVICES"));
        Assert.Contains(Path.Combine(folder.Path, "api"), gpu.Environment["PYTHONPATH"]);
    }

    [Fact]
    public void TheKokoroPlan_SaysWhatIsMissing()
    {
        Assert.Null(TextToSpeechServer.Plan(new LiveVoiceConfig { TtsFolder = @"C:\nowhere\kokoro" }, "cpu", out var problem));
        Assert.Contains(".venv", problem);
    }
}
