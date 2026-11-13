using System.Text.Json;
using PersonaBot;
using Xunit;

/// <summary>The chat message queue: order, cancel, immediate, and saving it with a chat.</summary>
public sealed class ChatQueueTests
{
    [Fact]
    public void MessagesComeOutInTheOrderTheyWereQueued()
    {
        var queue = new ChatQueue();
        queue.Enqueue("first");
        queue.Enqueue("second");
        queue.Enqueue("third");

        Assert.True(queue.TryDequeue(out var a));
        Assert.True(queue.TryDequeue(out var b));
        Assert.Equal("first", a!.Text);
        Assert.Equal("second", b!.Text);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void CancelRemovesOnlyThatMessage()
    {
        var queue = new ChatQueue();
        queue.Enqueue("keep 1");
        var drop = queue.Enqueue("drop");
        queue.Enqueue("keep 2");

        Assert.True(queue.Cancel(drop.Id));
        Assert.False(queue.Cancel(drop.Id));
        Assert.Equal(["keep 1", "keep 2"], queue.Snapshot().Select(item => item.Text));
    }

    [Fact]
    public void ImmediateMovesAMessageToTheFront()
    {
        var queue = new ChatQueue();
        queue.Enqueue("one");
        queue.Enqueue("two");
        var urgent = queue.Enqueue("urgent");

        Assert.True(queue.MoveToFront(urgent.Id));
        Assert.Equal(["urgent", "one", "two"], queue.Snapshot().Select(item => item.Text));
        Assert.True(queue.TryDequeue(out var next));
        Assert.Equal(urgent.Id, next!.Id);
    }

    [Fact]
    public void ImmediateOnAMessageThatAlreadyLeftDoesNothing()
    {
        var queue = new ChatQueue();
        var only = queue.Enqueue("only");
        Assert.True(queue.TryDequeue(out _));

        Assert.False(queue.MoveToFront(only.Id));
        Assert.Equal(0, queue.Count);
        Assert.False(queue.TryDequeue(out var none));
        Assert.Null(none);
    }

    [Fact]
    public void EveryChangeIsAnnounced()
    {
        var queue = new ChatQueue();
        var changes = 0;
        queue.Changed += () => changes++;

        var a = queue.Enqueue("a");
        queue.Enqueue("b");
        queue.MoveToFront(a.Id);
        queue.Cancel(a.Id);
        queue.TryDequeue(out _);
        queue.Replace([]);

        Assert.Equal(6, changes);
    }

    [Fact]
    public void BlankMessagesAreRefused()
    {
        var queue = new ChatQueue();
        Assert.Throws<ArgumentException>(() => queue.Enqueue("   "));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void QueueSurvivesSavingAChat()
    {
        var queue = new ChatQueue();
        queue.Enqueue("check the login page");
        queue.Enqueue("now the basket", [1, 2, 3]);
        var saved = JsonSerializer.Deserialize<SessionState>(JsonSerializer.Serialize(new SessionState { Queue = queue.Snapshot().ToList() }))!;

        var restored = new ChatQueue();
        restored.Replace(saved.Queue);

        Assert.Equal(["check the login page", "now the basket"], restored.Snapshot().Select(item => item.Text));
        Assert.Equal(new byte[] { 1, 2, 3 }, restored.Snapshot()[1].Image);
    }

    [Fact]
    public void OlderSavedChatsWithoutAQueueLoadEmpty()
    {
        var saved = JsonSerializer.Deserialize<SessionState>("{\"Version\":1,\"Draft\":\"hi\"}")!;
        var queue = new ChatQueue();
        queue.Replace(saved.Queue);
        Assert.Equal(0, queue.Count);
    }

    [Theory]
    [InlineData("short", "short")]
    [InlineData("two\nlines   and  spaces", "two lines and spaces")]
    public void PreviewIsOneTidyLine(string text, string expected)
    {
        Assert.Equal(expected, ChatQueue.Preview(text));
    }

    [Fact]
    public void LongPreviewsAreShortenedWithAnEllipsis()
    {
        var preview = ChatQueue.Preview(new string('x', 200), 20);
        Assert.Equal(20, preview.Length);
        Assert.EndsWith("…", preview);
    }
}
