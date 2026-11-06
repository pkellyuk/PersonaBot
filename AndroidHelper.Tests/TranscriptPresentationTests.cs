using AndroidHelper.Presentation;
using Markdig.Extensions.Tables;
using Xunit;

namespace AndroidHelper.Tests;

public sealed class TranscriptPresentationTests
{
    [Fact]
    public void HeadingsAndNestedInlineStylesAreStructured()
    {
        var blocks = TranscriptMarkdown.Parse("## Heading\n\n**Bold and *italic***, ~~removed~~ and `x < y`.");
        Assert.Equal(2, blocks.Count);
        Assert.Equal(2, Assert.IsType<Paragraph>(blocks[0]).Heading);
        var runs = Assert.IsType<Paragraph>(blocks[1]).Runs;
        Assert.Contains(runs, r => r.Text == "italic" && r.Style.HasFlag(TextStyle.Bold | TextStyle.Italic));
        Assert.Contains(runs, r => r.Text == "removed" && r.Style.HasFlag(TextStyle.Strike));
        Assert.Contains(runs, r => r.Text == "x < y" && r.Style.HasFlag(TextStyle.Code));
    }

    [Theory]
    [InlineData("```csharp\n  if (x < 2) {\n    Go();\n  }\n```", "csharp", "  if (x < 2) {\n    Go();\n  }")]
    [InlineData("~~~sql\nSELECT '**literal**', '|';\n~~~", "sql", "SELECT '**literal**', '|';")]
    [InlineData("```python\n    partial", "python", "    partial")]
    public void CodePreservesIndentationAndLiteralPunctuation(string input, string language, string expected)
    {
        var code = Assert.IsType<Code>(Assert.Single(TranscriptMarkdown.Parse(input)));
        Assert.Equal(language, code.Language);
        Assert.Equal(expected, code.Text.TrimEnd('\n'));
    }

    [Fact]
    public void TablesKeepRowsColumnsAlignmentAndEscapedPipes()
    {
        var table = Assert.IsType<ChatTable>(Assert.Single(TranscriptMarkdown.Parse(
            "Item | Quantity\n:--- | ---:\n**A** \\| B | 42\nC | 7")));
        Assert.True(table.HasHeader);
        Assert.Equal(3, table.Rows.Count);
        Assert.All(table.Rows, row => Assert.Equal(2, row.Count));
        Assert.Equal(TableColumnAlign.Right, table.Alignments[1]);
        Assert.Equal("A | B", string.Concat(table.Rows[1][0].Select(r => r.Text)));
        Assert.Contains(table.Rows[1][0], r => r.Text == "A" && r.Style.HasFlag(TextStyle.Bold));
        Assert.Equal("42", Assert.Single(table.Rows[1][1]).Text);
    }

    [Fact]
    public void NestedListsAndNonOneNumberingSurvive()
    {
        var list = Assert.IsType<ChatList>(Assert.Single(TranscriptMarkdown.Parse("3. Third\n   - Nested\n4. Fourth")));
        Assert.True(list.Ordered);
        Assert.Equal(3, list.Start);
        Assert.Equal(2, list.Items.Count);
        Assert.Contains(list.Items[0], block => block is ChatList { Ordered: false });
    }

    [Fact]
    public void HtmlIsLiteralAndImageDoesNotCreateRemoteContent()
    {
        var blocks = TranscriptMarkdown.Parse("<script>alert(1)</script>\n\n![caption](https://example.com/image.png)");
        Assert.Equal("<script>alert(1)</script>", string.Concat(Assert.IsType<Paragraph>(blocks[0]).Runs.Select(r => r.Text)));
        Assert.Equal("caption", string.Concat(Assert.IsType<Paragraph>(blocks[1]).Runs.Select(r => r.Text)));
    }

    [Fact]
    public void StreamingReparseDoesNotMutateEarlierDocument()
    {
        var before = TranscriptMarkdown.Parse("**unfinished");
        var after = TranscriptMarkdown.Parse("**unfinished now complete**");
        Assert.Contains(Assert.IsType<Paragraph>(before[0]).Runs, r => r.Text.Contains("unfinished"));
        Assert.All(Assert.IsType<Paragraph>(after[0]).Runs, r => Assert.True(r.Style.HasFlag(TextStyle.Bold)));
        Assert.DoesNotContain(Assert.IsType<Paragraph>(before[0]).Runs, r => r.Style.HasFlag(TextStyle.Bold));
    }

    private sealed record Entry(string Key, string Text, string? Group = null);
    private static TranscriptRows<Entry> Rows() => new(e => e.Key, e => e.Group, (a, b) => a == b);

