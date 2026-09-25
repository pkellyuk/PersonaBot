using Automaton.Core.Services;
using Automaton.Dsp;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Automaton.Core.Voice;

/// <summary>Where live voice's vendored models are copied (Native/voice-models/README.md).</summary>
public static class VoiceModelFiles
{
    public const string SileroVad = "silero_vad.onnx";
    public const string SmartTurn = "smart-turn-v3.2-cpu.onnx";

    public static string PathOf(string file) => Path.Combine(AppContext.BaseDirectory, "voice-models", file);
}

/// <summary>
/// Silero VAD v6 (LIVEVOICE.md §2.2): the probability that a 32 ms chunk of 16 kHz audio is speech.
/// Stateful - chunks must arrive in order, and <see cref="Reset"/> starts a new stream. Each call
/// passes the previous 64 samples as context, as Silero's own wrappers do.
/// </summary>
public sealed class SileroVad : IDisposable
{
    public const int SampleRate = 16000;
    public const int ChunkSamples = 512;
    private const int ContextSamples = 64;

    private readonly InferenceSession _session;
    private readonly float[] _input = new float[ContextSamples + ChunkSamples];
    private float[] _state = new float[2 * 1 * 128];
    private readonly long[] _rate = [SampleRate];

    public SileroVad(string? modelPath = null)
    {
        var path = modelPath ?? VoiceModelFiles.PathOf(VoiceModelFiles.SileroVad);
        AutomatonDebug.Log($"[LIVEVOICE] SileroVad: loading {path}");
        var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        _session = new InferenceSession(path, options);
    }

    /// <summary>Speech probability, 0..1, for the next <see cref="ChunkSamples"/> samples.</summary>
    public float Process(ReadOnlySpan<float> chunk)
    {
        if (chunk.Length != ChunkSamples)
        {
            throw new ArgumentException($"Silero takes {ChunkSamples} samples at 16 kHz, not {chunk.Length}.", nameof(chunk));
        }

        chunk.CopyTo(_input.AsSpan(ContextSamples));
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(_input, [1, _input.Length])),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(_state, [2, 1, 128])),
            NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(_rate, [1]))
        };

        using var outputs = _session.Run(inputs);
        float probability = 0;
        foreach (var output in outputs)
        {
            if (output.Name == "output")
            {
                probability = output.AsTensor<float>().GetValue(0);
            }
            else if (output.Name == "stateN")
            {
                _state = output.AsTensor<float>().ToArray();
            }
        }

        // The last 64 samples of this call are the next call's context.
        _input.AsSpan(_input.Length - ContextSamples).CopyTo(_input);
        return probability;
    }

    public void Reset()
    {
        Array.Clear(_state);
        Array.Clear(_input);
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// Pipecat Smart Turn v3.2 (LIVEVOICE.md §2.3): the probability that the speaker has finished their
/// turn, from the audio alone - so a trailing "and…" or a thinking pause reads as unfinished.
/// Follows the reference <c>inference.py</c>: the last 8 s (front-padded with zeros), Whisper
/// features with waveform normalisation, one sigmoid output.
/// </summary>
public sealed class SmartTurnDetector : IDisposable
{
    public const int SampleRate = 16000;
    public const int WindowSamples = 8 * SampleRate;

    private readonly InferenceSession _session;
    private readonly WhisperLogMel _features = new();
    private readonly string _inputName;

    public SmartTurnDetector(string? modelPath = null)
    {
        var path = modelPath ?? VoiceModelFiles.PathOf(VoiceModelFiles.SmartTurn);
        AutomatonDebug.Log($"[LIVEVOICE] SmartTurnDetector: loading {path}");
        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        _session = new InferenceSession(path, options);
        _inputName = _session.InputMetadata.Keys.First();
    }

    /// <summary>The features the model sees for <paramref name="turnAudio"/>, exposed for checking against Python.</summary>
    public float[] Features(ReadOnlySpan<float> turnAudio) => _features.Compute(Window(turnAudio), normalise: true);

    /// <summary>Probability (0..1) that the turn in <paramref name="turnAudio"/> (16 kHz mono) is complete.</summary>
    public float Predict(ReadOnlySpan<float> turnAudio)
    {
        var features = Features(turnAudio);
        var frames = features.Length / WhisperLogMel.MelBins;
        var input = NamedOnnxValue.CreateFromTensor(_inputName, new DenseTensor<float>(features, [1, WhisperLogMel.MelBins, frames]));
        using var outputs = _session.Run([input]);
        return outputs.First().AsTensor<float>().GetValue(0);
    }

    /// <summary>The last 8 s, or the whole turn with zeros in front of it.</summary>
    internal static float[] Window(ReadOnlySpan<float> audio)
    {
        var window = new float[WindowSamples];
        if (audio.Length >= WindowSamples)
        {
            audio[^WindowSamples..].CopyTo(window);
        }
        else
        {
            audio.CopyTo(window.AsSpan(WindowSamples - audio.Length));
        }

        return window;
    }

    public void Dispose() => _session.Dispose();
}
