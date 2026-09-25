using System.Numerics;
using System.Runtime.CompilerServices;

namespace Automaton.Dsp;

/// <summary>
/// Whisper's 80-bin log-mel spectrogram, as HuggingFace's <c>WhisperFeatureExtractor</c> computes it
/// (LIVEVOICE.md §2.3; Smart Turn is a Whisper-Tiny encoder and was trained on exactly these features):
/// <list type="bullet">
/// <item>16 kHz audio, a 400-point periodic Hann window, hop 160, centred frames with reflect padding;</item>
/// <item>power spectrum through 80 Slaney-normalised, Slaney-scale mel filters over 0-8000 Hz;</item>
/// <item>log10 with a 1e-10 floor, the last frame dropped, clamped to (max - 8), then (x + 4) / 4.</item>
/// </list>
/// With <c>do_normalize</c>, the waveform is first scaled to zero mean and unit variance
/// (<c>zero_mean_unit_var_norm</c>, epsilon 1e-7). Output is [mel, frame], row-major.
/// </summary>
public sealed class WhisperLogMel
{
    public const int SampleRate = 16000;
    public const int FftSize = 400;
    public const int HopLength = 160;
    public const int MelBins = 80;
    private const int FrequencyBins = FftSize / 2 + 1;

    private readonly float[] _window;
    private readonly float[,] _melFilters;

    // A mixed-radix FFT for exactly 400 points with every twiddle precomputed and no allocation per
    // call: ~7k complex multiply-adds a frame, where a DFT by tables was ~160k (and ~290 ms for 8 s).
    private readonly Fft400 _fft = new();
    private readonly Complex[] _spectrum = new Complex[FftSize];

    // Each mel filter is non-zero over a few bins only.
    private readonly int[] _melFirst;
    private readonly int[] _melLast;

