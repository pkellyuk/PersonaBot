using PersonaBot;
using SkiaSharp;
using Xunit;

/// <summary>xidentify on the timeline: recordings tagged frame by frame, resumably, and searched for what they show.</summary>
public sealed class RecordingTagTests
{
    [Fact]
    public void TitlesAndNotesCanBeSearchedWithoutVisualTags()
    {
        var folder = NewFolder();
        try
        {
            var recording = Video(folder, false) with { Summary = "Error when signing in" };
            var match = Assert.Single(RecordingTags.Search([recording], "ERROR"));
            Assert.True(File.Exists(recording.FramePath(Assert.Single(match.Spans).Frame)));
            Assert.Single(RecordingTags.Search([recording], "pets page"));
            Assert.Single(RecordingTags.Search([recording], "tester"));
            Assert.Empty(RecordingTags.Search([recording], "not present"));
            Assert.False(File.Exists(RecordingTags.PathOf(recording)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>Says a dog is in frames whose top-left pixel is bright, and always one control.</summary>
    private sealed class FakeTagger : IScreenTagger
    {
        public int Calls;
        public string Description => "fake";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<ScreenTagResult> TagAsync(ReadOnlyMemory<byte> bgra, int width, int height, ScreenTagRequest request, CancellationToken token)
        {
            Calls++;
            var tags = new List<ScreenTag> { new(1, "ui", "control", 0.8f, 1, 1, 10, 10) };
            if (bgra.Span[0] > 128) tags.Add(new ScreenTag(2, "object", "dog", 0.9f, 5, 5, 20, 20));
            return Task.FromResult(new ScreenTagResult(tags, 1, ""));
        }
    }

    private static byte[] Jpeg(byte shade)
    {
        using var bitmap = new SKBitmap(32, 24);
        bitmap.Erase(new SKColor(shade, shade, shade));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    /// <summary>A video whose frames (2 per second) show a dog where <paramref name="dog"/> is true.</summary>
    private static Recording Video(string folder, params bool[] dog)
    {
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        for (var i = 0; i < dog.Length; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, Recording.FrameName(i + 1)), Jpeg(dog[i] ? (byte)250 : (byte)10));
            lines.Add($"{i + 1} {i * 500}");
        }
        File.WriteAllText(Path.Combine(folder, Recording.FramesFile), string.Join("\n", lines) + "\n");
        var start = DateTimeOffset.Parse("2026-11-15T12:00:00Z");
        return new Recording(Path.GetFileName(folder), RecordingKind.Video, "p", "c", "Tester", "checking the pets page", null, start, start.AddSeconds(dog.Length / 2.0), folder, dog.Length);
    }

    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "pb-rectags-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FramesAreTaggedOnceAndSightingsBecomeSpans()
    {
        var folder = NewFolder();
        try
        {
            // Dog at 0:00-0:01, gone for 2 s, back at 0:03.5.
            var recording = Video(folder, true, true, true, false, false, false, false, true);
            var tagger = new FakeTagger();
            Assert.False(RecordingTags.IsComplete(recording));
            Assert.Equal(8, await RecordingTags.TagAsync(recording, tagger, CancellationToken.None));
            Assert.True(RecordingTags.IsComplete(recording));
            // Already tagged frames aren't tagged again.
            Assert.Equal(0, await RecordingTags.TagAsync(recording, tagger, CancellationToken.None));
            Assert.Equal(8, tagger.Calls);

            var dog = Assert.Single(RecordingTags.Search([recording], "dog"));
            Assert.Equal("dog", dog.Label);
            Assert.Equal([(TimeSpan.Zero, TimeSpan.FromSeconds(1)), (TimeSpan.FromSeconds(3.5), TimeSpan.FromSeconds(3.5))], dog.Spans.Select(s => (s.From, s.To)));
            Assert.Equal(8, dog.Spans[1].Frame);
            var text = RecordingTags.Describe([dog], "dog", untagged: 0);
            Assert.Contains("dog: recording", text);
            Assert.Contains("at 0:00-0:01, 0:03", text);
            Assert.Single(RecordingTags.Search([recording], "control"));
            Assert.Empty(RecordingTags.Search([recording], "giraffe"));
            Assert.Contains("No recordings show \"giraffe\".", RecordingTags.Describe([], "giraffe", untagged: 2));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task TaggingResumesAfterALineCutShort()
    {
        var folder = NewFolder();
        try
        {
            var recording = Video(folder, true, false, true);
            var tagger = new FakeTagger();
            await RecordingTags.TagAsync(recording, tagger, CancellationToken.None);
            // The app stopped while writing the last frame's line.
            var lines = File.ReadAllLines(RecordingTags.PathOf(recording));
            File.WriteAllText(RecordingTags.PathOf(recording), string.Join("\n", lines[..2]) + "\n" + lines[2][..10]);
            Assert.False(RecordingTags.IsComplete(recording));
            Assert.Equal(1, await RecordingTags.TagAsync(recording, tagger, CancellationToken.None));
            Assert.True(RecordingTags.IsComplete(recording));
            // Frames 1 and 3 (0:00 and 0:01) both show the dog, within one span's gap: the resumed frame counts.
            var span = Assert.Single(RecordingTags.Search([recording], "dog").Single().Spans);
            Assert.Equal((TimeSpan.Zero, TimeSpan.FromSeconds(1)), (span.From, span.To));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class FakeSearch(IReadOnlyList<Recording> recordings, IScreenTagger? tagger) : IRecordingSearch
    {
        public string? AskedForChat;
        public IReadOnlyList<Recording> Recordings(string chatId) { AskedForChat = chatId; return recordings; }
        public IScreenTagger? Tagger => tagger;
    }

    [Fact]
    public async Task TheBotFindsWhenSomethingWasSeenAndUntaggedRecordingsAreTaggedFirst()
    {
        var folder = NewFolder();
        try
        {
            var recording = Video(folder, false, true);
            var search = new FakeSearch([recording], new FakeTagger());
            var tool = new FindInRecordingsTool(() => search);
            var result = await tool.ExecuteAsync("{\"query\":\"dog\"}", new Automaton.Core.Interfaces.ToolContext { SessionId = "test-chat" });
            Assert.Equal("test-chat", search.AskedForChat);
            Assert.Contains("dog: recording", result.Output);
            Assert.Contains("at 0:00", result.Output);
            await Assert.ThrowsAsync<ArgumentException>(() => tool.ExecuteAsync("{\"query\":\" \"}", new Automaton.Core.Interfaces.ToolContext()));
            // Without a tagger, untagged recordings are said to be waiting rather than searched.
            var other = Video(NewFolder(), true);
            try
            {
                var none = await new FindInRecordingsTool(() => new FakeSearch([other], null)).ExecuteAsync("{\"query\":\"dog\"}", new Automaton.Core.Interfaces.ToolContext());
                Assert.Contains("1 recording is still being tagged", none.Output);
            }
            finally
            {
                Directory.Delete(other.Folder, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
