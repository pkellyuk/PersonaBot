using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PersonaBot.Vision;

/// <summary>
/// --serve: answers requests one at a time until stdin closes (the app exiting closes it too). A bad request gets
/// an error reply, never the end of the helper.
/// </summary>
public static class VisionServer
{
    public static void Run(ScreenTagger tagger, Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(tagger);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        using var reader = new StreamReader(input, Encoding.UTF8);
        using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        // The first run on a GPU compiles its shaders (2-3 s): do it now, not on the person's first frame.
        var warm = new Frame(new byte[64 * 64 * 4], 64, 64, 256);
        tagger.Tag(warm, new TagOptions { UiSize = 1280 });
        writer.WriteLine(JsonSerializer.Serialize(new VisionReply(0, Ready: true, Provider: tagger.Provider), VisionJson.Default.VisionReply));
        Console.Error.WriteLine($"VisionServer: ready on {tagger.Provider}");
        MemoryMappedFile? map = null;
        string? mapName = null;
        byte[] pixels = [];
        try
        {
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                VisionRequest? request = null;
                try
                {
                    request = JsonSerializer.Deserialize(line, VisionJson.Default.VisionRequest) ?? throw new InvalidDataException("Empty request.");
                    if (request.Width is < 8 or > 8192 || request.Height is < 8 or > 8192) throw new ArgumentException($"Unsupported frame size {request.Width}x{request.Height}.");
                    if (request.Map != mapName)
                    {
                        map?.Dispose();
                        map = MemoryMappedFile.OpenExisting(request.Map, MemoryMappedFileRights.Read);
                        mapName = request.Map;
                    }
                    var length = request.Width * request.Height * 4;
                    if (pixels.Length != length) pixels = new byte[length];
                    using (var view = map!.CreateViewStream(0, length, MemoryMappedFileAccess.Read)) view.ReadExactly(pixels);
                    var result = tagger.Tag(new Frame(pixels, request.Width, request.Height, request.Width * 4), new TagOptions
                    {
                        Ui = request.Ui, Objects = request.Objects, UiSize = request.UiSize, UiMinScore = request.UiMinScore, ObjectMinScore = request.ObjectMinScore
                    });
                    var tags = result.Tags.Select(t => new VisionTag(t.Kind, t.Label, t.Score, t.X, t.Y, t.Width, t.Height)).ToList();
                    writer.WriteLine(JsonSerializer.Serialize(new VisionReply(request.Id, Provider: tagger.Provider, Ms: result.TotalMs, Timings: result.Timings, Tags: tags), VisionJson.Default.VisionReply));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.Error.WriteLine("VisionServer: request failed: " + ex.Message);
                    writer.WriteLine(JsonSerializer.Serialize(new VisionReply(request?.Id ?? -1, Error: ex.Message), VisionJson.Default.VisionReply));
                }
            }
        }
        finally
        {
            map?.Dispose();
        }
        Console.Error.WriteLine("VisionServer: input closed; stopping");
    }
}
