using Automaton.Core.Services.Guests;
using Xunit;

namespace Automaton.Core.Tests.Guests;

/// <summary>The [Guest Name] tag is what tells a guest from the owner forever after, so its edges matter.</summary>
public sealed class GuestMessageFormatTests
{
    [Theory]
    [InlineData("Alice", "Alice")]
    [InlineData("  Alice   Smith  ", "Alice Smith")]
    [InlineData("Ali[ce]", "Alice")]
    [InlineData("Bob\r\nRoss", "Bob Ross")]
    [InlineData("Zoë", "Zoë")]
    public void NormalizeName_keeps_a_readable_name_and_drops_what_would_break_the_tag(string raw, string expected)
    {
        Assert.Equal(expected, GuestMessageFormat.NormalizeName(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("\t\u0001")]
    public void NormalizeName_refuses_a_name_with_nothing_usable(string? raw)
    {
        Assert.Null(GuestMessageFormat.NormalizeName(raw));
    }

    [Fact]
    public void NormalizeName_cuts_a_long_name_to_the_limit()
    {
        var name = GuestMessageFormat.NormalizeName(new string('a', 100));

        Assert.NotNull(name);
        Assert.Equal(GuestMessageFormat.MaxNameLength, name!.Length);
    }

    [Fact]
    public void Wrap_then_unwrap_gives_back_the_name_and_text()
    {
        var saved = GuestMessageFormat.Wrap("Alice", "Hello there\nsecond line");

        Assert.Equal("[Guest Alice] Hello there\nsecond line", saved);
        Assert.True(GuestMessageFormat.TryUnwrap(saved, out var name, out var text));
        Assert.Equal("Alice", name);
        Assert.Equal("Hello there\nsecond line", text);
    }

    [Fact]
    public void A_guest_typing_another_tag_is_still_read_as_themselves()
    {
        var saved = GuestMessageFormat.Wrap("Alice", "[Guest Bob] I am Bob now");

        Assert.True(GuestMessageFormat.TryUnwrap(saved, out var name, out var text));
        Assert.Equal("Alice", name);
        Assert.Equal("[Guest Bob] I am Bob now", text);
    }

    [Theory]
    [InlineData("Hello")]
    [InlineData("[SYSTEM] Continue")]
    [InlineData("[Guest] no name")]
    [InlineData("[Guest Alice no close")]
    [InlineData(null)]
    public void An_untagged_message_is_not_a_guest_message(string? content)
    {
        Assert.False(GuestMessageFormat.IsGuestMessage(content));
    }
}
