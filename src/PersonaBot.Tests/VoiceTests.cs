using System.Formats.Tar;
using System.Globalization;
using ICSharpCode.SharpZipLib.BZip2;
using PersonaBot;
using PersonaBot.Voice;
using Xunit;

/// <summary>
/// The voice: what a bot's text becomes before Kokoro says it (every word must reach it as phonemes, or it's
/// silently skipped), when listening stops, the voices offered, and unpacking the downloaded models.
/// </summary>
public sealed class VoiceTests
{
    // A tiny lexicon in Kokoro's style (word → phonemes), enough for the sentences below.
    private static readonly Dictionary<string, string> Lexicon = new()
    {
        ["click"] = "klˈɪk", ["the"] = "ðə", ["blue"] = "blˈuː", ["buy"] = "bˈI", ["button"] = "bˈʌtn", ["option"] = "ˈɒpʃᵊn",
        ["task"] = "tˈɑːsk", ["email"] = "ˈiːmAl", ["box"] = "bˈɒks", ["try"] = "tɹˈI", ["stop"] = "stˈɒp", ["use"] = "jˈuːz",
        ["want"] = "wˈɒnt", ["deep"] = "dˈiːp", ["seek"] = "sˈiːk", ["persona"] = "pəsˈQnə", ["bot"] = "bˈɒt", ["q"] = "kjˈuː",
        ["emu"] = "ˈiːmjuː", ["g"] = "ʤˈiː", ["p"] = "pˈiː", ["u"] = "jˈuː", ["v"] = "vˈiː", ["m"] = "ˈɛm", ["load"] = "lˈQd",
        ["help"] = "hˈɛlp", ["kind"] = "kˈInd", ["happy"] = "hˈapi", ["do"] = "dˈuː", ["it"] = "ɪt", ["ok"] = "ˌQkˈA",
        ["hello"] = "həlˈQ", ["there"] = "ðˈɛː", ["one"] = "wˈʌn", ["two"] = "tˈuː", ["a"] = "A", ["i"] = "ˈI", ["phone"] = "fˈQn"
    };

    private static Phonemizer Phonemes() => new(Lexicon, string.Concat(Lexicon.Values) + ",.!?;: ɪzdts");

    private static SpeechText Text() => new(Lexicon.ContainsKey);

    [Theory]
    [InlineData("**Click** the `Buy` button", "Click the Buy button")]
    [InlineData("See https://www.apple.com/uk/shop/buy-iphone now", "See apple dot com now")]
    [InlineData("It costs £1,099.00 today", "It costs one thousand and ninety nine pounds today")]
    [InlineData("Just £29.99!", "Just twenty nine pounds ninety nine!")]
    [InlineData("About $5", "About five dollars")]
    [InlineData("15% off", "fifteen percent off")]
    [InlineData("At 10:30am", "At ten thirty A M")]
    [InlineData("At 9:05", "At nine oh five")]
    [InlineData("On the 21st", "On the twenty first")]
    [InlineData("In 2026", "In twenty twenty six")]
    [InlineData("In 2005", "In two thousand and five")]
    [InlineData("It's 3.5 GB", "It's three point five G B")]
    [InlineData("The AI uses a GPU", "The A I uses a G P U")]
    [InlineData("Two VMs", "Two V M's")]
    [InlineData("PersonaBot and DeepSeek", "Persona Bot and Deep Seek")]
    [InlineData("Call 07700 900123", "Call zero seven seven zero zero nine zero zero one two three")]
    [InlineData("Call 07700 900123 today", "Call zero seven seven zero zero nine zero zero one two three, today")]
    [InlineData("See www.apple.com, then pay", "See apple dot com, then pay")]
    [InlineData("help@personabot.uk", "help at personabot dot uk")]
    [InlineData("Done 🎉 ✅", "Done")]
    [InlineData("x86", "x eighty six")]
    [InlineData("OK, it's DONE", "OK, it's DONE")]
    public void TextBecomesWordsKokoroCanSay(string written, string said) =>
        // Each line ends as a sentence, so a line without its own full stop gets one.
        Assert.Equal(".!?".Contains(said[^1]) ? said : said + ".", Text().Prepare(written));

    [Fact]
    public void ListsAndHeadingsBecomeSentences()
    {
        var said = Text().Prepare("## Steps\n- Click Buy\n- Try it\n\n1. Stop");
        Assert.Equal("Steps. Click Buy. Try it. Stop.", said);
    }

    [Fact]
    public void NothingSayableIsEmpty()
    {
        Assert.Equal("", Text().Prepare("🎉 ✅ ***"));
        Assert.Equal("", Text().Prepare("   "));
        Assert.Equal("", Text().Prepare(null));
    }

