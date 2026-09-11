using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Finding a phrase in OCR output. The inputs mirror what Windows OCR really returned for
/// screen text, misreadings included.
/// </summary>
public sealed class TextMatcherTests
{
    /// <summary>A line of words laid out left to right, 10px per character plus a gap.</summary>
    private static OcrTextLine Line(float y, params string[] words)
    {
        var x = 20f;
        var built = new List<OcrTextWord>();

        foreach (var word in words)
        {
            built.Add(new OcrTextWord { Text = word, Bounds = new RectangleF(x, y, word.Length * 10, 20) });
            x += word.Length * 10 + 8;
        }

        return new OcrTextLine { Text = string.Join(" ", words), Words = built };
    }

    [Fact]
    public void AMultiWordPhraseMatchesAcrossItsWordsWithTheirCombinedBox()
    {
        var lines = new[] { Line(30, "Move", "install", "folder") };

        var match = Assert.Single(TextMatcher.Find(lines, "move install folder"));

        Assert.False(match.Approximate);
        Assert.Equal("Move install folder", match.Text);
        Assert.Equal(20f, match.Bounds.X);
        Assert.Equal(lines[0].Words[2].Bounds.Right, match.Bounds.Right);
    }

    [Fact]
    public void CaseAndTrailingPunctuationDoNotMatter()
    {
        var lines = new[] { Line(30, "Add", "to", "Bag.") };

        var match = Assert.Single(TextMatcher.Find(lines, "ADD TO BAG"));
        Assert.Equal("Add to Bag.", match.Text);
    }

    [Fact]
    public void APriceMatchesDespiteTheMisreadingsOcrActuallyProduced()
    {
        // Windows OCR read "+£4,000.00" as "+f4,OOO.OO".
        var lines = new[] { Line(100, "16TB", "SSD", "storage", "+f4,OOO.OO") };

        var match = Assert.Single(TextMatcher.Find(lines, "£4,000.00"));

        Assert.False(match.Approximate);
        Assert.Equal("+f4,OOO.OO", match.Text);
    }

    [Fact]
    public void AWordOcrSplitInTwoStillMatches()
    {
        var lines = new[] { Line(100, "16", "TB", "SSD") };

        var match = Assert.Single(TextMatcher.Find(lines, "16TB"));
        Assert.Equal("16 TB", match.Text);
    }

    [Fact]
    public void EveryOccurrenceIsFound()
    {
        var lines = new[]
        {
            Line(100, "8TB", "SSD", "storage"),
            Line(200, "16TB", "SSD", "storage")
        };

        Assert.Equal(2, TextMatcher.Find(lines, "SSD storage").Count);
    }

    [Fact]
    public void AnExactMatchIsNeverBuriedUnderCloseReadings()
    {
        var lines = new[]
        {
            Line(100, "Install", "folder"),
            Line(200, "Instal", "folders")
        };

        var match = Assert.Single(TextMatcher.Find(lines, "Install folder"));
        Assert.Equal(100f, match.Bounds.Y);
    }

    [Fact]
    public void ACloseReadingIsOfferedAndFlaggedWhenNothingMatchesExactly()
    {
        var lines = new[] { Line(100, "Instal", "folder", "now") };

        var match = Assert.Single(TextMatcher.Find(lines, "Install folder"));

        Assert.True(match.Approximate);
        Assert.InRange(match.Similarity, TextMatcher.ApproximateThreshold, 0.99);
        Assert.Equal("Instal folder", match.Text);
    }

    [Fact]
    public void UnrelatedTextDoesNotMatch()
    {
        var lines = new[] { Line(100, "Library", "Store", "Community") };

        Assert.Empty(TextMatcher.Find(lines, "Move install folder"));
    }

    [Fact]
    public void AShortQueryIsNotGuessedAtByEditDistance()
    {
        // "Bag" is one letter from "Bog", "Big", "Bat"... that is noise, not a reading.
        var lines = new[] { Line(100, "Big", "Bat") };

        Assert.Empty(TextMatcher.Find(lines, "Bag"));
    }
}
