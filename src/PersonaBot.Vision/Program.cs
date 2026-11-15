using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace PersonaBot.Vision;

/// <summary>
/// personabot-vision: tags a screen frame with UI elements and everyday objects.
///   --info &lt;models&gt;                      lists each model's inputs and outputs
///   --bench &lt;models&gt; &lt;png&gt; [runs]        times tagging a PNG and prints its tags
///   --serve &lt;models&gt; [--device N]         the app's mode: requests on stdin, tags on stdout (VisionProtocol)
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: personabot-vision --info|--bench|--serve <models folder> ...");
            return 2;
        }
        var models = args[1];
        var device = args.Length > 3 && args[^2] == "--device" && int.TryParse(args[^1], out var d) ? d : 0;
        try
        {
            switch (args[0])
            {
                case "--info":
                    foreach (var file in Directory.GetFiles(models, "model.onnx", SearchOption.AllDirectories))
                    {
                        using var session = new InferenceSession(file);
                        Console.WriteLine(file);
                        foreach (var (name, meta) in session.InputMetadata) Console.WriteLine($"  in  {name} {meta.ElementDataType} [{string.Join(",", meta.Dimensions)}]");
                        foreach (var (name, meta) in session.OutputMetadata) Console.WriteLine($"  out {name} {meta.ElementDataType} [{string.Join(",", meta.Dimensions)}]");
                    }
                    return 0;
                case "--bench":
                    return Bench(models, args[2], args.Length > 3 && int.TryParse(args[3], out var runs) ? runs : 20, device);
                case "--serve":
                    using (var tagger = new ScreenTagger(models, device, Console.Error.WriteLine))
                    {
                        VisionServer.Run(tagger, Console.OpenStandardInput(), Console.OpenStandardOutput());
                    }
                    return 0;
                default:
                    Console.Error.WriteLine("Unknown mode " + args[0]);
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("personabot-vision failed: " + ex);
            return 1;
        }
    }

    private static int Bench(string models, string png, int runs, int device)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(png) ?? throw new IOException("Not a PNG: " + png);
        using var bgra = bitmap.ColorType == SkiaSharp.SKColorType.Bgra8888 ? bitmap.Copy() : bitmap.Copy(SkiaSharp.SKColorType.Bgra8888);
        var frame = new Frame(bgra.Bytes, bgra.Width, bgra.Height, bgra.RowBytes);
        var load = Stopwatch.StartNew();
        var objectDevice = Environment.GetEnvironmentVariable("VISION_OBJECT_DEVICE") is { Length: > 0 } od ? int.Parse(od) : (int?)null;
        using var tagger = new ScreenTagger(models, device, Console.Error.WriteLine, objectDevice) { Concurrent = Environment.GetEnvironmentVariable("VISION_SEQUENTIAL") != "1" };
        Console.WriteLine($"loaded in {load.ElapsedMilliseconds} ms on {tagger.Provider}");
        TagResult? last = null;
        var times = new List<double>();
        for (var i = 0; i < runs; i++)
        {
            last = tagger.Tag(frame, new TagOptions());
            times.Add(last.TotalMs);
        }
        times.Sort();
        Console.WriteLine($"{runs} runs on {frame.Width}x{frame.Height}: slowest {times[^1]:F1} ms, median {times[times.Count / 2]:F1} ms, best {times[0]:F1} ms");
        Console.WriteLine($"last run: {last!.Timings}");
        foreach (var tag in last.Tags.OrderBy(t => t.Kind).ThenByDescending(t => t.Score))
            Console.WriteLine($"  {tag.Kind,-6} {tag.Label,-14} {tag.Score:F2}  {tag.X},{tag.Y} {tag.Width}x{tag.Height}");
        return 0;
    }
}