    [Theory]
    [InlineData(0, "zero")]
    [InlineData(13, "thirteen")]
    [InlineData(40, "forty")]
    [InlineData(105, "one hundred and five")]
    [InlineData(1_099, "one thousand and ninety nine")]
    [InlineData(21_500, "twenty one thousand five hundred")]
    [InlineData(3_000_000, "three million")]
    [InlineData(-7, "minus seven")]
    public void NumbersAreBritishEnglish(long n, string words) => Assert.Equal(words, SpeechText.Number(n));

    [Theory]
    [InlineData(1, "first")]
    [InlineData(2, "second")]
    [InlineData(12, "twelfth")]
    [InlineData(20, "twentieth")]
    [InlineData(23, "twenty third")]
    [InlineData(100, "one hundredth")]
    public void Ordinals(long n, string words) => Assert.Equal(words, SpeechText.Ordinal(n));

    [Theory]
    [InlineData(1996, "nineteen ninety six")]
    [InlineData(1900, "nineteen hundred")]
    [InlineData(2000, "two thousand")]
    [InlineData(2010, "twenty ten")]
    [InlineData(1805, "eighteen oh five")]
    public void Years(int year, string words) => Assert.Equal(words, SpeechText.Year(year));

    [Fact]
    public void KnownWordsUseTheLexicon() => Assert.Equal("klˈɪk", Phonemes().Word("Click"));

    [Theory]
    [InlineData("options", "ˈɒpʃᵊnz")]
    [InlineData("tasks", "tˈɑːsks")]
    [InlineData("emails", "ˈiːmAlz")]
    [InlineData("boxes", "bˈɒksɪz")]
    [InlineData("tries", "tɹˈIz")]
    [InlineData("stopped", "stˈɒpt")]
    [InlineData("loaded", "lˈQdɪd")]
    [InlineData("emailed", "ˈiːmAld")]
    [InlineData("used", "jˈuːzd")]
    [InlineData("stopping", "stˈɒpɪŋ")]
    [InlineData("using", "jˈuːzɪŋ")]
    [InlineData("helpful", "hˈɛlpfʊl")]
    [InlineData("kindly", "kˈIndli")]
    [InlineData("happily", "hˈapili")]
    [InlineData("unhappy", "ʌnhˈapi")]
    [InlineData("reload", "ɹiːlˈQd")]
    [InlineData("bot's", "bˈɒts")]
    public void MissingFormsAreBuiltFromKnownWords(string word, string phonemes) => Assert.Equal(phonemes, Phonemes().Word(word));

    [Theory]
    [InlineData("deepseek", "dˈiːp sˈiːk")]
    [InlineData("personabot", "pəsˈQnə bˈɒt")]
    [InlineData("qemu", "kjˈuː ˈiːmjuː")]
    public void JoinedUpWordsSplitIntoKnownOnes(string word, string phonemes) => Assert.Equal(phonemes, Phonemes().Word(word));

    [Fact]
    public void AbbreviationsAreSpelled()
    {
        Assert.Equal("ʤˈiː pˈiː jˈuː", Phonemes().Word("gpu"));
        Assert.False(LetterToSound.Pronounceable("ctrl"));
        Assert.False(LetterToSound.Pronounceable("npm"));
        Assert.True(LetterToSound.Pronounceable("paul"));
    }

    [Theory]
    // Names and brands the lexicon lacks are said by English letter-to-sound rules, not spelled.
    [InlineData("paul", "gb", "pˈɔːl")]
    [InlineData("tesco", "gb", "tˈɛskQ")]
    [InlineData("kate", "gb", "kˈAt")]
    [InlineData("shane", "gb", "ʃˈAn")]
    [InlineData("brexit", "gb", "bɹˈɛksɪt")]
    [InlineData("paul", "us", "pˈɔl")]
    [InlineData("parker", "gb", "pˈɑːkə")]
    [InlineData("parker", "us", "pˈɑɹkɚ")]
    public void NamesAreSaidByRule(string word, string accent, string phonemes) => Assert.Equal(phonemes, LetterToSound.Phonemes(word, accent));

    [Fact]
    public void ANameMissingFromTheLexiconIsSaidNotSpelled() => Assert.Equal("pˈɔːl", Phonemes().Word("Paul"));

    [Theory]
    [InlineData("s", "pˈɒp", "s")]
    [InlineData("s", "bˈɒks", "ɪz")]
    [InlineData("s", "dˈɔːɡ", "z")]
    [InlineData("ed", "wˈɒnt", "ɪd")]
    [InlineData("ed", "stˈɒp", "t")]
    [InlineData("ed", "plˈA", "d")]
    public void EndingsSoundRight(string ending, string stem, string sound) =>
        Assert.Equal(sound, ending == "s" ? Phonemizer.PluralSound(stem) : Phonemizer.PastSound(stem));

