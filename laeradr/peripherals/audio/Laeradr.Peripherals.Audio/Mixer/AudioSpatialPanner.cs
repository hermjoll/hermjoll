using Laeradr.Peripherals.Audio.Core;

namespace Laeradr.Peripherals.Audio.Mixer;

/// <summary>
/// Validated global 3D audio listener pose with orthonormal <c>(Right, Forward, Up)</c> basis
/// (SPEC-HARDWARE-AUDIO-DSP Section 3.3).
/// </summary>
public readonly record struct ListenerPose(
    float PosX,
    float PosY,
    float PosZ,
    float RightX,
    float RightY,
    float RightZ,
    float ForwardX,
    float ForwardY,
    float ForwardZ,
    float UpX,
    float UpY,
    float UpZ)
{
    public static ListenerPose Default => new(
        0f,
        0f,
        0f,
        1f,
        0f,
        0f,
        0f,
        0f,
        -1f,
        0f,
        1f,
        0f);

    public static bool TryCreate(SetListenerPoseRequest req, out ListenerPose pose)
    {
        pose = default;
        if (!float.IsFinite(req.PosX) || !float.IsFinite(req.PosY) || !float.IsFinite(req.PosZ)
            || !float.IsFinite(req.ForwardX) || !float.IsFinite(req.ForwardY) || !float.IsFinite(req.ForwardZ)
            || !float.IsFinite(req.UpX) || !float.IsFinite(req.UpY) || !float.IsFinite(req.UpZ))
        {
            return false;
        }

        var fwdLen = MathF.Sqrt((req.ForwardX * req.ForwardX) + (req.ForwardY * req.ForwardY) + (req.ForwardZ * req.ForwardZ));
        var upLen = MathF.Sqrt((req.UpX * req.UpX) + (req.UpY * req.UpY) + (req.UpZ * req.UpZ));
        if (fwdLen < 1e-6f || upLen < 1e-6f)
        {
            return false;
        }

        var fx = req.ForwardX / fwdLen;
        var fy = req.ForwardY / fwdLen;
        var fz = req.ForwardZ / fwdLen;

        var uxRaw = req.UpX / upLen;
        var uyRaw = req.UpY / upLen;
        var uzRaw = req.UpZ / upLen;

        // Right = normalize(Forward x Up)
        var rx = (fy * uzRaw) - (fz * uyRaw);
        var ry = (fz * uxRaw) - (fx * uzRaw);
        var rz = (fx * uyRaw) - (fy * uxRaw);
        var rightLen = MathF.Sqrt((rx * rx) + (ry * ry) + (rz * rz));
        if (rightLen < 1e-6f)
        {
            return false;
        }

        rx /= rightLen;
        ry /= rightLen;
        rz /= rightLen;

        // Re-orthogonalize Up = Right x Forward
        var ux = (ry * fz) - (rz * fy);
        var uy = (rz * fx) - (rx * fz);
        var uz = (rx * fy) - (ry * fx);

        pose = new ListenerPose(req.PosX, req.PosY, req.PosZ, rx, ry, rz, fx, fy, fz, ux, uy, uz);
        return true;
    }
}

/// <summary>
/// Validated per-route 3D spatial source parameters (SPEC-HARDWARE-AUDIO-DSP Section 3.3).
/// </summary>
public readonly record struct SpatialSourceParams(
    float X,
    float Y,
    float Z,
    float RefDistance,
    float MaxDistance,
    float RolloffFactor,
    DistanceModel DistanceModel,
    ushort HrtfProfileId)
{
    public static SpatialSourceParams Default => new(0f, 0f, -1f, 1.0f, 50.0f, 1.0f, DistanceModel.InverseClamped, 0);

    public static bool TryCreate(SetSpatialSourceRequest req, out SpatialSourceParams result)
    {
        result = default;
        if (!float.IsFinite(req.X) || !float.IsFinite(req.Y) || !float.IsFinite(req.Z)
            || !float.IsFinite(req.RefDistance) || !float.IsFinite(req.MaxDistance) || !float.IsFinite(req.RolloffFactor))
        {
            return false;
        }

        if (req.RefDistance <= 0.0f || req.MaxDistance < req.RefDistance || req.RolloffFactor < 0.0f)
        {
            return false;
        }

        if (req.DistanceModel is not (DistanceModel.None or DistanceModel.InverseClamped or DistanceModel.LinearClamped))
        {
            return false;
        }

        result = new SpatialSourceParams(
            req.X,
            req.Y,
            req.Z,
            req.RefDistance,
            req.MaxDistance,
            req.RolloffFactor,
            req.DistanceModel,
            req.HrtfProfileId);
        return true;
    }
}

