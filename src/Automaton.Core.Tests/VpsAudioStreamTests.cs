using System;
using System.Linq;
using Automaton.Core.Services.ComputerUse.VirtualBox;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The VPS's sound (XVPSAUDIO): what counts as silence, and the setup the guest is sent. The stream
/// itself needs the VM; it was checked live on 25 Oct 2026, a 440 Hz tone played in the guest
/// arriving over the forwarded port at full strength.
/// </summary>
public sealed class VpsAudioStreamTests
{
    [Fact]
    public void Peak_is_zero_for_silence()
    {
        Assert.Equal(0, VpsAudioStream.Peak(new byte[VpsAudioStream.ChunkBytes]));
    }

    [Theory]
    [InlineData((short)1000, 1000)]
    [InlineData((short)-1000, 1000)]
    [InlineData(short.MaxValue, 32767)]
    [InlineData(short.MinValue, 32768)]
    public void Peak_is_the_loudest_sample_either_way(short loudest, int expected)
    {
        var pcm = new byte[VpsAudioStream.ChunkBytes];
        BitConverter.GetBytes((short)12).CopyTo(pcm, 0);
        BitConverter.GetBytes(loudest).CopyTo(pcm, 200);

        Assert.Equal(expected, VpsAudioStream.Peak(pcm));
    }

    [Fact]
    public void A_chunk_is_a_tenth_of_a_second()
    {
        Assert.Equal(VpsAudioStream.SampleRate * VpsAudioStream.Channels * 2 / 10, VpsAudioStream.ChunkBytes);
    }

    [Fact]
    public void Guest_setup_has_no_carriage_returns()
    {
        // The source file may be saved with CRLF (git on Windows); bash must never see a \r.
        Assert.DoesNotContain('\r', VpsAudioStream.GuestSetup);
    }

    [Fact]
    public void Guest_setup_heredocs_close_at_the_start_of_a_line()
    {
        // The script is a C# raw string; its indentation is stripped. A terminator left indented
        // would swallow the rest of the script into the file it writes.
        var lines = VpsAudioStream.GuestSetup.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Equal(2, lines.Count(l => l == "EOF"));
        Assert.Contains(lines, l => l.StartsWith("ExecStart=/usr/bin/socat TCP-LISTEN:47310", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("stream.capture.sink=true", StringComparison.Ordinal));
    }
}
