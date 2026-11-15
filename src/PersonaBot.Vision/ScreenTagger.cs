using System.Diagnostics;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace PersonaBot.Vision;

/// <summary>A frame in BGRA, as QEMU's framebuffer and PersonaBot's screenshots give it.</summary>
public sealed record Frame(byte[] Bgra, int Width, int Height, int Stride);

/// <summary>What to look for in one frame.</summary>
public sealed record TagOptions
{
    /// <summary>Buttons, icons, fields: OmniParser's icon detector.</summary>
    public bool Ui { get; init; } = true;

    /// <summary>People, cars, animals...: RT-DETRv2 on COCO's 80 classes.</summary>
    public bool Objects { get; init; } = true;

    /// <summary>The longest edge the UI detector sees. Bigger finds smaller icons and costs more; a multiple of 32.</summary>
    public int UiSize { get; init; } = 1280;

    public float UiMinScore { get; init; } = 0.25f;
    public float ObjectMinScore { get; init; } = 0.5f;
}

/// <summary>One thing found: "ui" (label "control") or "object" (its COCO class), in frame pixels.</summary>
public sealed record Tag(string Kind, string Label, float Score, int X, int Y, int Width, int Height);

public sealed record TagResult(List<Tag> Tags, double TotalMs, string Timings);

/// <summary>
/// Runs both detectors on a frame on the GPU (DirectML), falling back to the CPU when DirectML can't start.
/// Model facts, read from the models themselves (--info) and their preprocessor_config.json, 15 Nov 2026:
/// - OmniParser icon_detect (YOLOv8, onnx-community/OmniParser-icon_detect): images [1,3,H,W], RGB 0..1,
///   letterboxed, any size divisible by 32; output0 [1,5,N] = cx, cy, w, h, score in input pixels; needs NMS.
/// - RT-DETRv2 R18 (onnx-community/rtdetr_v2_r18vd-ONNX): pixel_values [1,3,640,640], RGB 0..1, stretched (no
///   letterbox, no mean/std); logits [1,300,80] (sigmoid scores) and pred_boxes [1,300,4] = cx, cy, w, h as a
///   fraction of the image. No NMS: each of the 300 queries is one detection.
/// </summary>
public sealed class ScreenTagger : IDisposable
{
    private const int ObjectSize = 640;
    private readonly InferenceSession? _ui;
    private readonly InferenceSession? _objects;
    private readonly string[] _labels = [];
    private readonly Action<string> _log;
    private float[] _uiInput = [];
    private readonly float[] _objectInput = new float[3 * ObjectSize * ObjectSize];

