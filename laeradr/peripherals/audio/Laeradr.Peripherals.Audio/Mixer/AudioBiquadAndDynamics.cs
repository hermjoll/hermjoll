using Laeradr.Peripherals.Audio.Core;

namespace Laeradr.Peripherals.Audio.Mixer;

/// <summary>
/// Direct Form II Transposed biquad filter section with strict BIBO pole-stability validation
/// (SPEC-HARDWARE-AUDIO-DSP Section 3.4) and zero per-quantum heap allocations.
/// </summary>
public sealed class BiquadSection
{
    private readonly float[] _s1 = new float[AudioDspConstants.MaxChannels];
    private readonly float[] _s2 = new float[AudioDspConstants.MaxChannels];
    private BiquadCoefficients _coeffs = BiquadCoefficients.Identity;

    public BiquadCoefficients Coefficients => _coeffs;

    /// <summary>
    /// Validates strict BIBO pole stability per SPEC-HARDWARE-AUDIO-DSP Section 3.4:
    /// <c>finite(b0..a2) &amp;&amp; |a2| &lt; 0.999999f &amp;&amp; |a1| &lt; 1.0f + a2</c>.
    /// </summary>
    public static bool IsBiboStable(BiquadCoefficients c) =>
        float.IsFinite(c.B0)
        && float.IsFinite(c.B1)
        && float.IsFinite(c.B2)
        && float.IsFinite(c.A1)
        && float.IsFinite(c.A2)
        && MathF.Abs(c.A2) < 0.999999f
        && MathF.Abs(c.A1) < 1.0f + c.A2;

    /// <summary>
    /// Creates a stable 2nd-order Butterworth/RBJ low-pass biquad filter.
    /// </summary>
    public static BiquadCoefficients CreateLowPass(float cutoffHz, float q, uint sampleRateHz)
    {
        var w0 = 2.0f * MathF.PI * Math.Clamp(cutoffHz, 10.0f, (sampleRateHz * 0.45f)) / sampleRateHz;
        var cosW0 = MathF.Cos(w0);
        var sinW0 = MathF.Sin(w0);
        var alpha = sinW0 / (2.0f * MathF.Max(0.1f, q));
        var a0 = 1.0f + alpha;
        var b0 = ((1.0f - cosW0) * 0.5f) / a0;
        var b1 = (1.0f - cosW0) / a0;
        var b2 = b0;
        var a1 = (-2.0f * cosW0) / a0;
        var a2 = (1.0f - alpha) / a0;
        return new BiquadCoefficients(b0, b1, b2, a1, a2);
    }

    /// <summary>
    /// Creates a stable 2nd-order RBJ high-pass biquad filter.
    /// </summary>
    public static BiquadCoefficients CreateHighPass(float cutoffHz, float q, uint sampleRateHz)
    {
        var w0 = 2.0f * MathF.PI * Math.Clamp(cutoffHz, 10.0f, (sampleRateHz * 0.45f)) / sampleRateHz;
        var cosW0 = MathF.Cos(w0);
        var sinW0 = MathF.Sin(w0);
        var alpha = sinW0 / (2.0f * MathF.Max(0.1f, q));
        var a0 = 1.0f + alpha;
        var b0 = ((1.0f + cosW0) * 0.5f) / a0;
        var b1 = -(1.0f + cosW0) / a0;
        var b2 = b0;
        var a1 = (-2.0f * cosW0) / a0;
        var a2 = (1.0f - alpha) / a0;
        return new BiquadCoefficients(b0, b1, b2, a1, a2);
    }

    public bool TryConfigure(BiquadCoefficients coefficients)
    {
        if (!IsBiboStable(coefficients))
        {
            return false;
        }

        _coeffs = coefficients;
        return true;
    }

    public void ResetState()
    {
        Array.Clear(_s1);
        Array.Clear(_s2);
    }

