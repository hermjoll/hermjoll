using Laeradr.Peripherals.Audio.Core;

namespace Laeradr.Peripherals.Audio.Mixer;

/// <summary>
/// Zero-allocation peak/RMS metering and deterministic 16-band log-frequency (<c>31.5 Hz .. 16 kHz</c>)
/// Goertzel spectrum analyzer producing exact 56-byte <see cref="AudioMeterEvent"/> records with
/// coalesce-to-peak semantics (SPEC-HARDWARE-AUDIO-DSP Section 4.2).
/// </summary>
public sealed class AudioMeterAnalyzer
{
    public const float TenthsMilliScale = 10_000.0f;
    public const float SpectrumFloorDb = -96.0f;
    public const float SpectrumDbPerStep = 96.0f / 255.0f;

    /// <summary>
    /// 16 log-spaced center frequencies spanning <c>31.5 Hz</c> to <c>16 kHz</c>.
    /// </summary>
    public static ReadOnlySpan<float> BandCenterFrequenciesHz =>
    [
        31.5f,
        47.7f,
        72.3f,
        109.5f,
        165.9f,
        251.4f,
        380.9f,
        577.1f,
        874.5f,
        1325.1f,
        2007.8f,
        3042.3f,
        4609.8f,
        6985.0f,
        10583.9f,
        16000.0f,
    ];

    private readonly float[] _goertzelCoeffs = new float[AudioDspConstants.SpectrumBandCount];
    private uint _cachedSampleRateHz;

    public AudioMeterAnalyzer(uint sampleRateHz = AudioDspConstants.DefaultSampleRateHz) =>
        EnsureSampleRate(sampleRateHz);

    public void EnsureSampleRate(uint sampleRateHz)
    {
        if (_cachedSampleRateHz == sampleRateHz)
        {
            return;
        }

        var freqs = BandCenterFrequenciesHz;
        for (var b = 0; b < AudioDspConstants.SpectrumBandCount; b++)
        {
            var clampedHz = MathF.Min(freqs[b], sampleRateHz * 0.49f);
            var omega = 2.0f * MathF.PI * clampedHz / sampleRateHz;
            _goertzelCoeffs[b] = 2.0f * MathF.Cos(omega);
        }

        _cachedSampleRateHz = sampleRateHz;
    }

    /// <summary>
    /// Computes an exact 56-byte <see cref="AudioMeterEvent"/> over <paramref name="planar"/> with zero allocations.
    /// </summary>
    public AudioMeterEvent Analyze(
        uint nodeId,
        ulong quantumSeq,
        ulong clockTicks,
        float[][] planar,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        bool includeSpectrum,
        bool limiterEngaged,
        bool busMuted)
    {
        ArgumentNullException.ThrowIfNull(planar);
        EnsureSampleRate(sampleRateHz);

        var peakL = 0.0f;
        var peakR = 0.0f;
        var sumSqL = 0.0f;
        var sumSqR = 0.0f;
        var leftChannels = 0;
        var rightChannels = 0;

        for (var ch = 0; ch < channelCount; ch++)
        {
            var buf = planar[ch];
            var isLeft = (ch & 1) == 0; // 1-based odd channels: ch 0, 2, 4, 6 -> Left; ch 1, 3, 5, 7 -> Right
            if (isLeft)
            {
                leftChannels++;
            }
            else
            {
                rightChannels++;
            }

            for (var f = 0; f < frameCount; f++)
            {
                var s = AudioSampleConverter.FlushSubnormal(buf[f]);
                var abs = MathF.Abs(s);
                var sq = s * s;
                if (isLeft)
                {
                    if (abs > peakL)
                    {
                        peakL = abs;
                    }

                    sumSqL += sq;
                }
                else
                {
                    if (abs > peakR)
                    {
                        peakR = abs;
                    }

                    sumSqR += sq;
                }
            }
        }

        var rmsL = leftChannels > 0 && frameCount > 0
            ? MathF.Sqrt(sumSqL / (leftChannels * frameCount))
            : 0.0f;
        float rmsR;
        if (channelCount == 1 || rightChannels == 0)
        {
            peakR = peakL;
            rmsR = rmsL;
        }
        else
        {
            rmsR = frameCount > 0 ? MathF.Sqrt(sumSqR / (rightChannels * frameCount)) : 0.0f;
        }

        var peakLMilli = ScaleTenthsMilli(peakL);
        var peakRMilli = ScaleTenthsMilli(peakR);
        var rmsLMilli = ScaleTenthsMilli(rmsL);
        var rmsRMilli = ScaleTenthsMilli(rmsR);

        var flags = AudioMeterFlags.None;
        if (peakLMilli >= 10_000)
        {
            flags |= AudioMeterFlags.PeakLeftClip;
        }

        if (peakRMilli >= 10_000)
        {
            flags |= AudioMeterFlags.PeakRightClip;
        }

        if (limiterEngaged)
        {
            flags |= AudioMeterFlags.LimiterEngaged;
        }

        var bands = default(SpectrumBands16);
        if (includeSpectrum)
        {
            flags |= AudioMeterFlags.SpectrumValid;
            ComputeSpectrumBands(planar, channelCount, frameCount, ref bands);
        }

        if (busMuted)
        {
            flags |= AudioMeterFlags.BusMuted;
        }

        return new AudioMeterEvent(
            quantumSeq,
            clockTicks,
            nodeId,
            coalescedQuanta: 0,
            peakLMilli,
            peakRMilli,
            rmsLMilli,
            rmsRMilli,
            flags,
            (ushort)channelCount,
            bands);
    }

