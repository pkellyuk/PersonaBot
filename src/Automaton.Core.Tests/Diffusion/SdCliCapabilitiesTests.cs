using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

/// <summary>
/// The sampler and scheduler lists are read out of the binary's own help text rather than
/// hardcoded, because stable-diffusion.cpp says of itself that its command-line options
/// change frequently. These tests pin the parsing against help output shaped like the
/// real thing.
/// </summary>
public sealed class SdCliCapabilitiesTests
{
    private const string HelpText = """
        stable-diffusion.cpp version 0.9.0
        Usage: sd-cli [options]

        CLI Options:
          -M, --mode [MODE]                  run mode, one of [img_gen, adetailer, vid_gen, upscale, convert, metadata], default: img_gen
          -o, --output OUTPUT                path to write result image to

        Generation Options:
          --sampling-method SAMPLER          sampling method, one of [euler, euler_a, heun, dpm2, dpm++2m, ipndm, lcm], default: euler for Flux/SD3/Wan, euler_a otherwise
          --high-noise-sampling-method SAMPLER (high noise) sampling method, one of [euler, euler_a, heun, dpm2, dpm++2m, ipndm, lcm], default: euler
          --scheduler SCHEDULER              denoiser sigma scheduler, one of [discrete, karras, exponential, ays, gits], alias: normal=discrete
          --steps STEPS                      number of sample steps
          --video-frames N                   number of video frames
        """;

    [Fact]
    public void Parse_ReadsTheSamplerListFromTheHelpText()
    {
        var capabilities = SdCliCapabilities.Parse(HelpText);

        Assert.True(capabilities.Probed);
        Assert.Equal(
            ["euler", "euler_a", "heun", "dpm2", "dpm++2m", "ipndm", "lcm"],
            capabilities.Samplers);
    }

    [Fact]
    public void Parse_DoesNotDuplicateSamplersFromTheHighNoiseVariant()
    {
        // The high-noise flag repeats the list verbatim; appending it would show every
        // sampler twice in the dropdown.
        var capabilities = SdCliCapabilities.Parse(HelpText);

        Assert.Equal(capabilities.Samplers.Count, capabilities.Samplers.Distinct().Count());
    }

    [Fact]
    public void Parse_ReadsSchedulersAndModes()
    {
        var capabilities = SdCliCapabilities.Parse(HelpText);

        Assert.Equal(["discrete", "karras", "exponential", "ays", "gits"], capabilities.Schedulers);
        Assert.Contains("vid_gen", capabilities.Modes);
        Assert.True(capabilities.SupportsVideo);
    }

    [Fact]
    public void Parse_ReportsNoVideoWhenTheBuildLacksTheMode()
    {
        var help = HelpText.Replace(", vid_gen", string.Empty);

        var capabilities = SdCliCapabilities.Parse(help);

        Assert.False(capabilities.SupportsVideo);
    }

    [Fact]
    public void Parse_CollectsTheFlagNames()
    {
        var capabilities = SdCliCapabilities.Parse(HelpText);

        Assert.Contains("--video-frames", capabilities.Flags);
        Assert.Contains("--steps", capabilities.Flags);
    }

    [Fact]
    public void Unknown_StillOffersEnoughToGenerate()
    {
        // An unconfigured or unreadable binary must not leave the dropdowns empty.
        Assert.False(SdCliCapabilities.Unknown.Probed);
        Assert.NotEmpty(SdCliCapabilities.Unknown.Samplers);
        Assert.NotEmpty(SdCliCapabilities.Unknown.Schedulers);
    }
}
