using Automaton.Core.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Automaton.WindowsDirector;

/// <summary>One face found in a frame.</summary>
/// <param name="Bounds">Where it is, in the original frame's pixels.</param>
/// <param name="Score">Detector confidence, 0 to 1.</param>
/// <param name="Landmarks">
/// Right eye, left eye, nose, right mouth corner, left mouth corner, in frame pixels.
/// These are what the embedding aligns on, so they matter as much as the box.
/// </param>
public sealed record DetectedFace(RectangleF Bounds, float Score, PointF[] Landmarks);

/// <summary>
/// Finds faces in a frame and turns each into an embedding that can be compared with
/// another.
///
/// Two ONNX models, run locally and never sent anywhere: YuNet to find faces, SFace to
/// describe one as 128 numbers. They live beside the camera deliberately - the machine
/// with the webcam is the only one that ever holds a face, and what crosses the wire is
/// an opaque id like "p1", never an image of a face or an embedding.
///
/// <b>What this can and cannot do, measured in the room it was built for:</b> a face at
/// the desk is around 300px across and identifies reliably - two sittings three hours
/// apart scored 0.51 against a 0.363 threshold. A face across the room is around 60px
/// with the top of the head clipped by the frame, and scores 0.14 to 0.28 against the
/// same person - it is confidently wrong. <see cref="MinimumIdentityWidth"/> is where
/// that line was drawn, and faces below it are reported as present but never identified.
/// </summary>
public sealed class FaceRecognition : IDisposable
{
    /// <summary>YuNet's fixed input. The frame is letterboxed into it, never squashed.</summary>
    private const int DetectorInput = 640;

    /// <summary>SFace's fixed input.</summary>
    private const int EmbedderInput = 112;

    /// <summary>Below this the detector's boxes are mostly furniture.</summary>
    private const float MinimumDetectionScore = 0.7f;

    /// <summary>
    /// Narrowest face, in frame pixels, that may be identified rather than merely counted.
    ///
    /// Not a guess. At 62px the embedding of a known person scored 0.14-0.28 against
    /// their own face at the desk - below the 0.363 "same person" threshold, so the room
    /// watch would have introduced its owner as a stranger every time they stood up.
    /// Being unsure is fine; being confidently wrong about who is in the room is not.
    /// </summary>
    public const int MinimumIdentityWidth = 110;

    /// <summary>
    /// Cosine similarity above which two embeddings are the same person. OpenCV's
    /// published figure for SFace, and it matched what this camera produced.
    /// </summary>
    public const float SameFaceThreshold = 0.363f;

