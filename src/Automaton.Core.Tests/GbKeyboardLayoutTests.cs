using System;
using System.Linq;
using Automaton.Core.Services.ComputerUse.VirtualBox;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The VPS types through PS/2 scancodes onto a UK-layout guest (XVPS.md). A scancode is a key, not a
/// character, so these pin the keys that differ from a US keyboard - checked live on the VPS on
/// 22 Oct 2026, where "@ \" # ~ \\ | £ ¬" all came out right.
/// </summary>
public sealed class GbKeyboardLayoutTests
{
    [Theory]
    [InlineData('a', 0x1E, false)]
    [InlineData('A', 0x1E, true)]
    [InlineData('@', 0x28, true)]   // shift + the ' key on a UK keyboard (shift + 2 on US)
    [InlineData('"', 0x03, true)]   // shift + 2 on a UK keyboard
    [InlineData('#', 0x2B, false)]  // its own key beside Enter on a UK keyboard
    [InlineData('~', 0x2B, true)]
    [InlineData('\\', 0x56, false)] // the extra key beside left shift
    [InlineData('|', 0x56, true)]
    [InlineData('£', 0x04, true)]
    [InlineData('\n', 0x1C, false)]
    public void Characters_PressTheUkKey(char character, int code, bool shift)
    {
        var codes = GbKeyboardLayout.ForCharacter(character);

        var expected = shift
            ? new[] { GbKeyboardLayout.LeftShift, code, code | GbKeyboardLayout.Break, GbKeyboardLayout.LeftShift | GbKeyboardLayout.Break }
            : new[] { code, code | GbKeyboardLayout.Break };
        Assert.Equal(expected, codes);
    }

    [Fact]
    public void ACharacterTheLayoutLacks_IsRefusedByName()
    {
        Assert.False(GbKeyboardLayout.CanType('é'));
        var error = Assert.Throws<ArgumentException>(() => GbKeyboardLayout.ForCharacter('é'));
        Assert.Contains("UK keyboard", error.Message);
    }

    [Fact]
    public void ACombination_PressesInOrder_AndReleasesInReverse()
    {
        // ctrl+alt+t: the shortcut that opened the VPS's terminal in the live check.
        Assert.Equal(new[] { 0x1D, 0x38, 0x14, 0x14 | 0x80, 0x38 | 0x80, 0x1D | 0x80 }, GbKeyboardLayout.ForCombination("ctrl+alt+t"));
    }

    [Fact]
    public void ExtendedKeys_CarryTheirPrefix()
    {
        Assert.Equal(new[] { 0xE0, 0x48, 0xE0, 0x48 | 0x80 }, GbKeyboardLayout.ForCombination("up"));
        Assert.Equal(new[] { 0x1D, 0xE0, 0x53, 0xE0, 0x53 | 0x80, 0x1D | 0x80 }, GbKeyboardLayout.ForCombination("ctrl+delete"));
    }

    [Fact]
    public void ThePlusKey_CanBePartOfACombination()
    {
        Assert.Equal(new[] { 0x1D, 0x0D, 0x0D | 0x80, 0x1D | 0x80 }, GbKeyboardLayout.ForCombination("ctrl++"));
    }

    [Fact]
    public void AnUnknownKey_SaysWhichPartWasWrong()
    {
        var error = Assert.Throws<ArgumentException>(() => GbKeyboardLayout.ForCombination("ctrl+banana"));
        Assert.Contains("'banana'", error.Message);
    }
}