/// <summary>
/// Deterministic 3D spatial panner per route with distance attenuation, listener-local azimuth/elevation
/// projection, smooth ILD, contralateral 1-pole head-shadow low-pass filter, and bounded fractional ITD
/// delay line (up to ±0.65 ms) with zero per-quantum heap allocations (SPEC-HARDWARE-AUDIO-DSP Section 3.3).
/// </summary>
public sealed class AudioSpatialPanner
{
    public const float MaxItdSeconds = 0.00065f;
    private const int DelayLineSize = 128; // Power of two; > 62.4 samples @ 96 kHz for 0.65 ms max ITD
    private const int DelayLineMask = DelayLineSize - 1;

    private readonly float[] _delayLine = new float[DelayLineSize];
    private int _writeIndex;
    private float _lpLeftState;
    private float _lpRightState;
    private float _currentLeftGain = 0.70710677f;
    private float _currentRightGain = 0.70710677f;
    private float _currentItdSamples;
    private bool _initialized;

    public void ResetState()
    {
        Array.Clear(_delayLine);
        _writeIndex = 0;
        _lpLeftState = 0.0f;
        _lpRightState = 0.0f;
        _initialized = false;
    }

    /// <summary>
    /// Computes distance attenuation gain for <paramref name="distance"/> under <paramref name="source"/>.
    /// </summary>
    public static float ComputeDistanceAttenuation(float distance, SpatialSourceParams source)
    {
        var r = Math.Clamp(distance, source.RefDistance, source.MaxDistance);
        return source.DistanceModel switch
        {
            DistanceModel.None => 1.0f,
            DistanceModel.InverseClamped => source.RefDistance / (source.RefDistance + (source.RolloffFactor * (r - source.RefDistance))),
            DistanceModel.LinearClamped => source.MaxDistance <= source.RefDistance
                ? 1.0f
                : Math.Clamp(1.0f - (source.RolloffFactor * (r - source.RefDistance) / (source.MaxDistance - source.RefDistance)), 0.0f, 1.0f),
            _ => 1.0f,
        };
    }