    public WhisperLogMel()
    {
        _window = new float[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            // Periodic Hann: numpy.hanning(401)[:-1], as transformers' window_function(400, "hann").
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize));
        }

        _melFilters = BuildMelFilters();
        _melFirst = new int[MelBins];
        _melLast = new int[MelBins];
        for (var m = 0; m < MelBins; m++)
        {
            _melFirst[m] = FrequencyBins;
            _melLast[m] = -1;
            for (var k = 0; k < FrequencyBins; k++)
            {
                if (_melFilters[m, k] != 0)
                {
                    _melFirst[m] = Math.Min(_melFirst[m], k);
                    _melLast[m] = k;
                }
            }
        }

    }

    /// <summary>Frames produced for <paramref name="samples"/> samples: 1 + samples / hop, less the dropped last one.</summary>
    public static int FrameCount(int samples) => samples / HopLength;

    /// <summary>
    /// The features for <paramref name="audio"/> (16 kHz mono), as a [80 x frames] array flattened
    /// row by row - the layout of Whisper's <c>input_features[0]</c>.
    /// </summary>
    // Fully optimised from the first call, and in Debug builds too: the app runs from bin\Debug, and
    // unoptimised this takes ~100 ms per 8 s window, against ~15 ms optimised - at every pause.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float[] Compute(ReadOnlySpan<float> audio, bool normalise)
    {
        var samples = audio.ToArray();
        if (normalise)
        {
            ZeroMeanUnitVariance(samples);
        }

        var frames = FrameCount(samples.Length);
        var output = new float[MelBins * frames];
        var power = new double[FrequencyBins];
        var windowed = new Complex[FftSize];
        var pad = FftSize / 2;

        for (var frame = 0; frame < frames; frame++)
        {
            var start = frame * HopLength - pad;
            for (var i = 0; i < FftSize; i++)
            {
                windowed[i] = new Complex((double)Reflect(samples, start + i) * _window[i], 0);
            }

            _fft.Forward(windowed, _spectrum);
            for (var k = 0; k < FrequencyBins; k++)
            {
                var bin = _spectrum[k];
                power[k] = bin.Real * bin.Real + bin.Imaginary * bin.Imaginary;
            }

            for (var m = 0; m < MelBins; m++)
            {
                double energy = 0;
                for (var k = _melFirst[m]; k <= _melLast[m]; k++)
                {
                    energy += _melFilters[m, k] * power[k];
                }

                output[m * frames + frame] = (float)Math.Log10(Math.Max(energy, 1e-10));
            }
        }

        var max = output.Length == 0 ? 0f : output.Max();
        var floor = max - 8f;
        for (var i = 0; i < output.Length; i++)
        {
            output[i] = (Math.Max(output[i], floor) + 4f) / 4f;
        }

        return output;
    }

    /// <summary>numpy's reflect padding: index -1 is sample 1, index n is sample n - 2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Reflect(float[] samples, int index)
    {
        var n = samples.Length;
        if (n == 1)
        {
            return samples[0];
        }

        while (index < 0 || index >= n)
        {
            index = index < 0 ? -index : 2 * (n - 1) - index;
        }

        return samples[index];
    }

    private static void ZeroMeanUnitVariance(float[] samples)
    {
        if (samples.Length == 0)
        {
            return;
        }

        double mean = 0;
        foreach (var s in samples)
        {
            mean += s;
        }

        mean /= samples.Length;
        double variance = 0;
        foreach (var s in samples)
        {
            variance += (s - mean) * (s - mean);
        }

        variance /= samples.Length;
        var scale = 1.0 / Math.Sqrt(variance + 1e-7);
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((samples[i] - mean) * scale);
        }
    }

    /// <summary>transformers' mel_filter_bank(201, 80, 0, 8000, 16000, norm="slaney", mel_scale="slaney").</summary>
    private static float[,] BuildMelFilters()
    {
        var filters = new float[MelBins, FrequencyBins];
        var melMin = HertzToMel(0);
        var melMax = HertzToMel(SampleRate / 2.0);
        var points = new double[MelBins + 2];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = MelToHertz(melMin + (melMax - melMin) * i / (MelBins + 1));
        }

        for (var m = 0; m < MelBins; m++)
        {
            var lower = points[m];
            var centre = points[m + 1];
            var upper = points[m + 2];
            var enorm = 2.0 / (upper - lower);
            for (var k = 0; k < FrequencyBins; k++)
            {
                var hz = k * (SampleRate / 2.0) / (FrequencyBins - 1);
                var down = (hz - lower) / (centre - lower);
                var up = (upper - hz) / (upper - centre);
                filters[m, k] = (float)(Math.Max(0, Math.Min(down, up)) * enorm);
            }
        }

        return filters;
    }

    // Slaney mel scale: linear below 1 kHz, logarithmic above.
    private const double MinLogHertz = 1000.0;
    private const double MinLogMel = 15.0;
    private static readonly double LogStep = 27.0 / Math.Log(6.4);

    private static double HertzToMel(double hz) =>
        hz < MinLogHertz ? 3.0 * hz / 200.0 : MinLogMel + Math.Log(hz / MinLogHertz) * LogStep;

    private static double MelToHertz(double mel) =>
        mel < MinLogMel ? 200.0 * mel / 3.0 : MinLogHertz * Math.Exp((mel - MinLogMel) / LogStep);

    /// <summary>
    /// Decimation-in-time FFT for 400 = 2*2*2*2*5*5 points, in double (Smart Turn is sensitive to
    /// the quiet bins, where float loses enough precision after the log to move its verdict by
    /// 0.03). Each level has its twiddles, radix roots and a work buffer made once, so a frame
    /// allocates nothing. Not thread-safe; one per <see cref="WhisperLogMel"/>.
    /// </summary>
    private sealed class Fft400
    {
        private sealed class Level
        {
            public int Size;
            public int Radix;
            public int Sub;
            public Complex[] Twiddles = [];
            public Complex[] Roots = [];
            public Complex[] Gathered = [];
            public Complex[] Work = [];
        }

        private readonly Level[] _levels;

        public Fft400()
        {
            var levels = new List<Level>();
            var n = FftSize;
            foreach (var radix in new[] { 2, 2, 2, 2, 5, 5 })
            {
                var level = new Level { Size = n, Radix = radix, Sub = n / radix };
                level.Twiddles = new Complex[radix * level.Sub];
                for (var r = 0; r < radix; r++)
                {
                    for (var k = 0; k < level.Sub; k++)
                    {
                        level.Twiddles[r * level.Sub + k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * r * k / n);
                    }
                }

                level.Roots = new Complex[radix * radix];
                for (var q = 0; q < radix; q++)
                {
                    for (var r = 0; r < radix; r++)
                    {
                        level.Roots[q * radix + r] = Complex.FromPolarCoordinates(1, -2 * Math.PI * r * q / radix);
                    }
                }

                level.Gathered = new Complex[radix];
                level.Work = new Complex[n];
                levels.Add(level);
                n /= radix;
            }

            if (n != 1)
            {
                throw new InvalidOperationException("The FFT plan does not factor 400.");
            }

            _levels = levels.ToArray();
        }

        public void Forward(Complex[] input, Complex[] output) => Transform(input, 0, 1, 0, output, 0);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Transform(Complex[] input, int offset, int stride, int depth, Complex[] output, int outOffset)
        {
            if (depth == _levels.Length)
            {
                output[outOffset] = input[offset];
                return;
            }

            var level = _levels[depth];
            var radix = level.Radix;
            var m = level.Sub;
            for (var r = 0; r < radix; r++)
            {
                Transform(input, offset + r * stride, stride * radix, depth + 1, output, outOffset + r * m);
            }

            // Several sub-transforms at a level share its work buffer, but never at the same time:
            // each finishes (and copies out) before the next begins.
            var work = level.Work;
            var gathered = level.Gathered;
            for (var k = 0; k < m; k++)
            {
                for (var r = 0; r < radix; r++)
                {
                    gathered[r] = output[outOffset + r * m + k] * level.Twiddles[r * m + k];
                }

                for (var q = 0; q < radix; q++)
                {
                    var sum = Complex.Zero;
                    var roots = q * radix;
                    for (var r = 0; r < radix; r++)
                    {
                        sum += gathered[r] * level.Roots[roots + r];
                    }

                    work[q * m + k] = sum;
                }
            }

            Array.Copy(work, 0, output, outOffset, level.Size);
        }
    }
}