    [Theory]
    [InlineData("```xml\n<think>literal example</think>\n```", "", "```xml\n<think>literal example</think>\n```")]
    [InlineData("Use `<think>literal</think>` in this example.", "", "Use `<think>literal</think>` in this example.")]
    [InlineData("<think>private reasoning</think>Answer", "private reasoning", "Answer")]
    [InlineData("<think>still thinking", "still thinking", "")]
    [InlineData("reasoning</think>Answer", "reasoning", "Answer")]
    [InlineData("    indented code", "", "    indented code")]
    public void ThinkingExtractionDoesNotEatCodeOrIndentation(string input, string thinking, string answer)
    {
        var result = TranscriptText.SplitThinking(input);
        Assert.Equal(thinking, result.Thinking);
        Assert.Equal(answer, result.Answer);
    }

    [Fact]
    public void StreamUpdatesCannotOverwriteInterleavedNotices()
    {
        var rows = Rows();
        rows.Add(new("user", "question"));
        rows.Add(new("reply", "…", "turn"));
        var id = rows[1].Id;
        rows.Add(new("notice", "Live voice stopped"));
        rows.ReplaceGroup("turn", [new("thinking", "reasoning", "turn"), new("reply", "answer", "turn")]);
        Assert.Equal(4, rows.Count);
        Assert.Equal("question", rows[0].Item.Text);
        Assert.Equal("Live voice stopped", rows[3].Item.Text);
        Assert.Equal(id, rows[2].Id);
        rows.ReplaceGroup("turn", [new("reply", "finished answer", "turn")]);
        Assert.Equal(3, rows.Count);
        Assert.Equal(id, rows[1].Id);
        Assert.Equal("Live voice stopped", rows[2].Item.Text);
    }

    [Fact]
    public void RefreshRetainsIdentitiesAndCachedObjectsWhenTextIsUnchanged()
    {
        var rows = Rows();
        var original = new Entry("message", "same words");
        rows.Add(original);
        var anchor = rows[0].Id;
        rows.ReplaceAll([new("earlier", "older history"), new("message", "same words"), new("new", "newer reply")]);
        Assert.Equal(1, rows.IndexOf(anchor));
        Assert.Same(original, rows[1].Item);
        rows.ReplaceAll([new("message", "changed words")]);
        Assert.Equal(anchor, rows[0].Id);
        Assert.Equal("changed words", rows[0].Item.Text);
        Assert.NotSame(original, rows[0].Item);
    }

    [Fact]
    public void DirectorPlaceholderUpdateKeepsRowsAddedAfterIt()
    {
        var rows = Rows();
        rows.Add(new("director", "…", "director-turn"));
        rows.Add(new("notice", "Connection restored"));
        rows.ReplaceGroup("director-turn", [new("director", "Director's answer", "director-turn")]);
        Assert.Equal("Director's answer", rows[0].Item.Text);
        Assert.Equal("Connection restored", rows[1].Item.Text);
    }

    [Fact]
    public void DuplicateKeysStillHaveDistinctIdsAndClearDoesNotRecycleIds()
    {
        var rows = Rows();
        rows.ReplaceAll([new("duplicate", "one"), new("duplicate", "two")]);
        var ids = new[] { rows[0].Id, rows[1].Id };
        Assert.NotEqual(ids[0], ids[1]);
        rows.Clear();
        rows.Add(new("duplicate", "new chat"));
        Assert.DoesNotContain(rows[0].Id, ids);
    }

    [Fact]
    public void RepeatedStreamUpdatesKeepHistoryAnchorsAndEveryInterleavedNotice()
    {
        var rows = Rows();
        rows.ReplaceAll(Enumerable.Range(0, 80).Select(i => new Entry($"message-{i}", $"Saved message {i}")));
        var anchor = rows[35].Id;
        rows.Add(new("reply", "…", "turn"));
        for (var i = 0; i < 250; i++)
        {
            rows.Add(new($"notice-{i}", $"Notice {i}"));
            rows.ReplaceGroup("turn", [new("reply", new string('x', i + 1), "turn")]);
            Assert.Equal(35, rows.IndexOf(anchor));
            Assert.Equal("Saved message 35", rows[35].Item.Text);
            Assert.Equal(i + 82, rows.Count);
        }
        Assert.Equal(331, rows.Count);
        Assert.Equal(331, Enumerable.Range(0, rows.Count).Select(i => rows[i].Id).Distinct().Count());
        for (var i = 0; i < 250; i++) Assert.Equal($"Notice {i}", rows[i + 81].Item.Text);
    }

    [Fact]
    public void OldLoadCannotReplaceNewChatOrNewerRefresh()
    {
        var loads = new TranscriptLoadGate();
        var old = loads.Begin("peer/chat-A");
        var current = loads.Begin("peer/chat-B");
        Assert.False(loads.IsCurrent(old, "peer/chat-B"));
        Assert.False(loads.IsCurrent(old, "peer/chat-A"));
        Assert.True(loads.IsCurrent(current, "peer/chat-B"));
        var refresh = loads.Begin("peer/chat-B");
        Assert.False(loads.IsCurrent(current, "peer/chat-B"));
        Assert.True(loads.IsCurrent(refresh, "peer/chat-B"));
        loads.Invalidate();
        Assert.False(loads.IsCurrent(refresh, "peer/chat-B"));
    }
}