    [Fact]
    public void ChunksAreWholeSentencesStartingShort()
    {
        var chunks = Phonemes().Chunks("Hello there. Click the blue Buy button, then the button. Try it! Stop. One. Two.");
        // The first chunk ends at the first pause, so speech starts quickly; a long sentence is a chunk of its own;
        // short ones are gathered until there are enough words.
        Assert.Equal("həlˈQ ðˈɛː.", chunks[0]);
        Assert.StartsWith("klˈɪk ðə blˈuː bˈI bˈʌtn, ", chunks[1]);
        Assert.EndsWith("bˈʌtn.", chunks[1]);
        Assert.Equal("tɹˈI ɪt! stˈɒp. wˈʌn. tˈuː.", chunks[2]);
        Assert.Equal(3, chunks.Count);
        Assert.Empty(Phonemes().Chunks(""));
        Assert.Empty(Phonemes().Chunks("... , !"));
    }

    [Fact]
    public void LongSentencesAreSplit()
    {
        var words = string.Join(" ", Enumerable.Repeat("click", 60));
        var chunks = Phonemes().Chunks("Hello. " + words + ".");
        Assert.True(chunks.Count >= 3, $"{chunks.Count} chunks");
        Assert.All(chunks.Skip(1), c => Assert.True(c.Split(' ').Length <= 24, c));
    }

    [Fact]
    public void ListeningStopsAfterAPauseInSpeech()
    {
        var end = new Endpointer(silenceSeconds: 1.0f, maxSeconds: 30);
        Feed(end, 0.002f, 1.0f);
        Assert.False(end.HeardSpeech);
        Feed(end, 0.2f, 1.5f);
        Assert.True(end.HeardSpeech);
        Assert.False(end.Done);
        Feed(end, 0.002f, 0.5f);
        Assert.False(end.Done);
        Feed(end, 0.002f, 0.6f);
        Assert.True(end.Done);
        Assert.Equal("pause", end.Reason);
    }

    [Fact]
    public void ListeningGivesUpWhenNobodySpeaks()
    {
        var end = new Endpointer(1.0f, 30, noSpeechSeconds: 3);
        Feed(end, 0.003f, 3.1f);
        Assert.True(end.Done);
        Assert.False(end.HeardSpeech);
        Assert.Equal("no speech", end.Reason);
    }

    [Fact]
    public void AClickIsNotSpeech()
    {
        var end = new Endpointer(1.0f, 30, noSpeechSeconds: 5);
        Feed(end, 0.002f, 1f);
        Feed(end, 0.3f, 0.06f);
        Feed(end, 0.002f, 2f);
        Assert.False(end.HeardSpeech);
        Assert.False(end.Done);
    }

    [Fact]
    public void ListeningStopsAtTheLimit()
    {
        var end = new Endpointer(1.0f, maxSeconds: 4);
        Feed(end, 0.2f, 4.1f);
        Assert.True(end.Done);
        Assert.Equal("time", end.Reason);
    }

    private sealed class QuietSpeech : ISpeechDetector
    {
        public int Frames;
        public void Reset() => Frames = 0;
        public bool IsSpeech(float[] frame)
        {
            Assert.Equal(512, frame.Length);
            Frames++;
            return frame.Contains(0.005f);
        }
    }

    [Fact]
    public void LiveKeepsSoftSpeechAcrossIdleTimeoutsAndTrimsTheWait()
    {
        var detector = new QuietSpeech();
        var end = new Endpointer(1.3f, 45, detector: detector);
        var samples = new List<float>();
        var audio = new float[19 * 16000];
        // Loud background, then a quiet word just as the second idle window ends.
        Array.Fill(audio, 0.1f);
        Array.Fill(audio, 0.005f, 15500 * 16, 8000);
        foreach (var block in audio.Chunk(480))
        {
            samples.AddRange(block);
            end.Add(block, 16000);
            end.ContinueIfIdle(samples, 16000);
            if (end.Done) break;
        }
        Assert.Equal("pause", end.Reason);
        Assert.Equal(expected: 8000, actual: end.SpeechSamples(samples, 16000).Count(s => s == 0.005f));
        Assert.InRange(end.SpeechSamples(samples, 16000).Length, 19000, 22500);
        Assert.InRange(detector.Frames, 540, 545);
    }