    /// <summary>
    /// Spatializes <paramref name="srcPlanar"/> into stereo (or multi-channel L/R pair) <paramref name="dstPlanar"/>
    /// with per-sample smooth gain/ILD/ITD interpolation and zero heap allocations.
    /// </summary>
    public void MixSpatialized(
        float[][] srcPlanar,
        int srcChannels,
        float[][] dstPlanar,
        int dstChannels,
        int frameCount,
        uint sampleRateHz,
        in ListenerPose listener,
        in SpatialSourceParams source,
        float startRouteGain,
        float endRouteGain,
        int rampFramesInQuantum = -1)
    {
        ArgumentNullException.ThrowIfNull(srcPlanar);
        ArgumentNullException.ThrowIfNull(dstPlanar);

        // Compute relative displacement and listener-local projection in double precision so
        // extreme finite float coordinates (e.g. ±1e38f) never overflow to Inf/Inf = NaN.
        var dx = (double)source.X - listener.PosX;
        var dy = (double)source.Y - listener.PosY;
        var dz = (double)source.Z - listener.PosZ;
        var distD = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        var clampedDist = (float)Math.Clamp(distD, source.RefDistance, source.MaxDistance);
        var distGain = ComputeDistanceAttenuation(clampedDist, source);

        var xLocal = (dx * listener.RightX) + (dy * listener.RightY) + (dz * listener.RightZ);
        var yLocal = (dx * listener.UpX) + (dy * listener.UpY) + (dz * listener.UpZ);
        var zLocal = (dx * listener.ForwardX) + (dy * listener.ForwardY) + (dz * listener.ForwardZ);

        var horizLen = Math.Sqrt((xLocal * xLocal) + (zLocal * zLocal));
        var sinAz = horizLen > 1e-9 ? Math.Clamp(xLocal / horizLen, -1.0, 1.0) : 0.0;

        var totalLen = Math.Sqrt((horizLen * horizLen) + (yLocal * yLocal));
        var elevationCos = totalLen > 1e-9 ? Math.Clamp(horizLen / totalLen, 0.35, 1.0) : 1.0;
        var effectivePan = (float)(sinAz * elevationCos); // [-1, +1]
        if (!float.IsFinite(effectivePan))
        {
            effectivePan = 0.0f;
        }

        // Constant-power ILD pan + subtle rear darkening
        var panAngle = (effectivePan + 1.0f) * (MathF.PI * 0.25f);
        var rearFactor = zLocal < 0.0 ? 0.92f : 1.0f;
        var targetLeftGain = MathF.Cos(panAngle) * distGain * rearFactor;
        var targetRightGain = MathF.Sin(panAngle) * distGain * rearFactor;
        if (!float.IsFinite(targetLeftGain))
        {
            targetLeftGain = 0.0f;
        }

        if (!float.IsFinite(targetRightGain))
        {
            targetRightGain = 0.0f;
        }

        // Bounded fractional ITD up to ±0.65 ms (positive sinAz => source is on right => left ear delayed)
        var maxItdSamples = Math.Min(MaxItdSeconds * sampleRateHz, DelayLineSize - 4);
        var targetItdSamples = effectivePan * maxItdSamples;
        if (!float.IsFinite(targetItdSamples))
        {
            targetItdSamples = 0.0f;
        }

        // Contralateral 1-pole head-shadow low-pass filter coefficients (1.0 = bypass, lower = darker)
        var leftShadowAlpha = effectivePan > 0.0f ? 1.0f - (0.65f * effectivePan) : 1.0f;
        var rightShadowAlpha = effectivePan < 0.0f ? 1.0f - (0.65f * (-effectivePan)) : 1.0f;

        if (!_initialized)
        {
            _currentLeftGain = targetLeftGain;
            _currentRightGain = targetRightGain;
            _currentItdSamples = targetItdSamples;
            _initialized = true;
        }

        var invFrames = 1.0f / Math.Max(1, frameCount);
        var leftGainStep = (targetLeftGain - _currentLeftGain) * invFrames;
        var rightGainStep = (targetRightGain - _currentRightGain) * invFrames;
        var itdStep = (targetItdSamples - _currentItdSamples) * invFrames;

        var effectiveRampFrames = rampFramesInQuantum < 0 ? frameCount : Math.Min(rampFramesInQuantum, frameCount);
        var routeGainStep = effectiveRampFrames > 0 ? (endRouteGain - startRouteGain) / effectiveRampFrames : 0.0f;

        var invSrcCh = 1.0f / Math.Max(1, srcChannels);
        var curLeftGain = _currentLeftGain;
        var curRightGain = _currentRightGain;
        var curItd = _currentItdSamples;
        var curRouteGain = effectiveRampFrames > 0 ? startRouteGain : endRouteGain;

        var lpL = _lpLeftState;
        var lpR = _lpRightState;
        var writeIdx = _writeIndex;

        var dstL = dstPlanar[0];
        var dstR = dstChannels > 1 ? dstPlanar[1] : dstPlanar[0];

        for (var f = 0; f < frameCount; f++)
        {
            var routeGain = f < effectiveRampFrames ? curRouteGain : endRouteGain;

            // Downmix multi-channel source deterministically to mono point source
            var mono = 0.0f;
            for (var ch = 0; ch < srcChannels; ch++)
            {
                mono += srcPlanar[ch][f];
            }

            mono = AudioSampleConverter.FlushSubnormal(mono * invSrcCh * routeGain);

            // Push into fractional ITD delay line
            _delayLine[writeIdx] = mono;

            var delayL = curItd > 0.0f ? curItd : 0.0f;
            var delayR = curItd < 0.0f ? -curItd : 0.0f;

            var rawL = ReadFractionalDelay(_delayLine, writeIdx, delayL);
            var rawR = ReadFractionalDelay(_delayLine, writeIdx, delayR);

            // Apply contralateral 1-pole head-shadow low-pass filter
            lpL = AudioSampleConverter.FlushSubnormal(lpL + (leftShadowAlpha * (rawL - lpL)));
            lpR = AudioSampleConverter.FlushSubnormal(lpR + (rightShadowAlpha * (rawR - lpR)));

            var outL = AudioSampleConverter.FlushSubnormal(lpL * curLeftGain);
            var outR = AudioSampleConverter.FlushSubnormal(lpR * curRightGain);

            if (dstChannels == 1)
            {
                dstL[f] = AudioSampleConverter.FlushSubnormal(dstL[f] + ((outL + outR) * 0.5f));
            }
            else
            {
                dstL[f] = AudioSampleConverter.FlushSubnormal(dstL[f] + outL);
                dstR[f] = AudioSampleConverter.FlushSubnormal(dstR[f] + outR);
            }

            writeIdx = (writeIdx + 1) & DelayLineMask;
            curLeftGain += leftGainStep;
            curRightGain += rightGainStep;
            curItd += itdStep;
            if (f < effectiveRampFrames)
            {
                curRouteGain += routeGainStep;
            }
        }

        _writeIndex = writeIdx;
        _lpLeftState = lpL;
        _lpRightState = lpR;
        _currentLeftGain = targetLeftGain;
        _currentRightGain = targetRightGain;
        _currentItdSamples = targetItdSamples;
    }

    private static float ReadFractionalDelay(float[] ring, int writeIdx, float delaySamples)
    {
        if (delaySamples <= 0.0f)
        {
            return ring[writeIdx];
        }

        var intDelay = (int)delaySamples;
        var frac = delaySamples - intDelay;
        var idx0 = (writeIdx - intDelay) & DelayLineMask;
        var idx1 = (writeIdx - intDelay - 1) & DelayLineMask;
        var s0 = ring[idx0];
        var s1 = ring[idx1];
        return s0 + (frac * (s1 - s0));
    }
}
