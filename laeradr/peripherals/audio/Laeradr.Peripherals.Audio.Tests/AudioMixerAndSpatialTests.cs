using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Xunit;

namespace Laeradr.Peripherals.Audio.Tests;

public sealed class AudioMixerAndSpatialTests
{
    [Fact]
    public void Biquad_Compressor_And_SafetyLimiter_Behavior_And_Validation()
    {
        // BIBO stability checks
        var lpf = BiquadSection.CreateLowPass(500f, 0.707f, 48_000);
        var hpf = BiquadSection.CreateHighPass(2000f, 0.707f, 48_000);
        Assert.True(BiquadSection.IsBiboStable(lpf));
        Assert.True(BiquadSection.IsBiboStable(hpf));
        Assert.False(BiquadSection.IsBiboStable(new BiquadCoefficients(1f, 0f, 0f, 0f, 1.0f)));
        Assert.False(BiquadSection.IsBiboStable(new BiquadCoefficients(1f, 0f, 0f, 1.8f, 0.5f)));
        Assert.False(BiquadSection.IsBiboStable(new BiquadCoefficients(float.NaN, 0f, 0f, 0f, 0f)));

        // Low-pass attenuates 10 kHz significantly compared to 200 Hz
        var bq = new BiquadSection();
        Assert.True(bq.TryConfigure(lpf));
        Assert.Equal(lpf, bq.Coefficients);

        var lowTone = GenerateStereoSine(200f, 0.8f, 1024, 48_000);
        var highTone = GenerateStereoSine(10_000f, 0.8f, 1024, 48_000);
        bq.ProcessInPlace(lowTone, 2, 1024);
        bq.ResetState();
        bq.ProcessInPlace(highTone, 2, 1024);

        var lowRms = ComputeRms(lowTone[0], 256, 768);
        var highRms = ComputeRms(highTone[0], 256, 768);
        Assert.True(lowRms > highRms * 10.0f);

        // BusFxStrip atomic validation + compressor gain reduction
        var strip = new BusFxStrip();
        Assert.False(strip.HasActiveFx);
        Assert.False(strip.TryConfigure([lpf, lpf, lpf, lpf, lpf], false, null)); // > 4 biquads
        Assert.False(strip.TryConfigure([new BiquadCoefficients(1, 0, 0, 0, 1.05f)], false, null)); // unstable
        Assert.False(strip.TryConfigure([], true, new CompressorParams(-12f, 0.5f, 5f, 50f, 0f))); // ratio < 1

        Assert.True(strip.TryConfigure([lpf], true, new CompressorParams(-18f, 8f, 1f, 20f, 0f)));
        Assert.True(strip.HasActiveFx);
        Assert.Equal(1, strip.ActiveBiquadCount);
        Assert.True(strip.CompressorEnabled);

        var loud = GenerateStereoSine(200f, 0.9f, 512, 48_000);
        strip.ProcessInPlace(loud, 2, 512, 48_000);
        Assert.True(ComputeRms(loud[0], 256, 256) < 0.35f);
        strip.ResetState();

        // Output safety soft-limiter: soft-knee above 0.85 * ceiling, hard clamp <= ceiling
        var hot = new[] { new float[128], new float[128] };
        Array.Fill(hot[0], 3.5f);
        Array.Fill(hot[1], -2.5f);
        ulong engagements = 0;
        var engaged = OutputSafetyLimiter.ProcessInPlace(hot, 2, 128, 0.944f, ref engagements);
        Assert.True(engaged);
        Assert.Equal(256UL, engagements);
        Assert.All(hot[0], static s => Assert.InRange(s, 0.85f * 0.944f, 0.944f));
        Assert.All(hot[1], static s => Assert.InRange(s, -0.944f, -(0.85f * 0.944f)));

        // Below knee passes unmodified with 0 engagements
        var quiet = new[] { new float[64] };
        Array.Fill(quiet[0], 0.25f);
        ulong quietEng = 0;
        Assert.False(OutputSafetyLimiter.ProcessInPlace(quiet, 1, 64, 0.944f, ref quietEng));
        Assert.Equal(0UL, quietEng);
        Assert.Equal(0.25f, quiet[0][0]);
    }