    [Fact]
    public void LoudnessFallbackKeepsTheFirstWordAfterAWait()
    {
        var end = new Endpointer(1, 30);
        var audio = new float[5 * 16000];
        Array.Fill(audio, 0.2f, 3 * 16000, 8000);
        foreach (var block in audio.Chunk(480)) end.Add(block, 16000);
        var clip = end.SpeechSamples(audio.ToList(), 16000);
        Assert.Equal(8000, clip.Count(s => s > 0));
        Assert.InRange(clip.Length, 20000, 22000);
    }

    private static void Feed(Endpointer end, float loudness, float seconds)
    {
        const int rate = 16000;
        var frame = new float[480];
        for (var i = 0; i < frame.Length; i++) frame[i] = (i % 2 == 0 ? 1 : -1) * loudness;
        for (var t = 0f; t < seconds; t += frame.Length / (float)rate) end.Add(frame, rate);
    }

    [Fact]
    public void TheVoicesAreDistinctKokoroSpeakers()
    {
        Assert.Equal(VoiceCatalog.All.Count, VoiceCatalog.All.Select(v => v.Id).Distinct().Count());
        Assert.Equal(VoiceCatalog.All.Count, VoiceCatalog.All.Select(v => v.Speaker).Distinct().Count());
        // Kokoro v1.0's ids (its speaker2id table): Emma 21, George 26, Heart 3, Michael 16.
        Assert.Equal(21, VoiceCatalog.Find("bf_emma").Speaker);
        Assert.Equal(26, VoiceCatalog.Find("bm_george").Speaker);
        Assert.Equal(3, VoiceCatalog.Find("af_heart").Speaker);
        Assert.Equal(16, VoiceCatalog.Find("am_michael").Speaker);
        Assert.All(VoiceCatalog.All, v => Assert.Equal(v.Accent == "gb" ? 'b' : 'a', v.Id[0]));
        Assert.Equal("Emma · British woman", VoiceCatalog.Find("bf_emma").Label);
    }

    [Fact]
    public void TheDefaultVoiceFollowsTheRegion()
    {
        Assert.Equal("gb", VoiceCatalog.Default(CultureInfo.GetCultureInfo("en-GB")).Accent);
        Assert.Equal("us", VoiceCatalog.Default(CultureInfo.GetCultureInfo("en-US")).Accent);
        Assert.Equal("gb", VoiceCatalog.Default(CultureInfo.GetCultureInfo("fr-FR")).Accent);
        Assert.Equal(VoiceCatalog.Find("bm_lewis"), VoiceCatalog.Find("BM_LEWIS"));
    }

    [Fact]
    public void SettingsWithoutVoiceGetTheDefaults()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<PersonaBot.Settings>("{}")!;
        Assert.NotNull(settings.Voice);
        Assert.True(settings.Voice.SpeakGuide);
        Assert.False(settings.Voice.ReadReplies);
        Assert.Equal(1.0, settings.Voice.Speed);
    }

    [Fact]
    public void UnpackingKeepsOnlyTheModelsTopLevelFiles()
    {
        var archive = new MemoryStream();
        using (var bzip = new BZip2OutputStream(archive) { IsStreamOwner = false })
        using (var tar = new TarWriter(bzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)) };
                tar.WriteEntry(entry);
            }
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "model/"));
            Add("model/tokens.txt", "a 1");
            Add("model/model.onnx", "weights");
            Add("model/lexicon-zh.txt", "not kept");
            Add("model/test_wavs/tokens.txt", "nested, not kept");
            Add("./model/voices.bin", "voices");
        }
        archive.Position = 0;
        var folder = Path.Combine(Path.GetTempPath(), "pb-voice-unpack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var kept = VoiceModels.Unpack(archive, folder, ["tokens.txt", "model.onnx", "voices.bin"], CancellationToken.None);
            Assert.Equal(["model.onnx", "tokens.txt", "voices.bin"], kept.Order());
            Assert.Equal("a 1", File.ReadAllText(Path.Combine(folder, "tokens.txt")));
            Assert.False(File.Exists(Path.Combine(folder, "lexicon-zh.txt")));
            Assert.Equal(3, Directory.GetFiles(folder).Length);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheModelsAreTheLicensedOnes()
    {
        Assert.Contains("kokoro-multi-lang-v1_0.tar.bz2", VoiceModels.Speech.Url);
        Assert.Contains("model.onnx", VoiceModels.Speech.Keep);
        Assert.Equal("Apache-2.0", VoiceModels.Speech.Licence);
        // Only Moonshine's English models are MIT; the rest are non-commercial.
        Assert.Contains("moonshine-base-en", VoiceModels.Hearing.Url);
        Assert.Equal("MIT", VoiceModels.Hearing.Licence);
        Assert.StartsWith("https://github.com/k2-fsa/sherpa-onnx/releases/download/", VoiceModels.Hearing.Url);
    }
}