    /// <summary>
    /// Where SFace expects the five landmarks to land in its 112x112 input. Alignment is
    /// what makes an embedding comparable across a turned head, and skipping it is the
    /// single biggest avoidable loss of accuracy in this pipeline.
    /// </summary>
    private static readonly PointF[] CanonicalLandmarks =
    [
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f)
    ];

    private readonly InferenceSession _detector;
    private readonly InferenceSession _embedder;
    private bool _disposed;

    private FaceRecognition(InferenceSession detector, InferenceSession embedder)
    {
        _detector = detector;
        _embedder = embedder;
    }

    /// <summary>
    /// Loads the models, or returns null when they are not installed.
    ///
    /// Null is an ordinary outcome, not a fault: the weights are 39MB and are not carried
    /// in the repository, so a fresh checkout simply has no face recognition until
    /// somebody puts them there. Everything else about the room watch works without it.
    /// </summary>
    /// <param name="modelDirectory">Folder holding the two .onnx files.</param>
    public static FaceRecognition? TryLoad(string modelDirectory)
    {
        AutomatonDebug.LogInfo($"FaceRecognition.TryLoad: Entry - directory='{modelDirectory}'");

        if (string.IsNullOrWhiteSpace(modelDirectory))
        {
            AutomatonDebug.LogWarning("FaceRecognition.TryLoad: Exit - no model directory");
            return null;
        }

        var detectorPath = Path.Combine(modelDirectory, "face_detection_yunet_2023mar.onnx");
        var embedderPath = Path.Combine(modelDirectory, "face_recognition_sface_2021dec.onnx");

        if (!File.Exists(detectorPath) || !File.Exists(embedderPath))
        {
            AutomatonDebug.LogInfo(
                $"FaceRecognition.TryLoad: Exit - models not installed in '{modelDirectory}'. " +
                "The room watch runs without recognising anyone.");
            return null;
        }

        InferenceSession? detector = null;
        try
        {
            detector = new InferenceSession(detectorPath);
            var embedder = new InferenceSession(embedderPath);

            AutomatonDebug.LogInfo("FaceRecognition.TryLoad: Exit - both models loaded");
            return new FaceRecognition(detector, embedder);
        }
        catch (Exception ex)
        {
            // A corrupt or half-downloaded model must not stop the client starting.
            detector?.Dispose();
            AutomatonDebug.LogError($"FaceRecognition.TryLoad: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Finds every face in the frame, largest first.</summary>
    public IReadOnlyList<DetectedFace> Detect(Image<Rgb24> frame)
    {
        AutomatonDebug.Log($"FaceRecognition.Detect: Entry - {frame?.Width ?? -1}x{frame?.Height ?? -1}");

        if (frame == null)
        {
            AutomatonDebug.LogError("FaceRecognition.Detect: Exit - frame is null");
            return [];
        }

        // Letterbox rather than squash: distorting the frame distorts the landmark
        // geometry the embedding is aligned on, which is the thing being protected here.
        var scale = Math.Min((float)DetectorInput / frame.Width, (float)DetectorInput / frame.Height);
        var scaledWidth = (int)MathF.Round(frame.Width * scale);
        var scaledHeight = (int)MathF.Round(frame.Height * scale);
        var padX = (DetectorInput - scaledWidth) / 2;
        var padY = (DetectorInput - scaledHeight) / 2;

        using var canvas = new Image<Rgb24>(DetectorInput, DetectorInput, new Rgb24(0, 0, 0));
        using (var scaled = frame.Clone(context => context.Resize(scaledWidth, scaledHeight)))
        {
            canvas.Mutate(context => context.DrawImage(scaled, new Point(padX, padY), 1f));
        }

        var tensor = new DenseTensor<float>([1, 3, DetectorInput, DetectorInput]);
        canvas.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < DetectorInput; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < DetectorInput; x++)
                {
                    // Raw 0-255 BGR. YuNet does its own normalisation.
                    tensor[0, 0, y, x] = row[x].B;
                    tensor[0, 1, y, x] = row[x].G;
                    tensor[0, 2, y, x] = row[x].R;
                }
            }
        });

        List<DetectedFace> faces;
        try
        {
            using var results = _detector.Run([NamedOnnxValue.CreateFromTensor("input", tensor)]);
            faces = DecodeFaces(results.ToDictionary(r => r.Name, r => r.AsTensor<float>().ToArray()), scale, padX, padY);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FaceRecognition.Detect: {ex.GetType().Name}: {ex.Message}");
            return [];
        }

        var kept = SuppressOverlaps(faces);
        AutomatonDebug.Log($"FaceRecognition.Detect: Exit - {kept.Count} face(s)");
        return kept;
    }

    /// <summary>
    /// Turns one detected face into an embedding, or null when it is too small to be
    /// worth identifying.
    /// </summary>
    public float[]? Embed(Image<Rgb24> frame, DetectedFace face)
    {
        if (frame == null || face == null)
        {
            AutomatonDebug.LogError("FaceRecognition.Embed: frame or face is null");
            return null;
        }

        if (face.Bounds.Width < MinimumIdentityWidth)
        {
            AutomatonDebug.Log(
                $"FaceRecognition.Embed: {face.Bounds.Width:F0}px is under the {MinimumIdentityWidth}px " +
                "identity floor, so this face is counted but not identified");
            return null;
        }

        try
        {
            using var aligned = Align(frame, face);

            var tensor = new DenseTensor<float>([1, 3, EmbedderInput, EmbedderInput]);
            aligned.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < EmbedderInput; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 0; x < EmbedderInput; x++)
                    {
                        tensor[0, 0, y, x] = row[x].B;
                        tensor[0, 1, y, x] = row[x].G;
                        tensor[0, 2, y, x] = row[x].R;
                    }
                }
            });

            using var results = _embedder.Run([NamedOnnxValue.CreateFromTensor("data", tensor)]);
            return results.First().AsTensor<float>().ToArray();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"FaceRecognition.Embed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Warps the face so its eyes and mouth sit where SFace expects them.
    ///
    /// A similarity transform derived from the two eyes: their angle gives the rotation,
    /// their separation the scale. That is what makes the same person embed to nearly the
    /// same numbers whether they are facing the camera or turned toward the window - a
    /// plain box crop leaves the model to absorb that variation, and it does not.
    /// </summary>
    private static Image<Rgb24> Align(Image<Rgb24> frame, DetectedFace face)
    {
        var rightEye = face.Landmarks[0];
        var leftEye = face.Landmarks[1];

        var canonicalRight = CanonicalLandmarks[0];
        var canonicalLeft = CanonicalLandmarks[1];

        var eyeVector = new PointF(leftEye.X - rightEye.X, leftEye.Y - rightEye.Y);
        var eyeDistance = MathF.Sqrt(eyeVector.X * eyeVector.X + eyeVector.Y * eyeVector.Y);
        if (eyeDistance < 1f)
        {
            // Landmarks on top of each other: nothing to align by. Fall back to the box,
            // which is worse but is not nothing.
            return CropToBox(frame, face);
        }

        var canonicalVector = new PointF(canonicalLeft.X - canonicalRight.X, canonicalLeft.Y - canonicalRight.Y);
        var canonicalDistance = MathF.Sqrt(canonicalVector.X * canonicalVector.X + canonicalVector.Y * canonicalVector.Y);

        var scale = canonicalDistance / eyeDistance;
        var rotation = MathF.Atan2(canonicalVector.Y, canonicalVector.X) - MathF.Atan2(eyeVector.Y, eyeVector.X);

        var eyeCentre = new PointF((rightEye.X + leftEye.X) / 2f, (rightEye.Y + leftEye.Y) / 2f);
        var canonicalCentre = new PointF(
            (canonicalRight.X + canonicalLeft.X) / 2f,
            (canonicalRight.Y + canonicalLeft.Y) / 2f);

        var builder = new AffineTransformBuilder()
            // Read bottom-up: move the eye midpoint to the origin, rotate and scale about
            // it, then put it where SFace wants it.
            .AppendTranslation(new PointF(-eyeCentre.X, -eyeCentre.Y))
            .AppendRotationRadians(rotation)
            .AppendScale(scale)
            .AppendTranslation(canonicalCentre);

        return frame.Clone(context => context
            .Transform(builder, KnownResamplers.Bicubic)
            .Resize(new ResizeOptions
            {
                Size = new Size(EmbedderInput, EmbedderInput),
                Mode = ResizeMode.Crop,
                Position = AnchorPositionMode.TopLeft
            }));
    }

    private static Image<Rgb24> CropToBox(Image<Rgb24> frame, DetectedFace face)
    {
        var margin = face.Bounds.Width * 0.1f;
        var left = (int)Math.Clamp(face.Bounds.X - margin, 0, frame.Width - 1);
        var top = (int)Math.Clamp(face.Bounds.Y - margin, 0, frame.Height - 1);
        var right = (int)Math.Clamp(face.Bounds.Right + margin, left + 1, frame.Width);
        var bottom = (int)Math.Clamp(face.Bounds.Bottom + margin, top + 1, frame.Height);

        return frame.Clone(context => context
            .Crop(new Rectangle(left, top, right - left, bottom - top))
            .Resize(EmbedderInput, EmbedderInput));
    }

    /// <summary>YuNet's anchor-free heads, at strides 8, 16 and 32.</summary>
    private static List<DetectedFace> DecodeFaces(
        Dictionary<string, float[]> outputs,
        float scale,
        int padX,
        int padY)
    {
        var faces = new List<DetectedFace>();

        foreach (var stride in (int[])[8, 16, 32])
        {
            if (!outputs.TryGetValue($"cls_{stride}", out var cls) ||
                !outputs.TryGetValue($"obj_{stride}", out var obj) ||
                !outputs.TryGetValue($"bbox_{stride}", out var box) ||
                !outputs.TryGetValue($"kps_{stride}", out var kps))
            {
                AutomatonDebug.LogWarning($"FaceRecognition.DecodeFaces: stride {stride} is missing from the outputs");
                continue;
            }

            var columns = DetectorInput / stride;

            for (var i = 0; i < cls.Length; i++)
            {
                // YuNet scores a box as the geometric mean of "is a face" and "is an
                // object", which is stricter than either alone.
                var score = MathF.Sqrt(Math.Clamp(cls[i], 0f, 1f) * Math.Clamp(obj[i], 0f, 1f));
                if (score < MinimumDetectionScore)
                {
                    continue;
                }

                var column = i % columns;
                var row = i / columns;

                var centreX = (column + box[i * 4]) * stride;
                var centreY = (row + box[i * 4 + 1]) * stride;
                var width = MathF.Exp(box[i * 4 + 2]) * stride;
                var height = MathF.Exp(box[i * 4 + 3]) * stride;

                var landmarks = new PointF[5];
                for (var point = 0; point < 5; point++)
                {
                    landmarks[point] = ToFrame(
                        (column + kps[i * 10 + point * 2]) * stride,
                        (row + kps[i * 10 + point * 2 + 1]) * stride,
                        scale,
                        padX,
                        padY);
                }

                var topLeft = ToFrame(centreX - width / 2f, centreY - height / 2f, scale, padX, padY);

                faces.Add(new DetectedFace(
                    new RectangleF(topLeft.X, topLeft.Y, width / scale, height / scale),
                    score,
                    landmarks));
            }
        }

        return faces;
    }

    /// <summary>Undoes the letterbox: detector pixels back to frame pixels.</summary>
    private static PointF ToFrame(float x, float y, float scale, int padX, int padY) =>
        new((x - padX) / scale, (y - padY) / scale);

    /// <summary>Keeps the strongest of each cluster of overlapping boxes.</summary>
    private static List<DetectedFace> SuppressOverlaps(List<DetectedFace> faces)
    {
        var kept = new List<DetectedFace>();

        foreach (var face in faces.OrderByDescending(candidate => candidate.Score))
        {
            var overlapsSomething = kept.Any(existing =>
            {
                var intersection = RectangleF.Intersect(existing.Bounds, face.Bounds);
                if (intersection.IsEmpty)
                {
                    return false;
                }

                var intersectionArea = intersection.Width * intersection.Height;
                var union = existing.Bounds.Width * existing.Bounds.Height
                            + face.Bounds.Width * face.Bounds.Height
                            - intersectionArea;
                return union > 0f && intersectionArea / union > 0.3f;
            });

            if (!overlapsSomething)
            {
                kept.Add(face);
            }
        }

        // Largest first: the nearest face is the one most likely to be identifiable, and
        // the one a caller limiting itself to a few faces should get.
        return [.. kept.OrderByDescending(face => face.Bounds.Width)];
    }

    /// <summary>Cosine similarity between two embeddings. 1 is identical, 0 unrelated.</summary>
    public static float Similarity(float[] left, float[] right)
    {
        if (left == null || right == null || left.Length == 0 || left.Length != right.Length)
        {
            AutomatonDebug.LogWarning("FaceRecognition.Similarity: the embeddings are missing or mismatched");
            return 0f;
        }

        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }

        if (leftNorm <= 0 || rightNorm <= 0)
        {
            return 0f;
        }

        return (float)(dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm)));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _detector.Dispose();
        _embedder.Dispose();
    }
}