    [Fact]
    public void SpatialPanner_ListenerPose_DistanceModels_Ild_Itd_And_HeadShadow()
    {
        // ListenerPose validation
        Assert.True(ListenerPose.TryCreate(SetListenerPoseRequest.Default, out var defaultPose));
        Assert.False(ListenerPose.TryCreate(new SetListenerPoseRequest(float.NaN, 0, 0, 0, 0, -1, 0, 1, 0), out _));
        Assert.False(ListenerPose.TryCreate(new SetListenerPoseRequest(0, 0, 0, 0, 0, 0, 0, 1, 0), out _)); // zero fwd
        Assert.False(ListenerPose.TryCreate(new SetListenerPoseRequest(0, 0, 0, 0, 1, 0, 0, 1, 0), out _)); // collinear fwd & up

        // SpatialSourceParams validation
        Assert.True(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, 5, 0, 0), out var rightSrc));
        Assert.False(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, float.PositiveInfinity, 0, 0), out _));
        Assert.False(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, 1, 0, 0, RefDistance: 0f), out _));
        Assert.False(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, 1, 0, 0, RefDistance: 10f, MaxDistance: 5f), out _));
        Assert.False(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, 1, 0, 0, RolloffFactor: -1f), out _));
        Assert.False(SpatialSourceParams.TryCreate(new SetSpatialSourceRequest(1, 2, 1, 0, 0, DistanceModel: (DistanceModel)9), out _));

        // Distance models
        var invParams = new SpatialSourceParams(0, 0, 0, 1f, 10f, 1f, DistanceModel.InverseClamped, 0);
        Assert.Equal(1.0f, AudioSpatialPanner.ComputeDistanceAttenuation(0.5f, invParams), precision: 4);
        Assert.Equal(0.2f, AudioSpatialPanner.ComputeDistanceAttenuation(5.0f, invParams), precision: 4);
        Assert.Equal(0.1f, AudioSpatialPanner.ComputeDistanceAttenuation(50.0f, invParams), precision: 4); // clamped to maxDist

        var linParams = invParams with { DistanceModel = DistanceModel.LinearClamped };
        Assert.Equal(1.0f, AudioSpatialPanner.ComputeDistanceAttenuation(1.0f, linParams), precision: 4);
        Assert.Equal(0.5f, AudioSpatialPanner.ComputeDistanceAttenuation(5.5f, linParams), precision: 4);
        Assert.Equal(0.0f, AudioSpatialPanner.ComputeDistanceAttenuation(10.0f, linParams), precision: 4);

        var noneParams = invParams with { DistanceModel = DistanceModel.None };
        Assert.Equal(1.0f, AudioSpatialPanner.ComputeDistanceAttenuation(100.0f, noneParams));

        // Source placed to listener's RIGHT (+X with default fwd=-Z, up=+Y => Right=+X) -> Right ear much louder
        var panner = new AudioSpatialPanner();
        var monoSrc = GenerateMonoSine(1000f, 0.8f, 128, 48_000);
        var stereoDst = new[] { new float[128], new float[128] };
        panner.MixSpatialized(monoSrc, 1, stereoDst, 2, 128, 48_000, in defaultPose, in rightSrc, 1.0f, 1.0f);

        var rmsL = ComputeRms(stereoDst[0], 0, 128);
        var rmsR = ComputeRms(stereoDst[1], 0, 128);
        Assert.True(rmsR > rmsL * 5.0f, $"Expected right ear ({rmsR}) >> left ear ({rmsL}) for source at +X.");

        // Source placed to listener's LEFT (-X) -> Left ear much louder
        panner.ResetState();
        var leftSrc = rightSrc with { X = -5f };
        Array.Clear(stereoDst[0]);
        Array.Clear(stereoDst[1]);
        panner.MixSpatialized(monoSrc, 1, stereoDst, 2, 128, 48_000, in defaultPose, in leftSrc, 1.0f, 1.0f);
        Assert.True(ComputeRms(stereoDst[0], 0, 128) > ComputeRms(stereoDst[1], 0, 128) * 5.0f);

        // Mono destination downmix path
        var monoDst = new[] { new float[128] };
        panner.MixSpatialized(monoSrc, 1, monoDst, 1, 128, 48_000, in defaultPose, in leftSrc, 1.0f, 1.0f);
        Assert.True(ComputeRms(monoDst[0], 0, 128) > 0.01f);
    }

    [Fact]
    public void MeterAnalyzer_Peaks_Rms_16BandSpectrum_And_CoalesceToPeak()
    {
        var analyzer = new AudioMeterAnalyzer(48_000);

        // Pure 1325.1 Hz sine (exact Band 9 center frequency) at 0.5 amplitude on L, 1.0 on R
        var stereo = new[] { new float[256], new float[256] };
        for (var i = 0; i < 256; i++)
        {
            var s = MathF.Sin(2.0f * MathF.PI * 1325.1f * i / 48_000.0f);
            stereo[0][i] = s * 0.5f;
            stereo[1][i] = s * 1.0f;
        }

        var evt = analyzer.Analyze(10, 1, 100, stereo, 2, 256, 48_000, includeSpectrum: true, limiterEngaged: false, busMuted: false);
        Assert.InRange(evt.PeakLTenthsMilli, (ushort)4950, (ushort)5050);
        Assert.InRange(evt.PeakRTenthsMilli, (ushort)9950, (ushort)10_050);
        Assert.False(evt.ClipAndFlags.HasFlag(AudioMeterFlags.PeakLeftClip));
        Assert.True(evt.ClipAndFlags.HasFlag(AudioMeterFlags.PeakRightClip));
        Assert.True(evt.ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid));

        // Band 9 (1325.1 Hz) should be the strongest spectrum band
        var bands = evt.SpectrumBands.AsReadOnlySpan();
        var maxBandIdx = 0;
        for (var b = 1; b < 16; b++)
        {
            if (bands[b] > bands[maxBandIdx])
            {
                maxBandIdx = b;
            }
        }

        Assert.Equal(9, maxBandIdx);
        Assert.True(bands[9] > 200);

        // Mono copies L peak/RMS into R
        var mono = new[] { stereo[0] };
        var monoEvt = analyzer.Analyze(11, 2, 101, mono, 1, 256, 48_000, includeSpectrum: false, limiterEngaged: true, busMuted: true);
        Assert.Equal(monoEvt.PeakLTenthsMilli, monoEvt.PeakRTenthsMilli);
        Assert.Equal(monoEvt.RmsLTenthsMilli, monoEvt.RmsRTenthsMilli);
        Assert.True(monoEvt.ClipAndFlags.HasFlag(AudioMeterFlags.LimiterEngaged));
        Assert.True(monoEvt.ClipAndFlags.HasFlag(AudioMeterFlags.BusMuted));
        Assert.False(monoEvt.ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid));

        // CoalesceToPeak preserves highest peak & sticky clip flags while updating latest RMS and incrementing coalesced_quanta
        var quiet = new[] { new float[256], new float[256] };
        var quietEvt = analyzer.Analyze(10, 2, 102, quiet, 2, 256, 48_000, includeSpectrum: true, limiterEngaged: false, busMuted: false);
        var coalesced = AudioMeterAnalyzer.CoalesceToPeak(in evt, in quietEvt);
        Assert.Equal(1U, coalesced.CoalescedQuanta);
        Assert.Equal(evt.PeakLTenthsMilli, coalesced.PeakLTenthsMilli);
        Assert.Equal(evt.PeakRTenthsMilli, coalesced.PeakRTenthsMilli);
        Assert.Equal(0, coalesced.RmsLTenthsMilli);
        Assert.True(coalesced.ClipAndFlags.HasFlag(AudioMeterFlags.PeakRightClip));
    }

    private static float[][] GenerateStereoSine(float freqHz, float amplitude, int frames, uint sampleRateHz)
    {
        var l = new float[frames];
        var r = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var s = MathF.Sin(2.0f * MathF.PI * freqHz * i / sampleRateHz) * amplitude;
            l[i] = s;
            r[i] = s;
        }

        return [l, r];
    }

    private static float[][] GenerateMonoSine(float freqHz, float amplitude, int frames, uint sampleRateHz)
    {
        var m = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            m[i] = MathF.Sin(2.0f * MathF.PI * freqHz * i / sampleRateHz) * amplitude;
        }

        return [m];
    }

    private static float ComputeRms(float[] samples, int offset, int count)
    {
        var sumSq = 0.0f;
        for (var i = offset; i < offset + count; i++)
        {
            sumSq += samples[i] * samples[i];
        }

        return MathF.Sqrt(sumSq / count);
    }
}
