using System;
using System.IO;
using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

// TEMPORARY probe - not part of the suite. Scans the real installed tree and reports what
// the current source resolves, by failing on purpose with the answer in the message.
public sealed class ZzRealTreeProbeTests
{
    [Fact]
    public void Probe_RealTree()
    {
        const string root = @"D:\AI\Diffusion";
        if (!Directory.Exists(root))
        {
            Assert.Fail("root missing");
        }

        var models = new DiffusionModelScanner().ScanModels(root);
        var lines = models.Select(m =>
            $"{{Base={m.BaseName}|Fam={m.Family}|Vae={m.Vae?.Name}|T5={m.T5?.Name}|ClipL={m.ClipL?.Name}|Video={m.SupportsVideo}|Run={m.IsRunnable}}}");

        Assert.Fail("REALTREE => " + string.Join("  ;;  ", lines));
    }
}