    public void ProcessInPlace(float[][] planar, int channelCount, int frameCount)
    {
        ArgumentNullException.ThrowIfNull(planar);

        var b0 = _coeffs.B0;
        var b1 = _coeffs.B1;
        var b2 = _coeffs.B2;
        var a1 = _coeffs.A1;
        var a2 = _coeffs.A2;

        for (var ch = 0; ch < channelCount; ch++)
        {
            var buf = planar[ch];
            var s1 = _s1[ch];
            var s2 = _s2[ch];

            for (var f = 0; f < frameCount; f++)
            {
                var x = buf[f];
                var y = AudioSampleConverter.FlushSubnormal((b0 * x) + s1);
                var nextS1 = ((b1 * x) - (a1 * y)) + s2;
                var nextS2 = (b2 * x) - (a2 * y);
                s1 = AudioSampleConverter.FlushSubnormal(nextS1);
                s2 = AudioSampleConverter.FlushSubnormal(nextS2);
                buf[f] = y;
            }

            _s1[ch] = s1;
            _s2[ch] = s2;
        }
    }
}

/// <summary>
/// Feed-forward RMS/peak bus compressor (SPEC-HARDWARE-AUDIO-DSP Section 3.4).
/// </summary>
public sealed class BusCompressor
{
    private CompressorParams _params = CompressorParams.Default;
    private float _envelope;

    public CompressorParams Parameters => _params;

    public static bool IsValid(CompressorParams p) =>
        float.IsFinite(p.ThresholdDb)
        && float.IsFinite(p.Ratio)
        && float.IsFinite(p.AttackMs)
        && float.IsFinite(p.ReleaseMs)
        && float.IsFinite(p.MakeupDb)
        && p.ThresholdDb is >= -96.0f and <= 12.0f
        && p.Ratio is >= 1.0f and <= 100.0f
        && p.AttackMs is >= 0.0f and <= 2000.0f
        && p.ReleaseMs is >= 0.0f and <= 5000.0f
        && p.MakeupDb is >= -24.0f and <= 24.0f;

    public bool TryConfigure(CompressorParams parameters)
    {
        if (!IsValid(parameters))
        {
            return false;
        }

        _params = parameters;
        return true;
    }

    public void ResetState() => _envelope = 0.0f;

    public void ProcessInPlace(float[][] planar, int channelCount, int frameCount, uint sampleRateHz)
    {
        ArgumentNullException.ThrowIfNull(planar);

        var attackCoeff = _params.AttackMs <= 0.001f
            ? 0.0f
            : MathF.Exp(-1.0f / ((_params.AttackMs * 0.001f) * sampleRateHz));
        var releaseCoeff = _params.ReleaseMs <= 0.001f
            ? 0.0f
            : MathF.Exp(-1.0f / ((_params.ReleaseMs * 0.001f) * sampleRateHz));

        var thresholdDb = _params.ThresholdDb;
        var ratio = _params.Ratio;
        var slope = 1.0f - (1.0f / ratio);
        var makeupLinear = MathF.Pow(10.0f, _params.MakeupDb / 20.0f);
        var env = _envelope;

        for (var f = 0; f < frameCount; f++)
        {
            var detector = 0.0f;
            for (var ch = 0; ch < channelCount; ch++)
            {
                var absVal = MathF.Abs(planar[ch][f]);
                if (absVal > detector)
                {
                    detector = absVal;
                }
            }

            var coeff = detector > env ? attackCoeff : releaseCoeff;
            env = AudioSampleConverter.FlushSubnormal((coeff * env) + ((1.0f - coeff) * detector));

            var gain = makeupLinear;
            if (env > 1e-6f)
            {
                var envDb = 20.0f * MathF.Log10(env);
                if (envDb > thresholdDb)
                {
                    var gainReductionDb = slope * (envDb - thresholdDb);
                    gain = makeupLinear * MathF.Pow(10.0f, -gainReductionDb / 20.0f);
                }
            }

            for (var ch = 0; ch < channelCount; ch++)
            {
                planar[ch][f] = AudioSampleConverter.FlushSubnormal(planar[ch][f] * gain);
            }
        }

        _envelope = env;
    }
}

/// <summary>
/// Optional per-bus FX strip holding up to 4 BIBO-validated biquad sections and an optional compressor.
/// </summary>
public sealed class BusFxStrip
{
    private readonly BiquadSection[] _biquads =
    [
        new BiquadSection(),
        new BiquadSection(),
        new BiquadSection(),
        new BiquadSection(),
    ];