    public ScreenTagger(string modelsFolder, int device, Action<string> log, int? objectDevice = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsFolder);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _log($"ScreenTagger enter: {modelsFolder}, device {device}");
        var ui = Path.Combine(modelsFolder, "omniparser-icon", "model.onnx");
        var objects = Path.Combine(modelsFolder, "rtdetr-v2-r18", "model.onnx");
        if (File.Exists(ui)) _ui = Open(ui, device);
        if (File.Exists(objects))
        {
            _objects = Open(objects, objectDevice ?? device);
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(modelsFolder, "rtdetr-v2-r18", "config.json")));
            var names = config.RootElement.GetProperty("id2label");
            _labels = new string[names.EnumerateObject().Count()];
            foreach (var entry in names.EnumerateObject()) _labels[int.Parse(entry.Name)] = entry.Value.GetString() ?? entry.Name;
        }
        if (_ui == null && _objects == null) throw new FileNotFoundException("No detection models in " + modelsFolder);
        _log($"ScreenTagger exit: UI {(_ui != null ? "yes" : "no")}, objects {(_objects != null ? _labels.Length + " classes" : "no")}, on {Provider}");
    }

    /// <summary>Run the UI and object models at the same time.</summary>
    public bool Concurrent { get; set; } = true;

    /// <summary>"DirectML" or "CPU": where the models run.</summary>
    public string Provider { get; private set; } = "CPU";

    private InferenceSession Open(string path, int device)
    {
        try
        {
            // DirectML needs memory patterns off and sequential execution (onnxruntime.ai DirectML EP docs).
            var options = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            options.AppendExecutionProvider_DML(device);
            var session = new InferenceSession(path, options);
            Provider = "DirectML";
            return session;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
        {
            _log($"ScreenTagger: DirectML unavailable for {Path.GetFileName(Path.GetDirectoryName(path))} ({ex.Message}); using the CPU");
            return new InferenceSession(path);
        }
    }

    public TagResult Tag(Frame frame, TagOptions options)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(options);
        if (frame.Width < 8 || frame.Height < 8 || frame.Stride < frame.Width * 4 || frame.Bgra.Length < frame.Stride * frame.Height)
            throw new ArgumentException($"A {frame.Width}x{frame.Height} frame with stride {frame.Stride} needs {frame.Stride * frame.Height} bytes, not {frame.Bgra.Length}.");
        var total = Stopwatch.StartNew();
        var uiTags = new List<Tag>();
        var objectTags = new List<Tag>();
        double uiPrep = 0, uiRun = 0, objectPrep = 0, objectRun = 0;
        void RunUi()
        {
            if (!options.Ui || _ui == null) return;
            var watch = Stopwatch.StartNew();
            var size = Math.Clamp(options.UiSize / 32 * 32, 320, 1920);
            var scale = (float)size / Math.Max(frame.Width, frame.Height);
            var width = (int)Math.Ceiling(frame.Width * scale / 32) * 32;
            var height = (int)Math.Ceiling(frame.Height * scale / 32) * 32;
            if (_uiInput.Length != 3 * width * height) _uiInput = new float[3 * width * height];
            Resample(frame, _uiInput, width, height, (int)Math.Round(frame.Width * scale), (int)Math.Round(frame.Height * scale), 114f / 255f);
            uiPrep = watch.Elapsed.TotalMilliseconds; watch.Restart();
            using var input = OrtValue.CreateTensorValueFromMemory(_uiInput, [1, 3, height, width]);
            using var outputs = _ui.Run(new RunOptions(), ["images"], [input], _ui.OutputNames);
            var data = outputs[0].GetTensorDataAsSpan<float>();
            var count = (int)outputs[0].GetTensorTypeAndShape().Shape[2];
            uiRun = watch.Elapsed.TotalMilliseconds;
            var boxes = new List<Tag>();
            for (var i = 0; i < count; i++)
            {
                var score = data[4 * count + i];
                if (score < options.UiMinScore) continue;
                var cx = data[i] / scale; var cy = data[count + i] / scale;
                var w = data[2 * count + i] / scale; var h = data[3 * count + i] / scale;
                boxes.Add(Clip(new Tag("ui", "control", score, (int)(cx - w / 2), (int)(cy - h / 2), (int)w, (int)h), frame));
            }
            uiTags.AddRange(Suppress(boxes, 0.3f));
        }
        void RunObjects()
        {
            if (!options.Objects || _objects == null) return;
            var watch = Stopwatch.StartNew();
            Resample(frame, _objectInput, ObjectSize, ObjectSize, ObjectSize, ObjectSize, 0);
            objectPrep = watch.Elapsed.TotalMilliseconds; watch.Restart();
            using var input = OrtValue.CreateTensorValueFromMemory(_objectInput, [1, 3, ObjectSize, ObjectSize]);
            using var outputs = _objects.Run(new RunOptions(), ["pixel_values"], [input], ["logits", "pred_boxes"]);
            var logits = outputs[0].GetTensorDataAsSpan<float>();
            var boxes = outputs[1].GetTensorDataAsSpan<float>();
            objectRun = watch.Elapsed.TotalMilliseconds;
            var classes = _labels.Length;
            var queries = logits.Length / classes;
            for (var q = 0; q < queries; q++)
            {
                var best = 0; var bestLogit = float.MinValue;
                for (var c = 0; c < classes; c++)
                {
                    var value = logits[q * classes + c];
                    if (value > bestLogit) { bestLogit = value; best = c; }
                }
                var score = 1f / (1f + MathF.Exp(-bestLogit));
                if (score < options.ObjectMinScore) continue;
                var cx = boxes[q * 4] * frame.Width; var cy = boxes[q * 4 + 1] * frame.Height;
                var w = boxes[q * 4 + 2] * frame.Width; var h = boxes[q * 4 + 3] * frame.Height;
                objectTags.Add(Clip(new Tag("object", _labels[best], score, (int)(cx - w / 2), (int)(cy - h / 2), (int)w, (int)h), frame));
            }
        }
        // The two models are independent sessions: run them at the same time (on one GPU, or one on each).
        if (Concurrent) Parallel.Invoke(RunUi, RunObjects);
        else { RunUi(); RunObjects(); }
        var tags = uiTags.Concat(objectTags).ToList();
        var timings = $"UI {uiPrep:F1}+{uiRun:F1} ms, objects {objectPrep:F1}+{objectRun:F1} ms (prepare+run)";
        return new TagResult(tags, total.Elapsed.TotalMilliseconds, timings);
    }

    /// <summary>
    /// Bilinear resize of the BGRA frame into planar RGB 0..1: the image fills <paramref name="fillWidth"/> x
    /// <paramref name="fillHeight"/> at the top left of a <paramref name="width"/> x <paramref name="height"/> tensor,
    /// the rest is <paramref name="pad"/> (YOLO's letterbox grey).
    /// </summary>
    private static unsafe void Resample(Frame frame, float[] target, int width, int height, int fillWidth, int fillHeight, float pad)
    {
        var plane = width * height;
        var xScale = (float)frame.Width / fillWidth;
        var yScale = (float)frame.Height / fillHeight;
        fixed (byte* source = frame.Bgra)
        fixed (float* output = target)
        {
            var src = source; var dst = output;
            Parallel.For(0, height, y =>
            {
                var row = y * width;
                if (y >= fillHeight)
                {
                    for (var x = 0; x < width; x++) dst[row + x] = dst[plane + row + x] = dst[2 * plane + row + x] = pad;
                    return;
                }
                var sy = Math.Clamp((y + 0.5f) * yScale - 0.5f, 0, frame.Height - 1);
                var y0 = (int)sy; var y1 = Math.Min(y0 + 1, frame.Height - 1); var fy = sy - y0;
                var line0 = src + y0 * frame.Stride; var line1 = src + y1 * frame.Stride;
                for (var x = 0; x < width; x++)
                {
                    if (x >= fillWidth) { dst[row + x] = dst[plane + row + x] = dst[2 * plane + row + x] = pad; continue; }
                    var sx = Math.Clamp((x + 0.5f) * xScale - 0.5f, 0, frame.Width - 1);
                    var x0 = (int)sx; var x1 = Math.Min(x0 + 1, frame.Width - 1); var fx = sx - x0;
                    byte* a = line0 + x0 * 4, b = line0 + x1 * 4, c = line1 + x0 * 4, d = line1 + x1 * 4;
                    float Mix(int i) => ((a[i] * (1 - fx) + b[i] * fx) * (1 - fy) + (c[i] * (1 - fx) + d[i] * fx) * fy) / 255f;
                    dst[row + x] = Mix(2);              // R
                    dst[plane + row + x] = Mix(1);      // G
                    dst[2 * plane + row + x] = Mix(0);  // B
                }
            });
        }
    }

    private static Tag Clip(Tag tag, Frame frame)
    {
        var x = Math.Clamp(tag.X, 0, frame.Width - 1);
        var y = Math.Clamp(tag.Y, 0, frame.Height - 1);
        return tag with { X = x, Y = y, Width = Math.Max(1, Math.Min(tag.Width - (x - tag.X), frame.Width - x)), Height = Math.Max(1, Math.Min(tag.Height - (y - tag.Y), frame.Height - y)) };
    }

    /// <summary>Non-maximum suppression: the best box of any group overlapping by more than <paramref name="iou"/>.</summary>
    internal static List<Tag> Suppress(List<Tag> boxes, float iou)
    {
        var kept = new List<Tag>();
        foreach (var box in boxes.OrderByDescending(b => b.Score))
        {
            if (kept.All(k => Overlap(k, box) <= iou)) kept.Add(box);
        }
        return kept;
    }

    internal static float Overlap(Tag a, Tag b)
    {
        var w = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        var h = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
        if (w <= 0 || h <= 0) return 0;
        float inter = w * h;
        return inter / (a.Width * a.Height + b.Width * b.Height - inter);
    }

    public void Dispose()
    {
        _ui?.Dispose();
        _objects?.Dispose();
    }
}