    /// <summary>
    /// Applies the normative coalesce-to-peak zero-credit policy (SPEC-HARDWARE-AUDIO-DSP Section 4.2):
    /// retains maximum peaks and sticky clip/limiter flags, updates latest RMS and spectrum bands,
    /// and increments <c>coalesced_quanta</c>.
    /// </summary>
    public static AudioMeterEvent CoalesceToPeak(in AudioMeterEvent existing, in AudioMeterEvent incoming)
    {
        const AudioMeterFlags StickyFlags =
            AudioMeterFlags.PeakLeftClip | AudioMeterFlags.PeakRightClip | AudioMeterFlags.LimiterEngaged;

        var mergedFlags = (existing.ClipAndFlags & StickyFlags) | incoming.ClipAndFlags;
        var maxPeakL = Math.Max(existing.PeakLTenthsMilli, incoming.PeakLTenthsMilli);
        var maxPeakR = Math.Max(existing.PeakRTenthsMilli, incoming.PeakRTenthsMilli);

        return new AudioMeterEvent(
            incoming.QuantumSeq,
            incoming.ClockTicks,
            incoming.NodeId,
            existing.CoalescedQuanta + 1,
            maxPeakL,
            maxPeakR,
            incoming.RmsLTenthsMilli,
            incoming.RmsRTenthsMilli,
            mergedFlags,
            incoming.ChannelCount,
            incoming.SpectrumBands);
    }

    private void ComputeSpectrumBands(
        float[][] planar,
        int channelCount,
        int frameCount,
        ref SpectrumBands16 bands)
    {
        if (frameCount <= 0 || channelCount <= 0)
        {
            return;
        }

        var invCh = 1.0f / channelCount;
        var normScale = 2.0f / frameCount;
        var bandSpan = bands.AsSpan();

        for (var b = 0; b < AudioDspConstants.SpectrumBandCount; b++)
        {
            var coeff = _goertzelCoeffs[b];
            var s1 = 0.0f;
            var s2 = 0.0f;

            for (var f = 0; f < frameCount; f++)
            {
                var mono = 0.0f;
                for (var ch = 0; ch < channelCount; ch++)
                {
                    mono += planar[ch][f];
                }

                mono *= invCh;
                var s0 = mono + (coeff * s1) - s2;
                s2 = s1;
                s1 = AudioSampleConverter.FlushSubnormal(s0);
            }

            var power = (s1 * s1) + (s2 * s2) - (coeff * s1 * s2);
            if (power <= 1e-12f || !float.IsFinite(power))
            {
                bandSpan[b] = 0;
                continue;
            }

            var mag = MathF.Sqrt(power) * normScale;
            var db = 20.0f * MathF.Log10(mag);
            if (db <= SpectrumFloorDb)
            {
                bandSpan[b] = 0;
            }
            else if (db >= 0.0f)
            {
                bandSpan[b] = 255;
            }
            else
            {
                var step = (int)MathF.Round((db - SpectrumFloorDb) / SpectrumDbPerStep);
                bandSpan[b] = (byte)Math.Clamp(step, 0, 255);
            }
        }
    }

    private static ushort ScaleTenthsMilli(float linearAmplitude)
    {
        if (!float.IsFinite(linearAmplitude) || linearAmplitude <= 0.0f)
        {
            return 0;
        }

        var scaled = MathF.Round(linearAmplitude * TenthsMilliScale);
        if (scaled >= ushort.MaxValue)
        {
            return ushort.MaxValue;
        }

        return (ushort)Math.Max(0, (int)scaled);
    }
}