    private readonly BusCompressor _compressor = new();
    private int _activeBiquadCount;
    private bool _compressorEnabled;

    public int ActiveBiquadCount => _activeBiquadCount;

    public bool CompressorEnabled => _compressorEnabled;

    public bool HasActiveFx => _activeBiquadCount > 0 || _compressorEnabled;

    public bool TryConfigure(
        IReadOnlyList<BiquadCoefficients> biquads,
        bool compressorEnabled,
        CompressorParams? compressorParams)
    {
        ArgumentNullException.ThrowIfNull(biquads);

        if (biquads.Count > AudioDspConstants.MaxBiquadsPerBus)
        {
            return false;
        }

        for (var i = 0; i < biquads.Count; i++)
        {
            if (!BiquadSection.IsBiboStable(biquads[i]))
            {
                return false;
            }
        }

        if (compressorEnabled)
        {
            var p = compressorParams ?? CompressorParams.Default;
            if (!BusCompressor.IsValid(p))
            {
                return false;
            }
        }

        // All validated — commit atomically.
        _activeBiquadCount = biquads.Count;
        for (var i = 0; i < biquads.Count; i++)
        {
            _biquads[i].TryConfigure(biquads[i]);
        }

        for (var i = biquads.Count; i < _biquads.Length; i++)
        {
            _biquads[i].ResetState();
        }

        _compressorEnabled = compressorEnabled;
        if (compressorEnabled)
        {
            _compressor.TryConfigure(compressorParams ?? CompressorParams.Default);
        }
        else
        {
            _compressor.ResetState();
        }

        return true;
    }

    public void ResetState()
    {
        for (var i = 0; i < _biquads.Length; i++)
        {
            _biquads[i].ResetState();
        }

        _compressor.ResetState();
    }

    public void ProcessInPlace(float[][] planar, int channelCount, int frameCount, uint sampleRateHz)
    {
        for (var i = 0; i < _activeBiquadCount; i++)
        {
            _biquads[i].ProcessInPlace(planar, channelCount, frameCount);
        }

        if (_compressorEnabled)
        {
            _compressor.ProcessInPlace(planar, channelCount, frameCount, sampleRateHz);
        }
    }
}

/// <summary>
/// Mandatory OutputBus safety soft-limiter (SPEC-HARDWARE-AUDIO-DSP Section 3.4):
/// smooth <c>tanh</c> soft-knee saturation above <c>0.85 * ceiling</c> followed by hard clamp
/// <c>[-ceiling, +ceiling]</c>, incrementing <c>limiter_engagements</c> whenever gain reduction activates.
/// </summary>
public static class OutputSafetyLimiter
{
    public const float SoftKneeRatio = 0.85f;

    public static bool ProcessInPlace(
        float[][] planar,
        int channelCount,
        int frameCount,
        float ceilingLinear,
        ref ulong limiterEngagements)
    {
        ArgumentNullException.ThrowIfNull(planar);

        var ceiling = Math.Clamp(ceilingLinear, 0.1f, 1.0f);
        var knee = ceiling * SoftKneeRatio;
        var headroom = ceiling - knee;
        var invHeadroom = 1.0f / headroom;
        var engagedThisQuantum = false;

        for (var ch = 0; ch < channelCount; ch++)
        {
            var buf = planar[ch];
            for (var f = 0; f < frameCount; f++)
            {
                var x = AudioSampleConverter.FlushSubnormal(buf[f]);
                var absX = MathF.Abs(x);
                if (absX > knee)
                {
                    var excess = (absX - knee) * invHeadroom;
                    var limitedAbs = knee + (headroom * MathF.Tanh(excess));
                    if (limitedAbs > ceiling)
                    {
                        limitedAbs = ceiling;
                    }

                    buf[f] = MathF.CopySign(limitedAbs, x);
                    limiterEngagements++;
                    engagedThisQuantum = true;
                }
                else
                {
                    buf[f] = x;
                }
            }
        }

        return engagedThisQuantum;
    }
}
