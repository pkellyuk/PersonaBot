using PersonaBot;
using Xunit;

public class PriceEvidenceTests
{
    [Theory]
    [InlineData("From El,299 or E43.30/mo.", true)]
    [InlineData("From £1,299.00 or £43.30/mo.", true)]
    [InlineData("£1299 per month", false)]
    [InlineData("£1299/mo.", false)]
    [InlineData("Save £1299", false)]
    [InlineData("Shop now", false)]
    public void MatchesOnlyFullPrice(string label, bool valid)
    {
        var evidence = new PriceEvidence("example phone", "example.org");
        evidence.Observe([new(230,120,"www.example.org/uk/"), new(500,320,"Buy Example Phone"), new(505,370,label)]);
        Assert.Equal(valid, evidence.Supports("From £1,299."));
        Assert.False(evidence.Supports("£299"));
        Assert.False(evidence.Supports("£43.30"));
        Assert.False(evidence.Supports("£1299 and £199"));
    }

    [Theory]
    [InlineData("example.org.invalid/uk/", "Example Phone", 500)]
    [InlineData("example.org/uk/", "Example Phone Pro", 500)]
    [InlineData("example.org/uk/", "Example Phone", 800)]
    public void RejectsOtherHostsProductsAndColumns(string host, string product, int x)
    {
        var evidence = new PriceEvidence("example phone", "example.org");
        evidence.Observe([new(230,120,host), new(500,320,product), new(x,370,"From £299")]);
        Assert.False(evidence.Supports("£299"));
    }

    [Fact]
    public void MonthlyFirstBuyBarRequiresMatchingProductAndSource()
    {
        var evidence = new PriceEvidence("example phone", "example.org");
        DesktopEvidence.Line[] lines = [new(480, 45, "Example Phone - Demo"), new(288, 127, "www.example.org/uk/example-phone/"),
            new(500, 511, "From E43.30/mo. or El,2990"), new(745, 511, "Buy")];
        evidence.Observe(lines[..3]);
        Assert.False(evidence.Supports("£1,299"));
        evidence.Observe(lines);
        Assert.True(evidence.Supports("£1,299"));
        Assert.False(evidence.Supports("£43.30"));
        Assert.False(evidence.Supports("£299"));
        var unrelated = new PriceEvidence("example phone pro", "example.org");
        unrelated.Observe(lines);
        Assert.False(unrelated.Supports("£1,299"));
        var wrongHost = new PriceEvidence("example phone", "other.org");
        wrongHost.Observe(lines);
        Assert.False(wrongHost.Supports("£1,299"));
    }

    [Fact]
    public void DoesNotCombineTitleAndPriceFromSeparateFrames()
    {
        var evidence = new PriceEvidence("example phone", "example.org");
        evidence.Observe([new(230,120,"example.org/uk/"), new(500,320,"Example Phone")]);
        evidence.Observe([new(230,120,"example.org/uk/"), new(500,370,"From £299")]);
        Assert.False(evidence.Supports("£299"));
    }
}
