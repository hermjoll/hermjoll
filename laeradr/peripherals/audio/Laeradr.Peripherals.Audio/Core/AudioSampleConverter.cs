using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Laeradr.Peripherals.Bus;

namespace Laeradr.Peripherals.Audio.Core;

/// <summary>
/// 64-byte-aligned audio buffer stride computation, deterministic IEEE 754 <c>f32</c> ingress
/// sanitization, and zero-allocation conversion between <see cref="SampleFormat.Float32Planar"/>,
/// <see cref="SampleFormat.Pcm16Interleaved"/>, and <see cref="SampleFormat.Pcm24In32Interleaved"/>.
/// </summary>
public static class AudioSampleConverter
{
    private const float InvPcm16Scale = 1.0f / 32768.0f;
    private const float Pcm16PosScale = 32767.0f;
    private const float Pcm16NegScale = 32768.0f;
    private const float InvPcm24Scale = 1.0f / 8388608.0f;
    private const float Pcm24PosScale = 8388607.0f;
    private const float Pcm24NegScale = 8388608.0f;

    /// <summary>
    /// Computes checked 64-byte-aligned channel stride and total required bytes per SPEC-HARDWARE-AUDIO-DSP Section 2.2.
    /// </summary>
    public static bool TryComputeBufferLayout(
        uint frameCount,
        ushort channelCount,
        SampleFormat format,
        out ulong channelStrideBytes,
        out ulong requiredBytes)
    {
        channelStrideBytes = 0;
        requiredBytes = 0;

        if (frameCount == 0
            || channelCount < AudioDspConstants.MinChannels
            || channelCount > AudioDspConstants.MaxChannels)
        {
            return false;
        }

        try
        {
            checked
            {
                switch (format)
                {
                    case SampleFormat.Float32Planar:
                        {
                            var rawChannelBytes = (ulong)frameCount * 4UL;
                            channelStrideBytes = BufferCapTable.AlignUp64(rawChannelBytes);
                            requiredBytes = channelStrideBytes * channelCount;
                            return requiredBytes > 0 && requiredBytes <= int.MaxValue - 64UL;
                        }

                    case SampleFormat.Pcm16Interleaved:
                        {
                            var rawBytes = (ulong)frameCount * channelCount * 2UL;
                            requiredBytes = BufferCapTable.AlignUp64(rawBytes);
                            return requiredBytes > 0 && requiredBytes <= int.MaxValue - 64UL;
                        }

                    case SampleFormat.Pcm24In32Interleaved:
                        {
                            var rawBytes = (ulong)frameCount * channelCount * 4UL;
                            requiredBytes = BufferCapTable.AlignUp64(rawBytes);
                            return requiredBytes > 0 && requiredBytes <= int.MaxValue - 64UL;
                        }

                    default:
                        return false;
                }
            }
        }
        catch (OverflowException)
        {
            channelStrideBytes = 0;
            requiredBytes = 0;
            return false;
        }
    }

    /// <summary>
    /// Sanitizes an ingress <c>f32</c> sample: replaces <c>NaN</c>/<c>±Inf</c> with <c>0.0f</c>
    /// (incrementing <paramref name="sanitizedCount"/>) and flushes subnormals to <c>0.0f</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SanitizeSample(float sample, ref ulong sanitizedCount)
    {
        if (!float.IsFinite(sample))
        {
            sanitizedCount++;
            return 0.0f;
        }

        if (MathF.Abs(sample) < AudioDspConstants.SubnormalThreshold)
        {
            return 0.0f;
        }

        return sample;
    }

    /// <summary>
    /// Flushes subnormal floats (<c>|x| &lt; 1.175494e-38f</c>) and non-finite values to <c>0.0f</c>
    /// for deterministic bus ingress/egress arithmetic.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FlushSubnormal(float sample)
    {
        if (!float.IsFinite(sample) || MathF.Abs(sample) < AudioDspConstants.SubnormalThreshold)
        {
            return 0.0f;
        }

        return sample;
    }

    /// <summary>
    /// Reads <paramref name="frameCount"/> frames starting at <paramref name="srcFrameOffset"/> from a
    /// <see cref="BufferCap"/> byte span into pre-allocated planar <c>f32</c> buffers with zero heap allocations.
    /// </summary>
    public static void ReadPlanarFromBuffer(
        ReadOnlySpan<byte> sourceBytes,
        SampleFormat format,
        int channelCount,
        int frameCount,
        int srcFrameOffset,
        int srcTotalFrames,
        float[][] dstPlanar,
        bool sanitize,
        out ulong sanitizedSamples)
    {
        ArgumentNullException.ThrowIfNull(dstPlanar);
        sanitizedSamples = 0;

        switch (format)
        {
            case SampleFormat.Float32Planar:
                {
                    var channelStride = (int)BufferCapTable.AlignUp64((ulong)srcTotalFrames * 4UL);
                    var frameByteStart = srcFrameOffset * 4;
                    for (var ch = 0; ch < channelCount; ch++)
                    {
                        var dst = dstPlanar[ch];
                        var baseOffset = (ch * channelStride) + frameByteStart;
                        for (var f = 0; f < frameCount; f++)
                        {
                            var raw = BinaryPrimitives.ReadSingleLittleEndian(sourceBytes.Slice(baseOffset + (f * 4), 4));
                            dst[f] = sanitize ? SanitizeSample(raw, ref sanitizedSamples) : FlushSubnormal(raw);
                        }
                    }

                    break;
                }

            case SampleFormat.Pcm16Interleaved:
                {
                    var frameStrideBytes = channelCount * 2;
                    var baseOffset = srcFrameOffset * frameStrideBytes;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var frameOffset = baseOffset + (f * frameStrideBytes);
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var raw = BinaryPrimitives.ReadInt16LittleEndian(sourceBytes.Slice(frameOffset + (ch * 2), 2));
                            var normalized = raw * InvPcm16Scale;
                            dstPlanar[ch][f] = FlushSubnormal(normalized);
                        }
                    }

                    break;
                }

            case SampleFormat.Pcm24In32Interleaved:
                {
                    var frameStrideBytes = channelCount * 4;
                    var baseOffset = srcFrameOffset * frameStrideBytes;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var frameOffset = baseOffset + (f * frameStrideBytes);
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var raw32 = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.Slice(frameOffset + (ch * 4), 4));
                            var signed24 = raw32 >> 8;
                            var normalized = signed24 * InvPcm24Scale;
                            dstPlanar[ch][f] = FlushSubnormal(normalized);
                        }
                    }

                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported sample format.");
        }
    }

    /// <summary>
    /// Writes <paramref name="frameCount"/> planar <c>f32</c> frames into a destination <see cref="BufferCap"/>
    /// byte span starting at <paramref name="dstFrameOffset"/> with zero heap allocations.
    /// </summary>
    public static void WritePlanarToBuffer(
        float[][] srcPlanar,
        int channelCount,
        int frameCount,
        Span<byte> destinationBytes,
        SampleFormat format,
        int dstFrameOffset,
        int dstTotalFrames)
    {
        ArgumentNullException.ThrowIfNull(srcPlanar);

        switch (format)
        {
            case SampleFormat.Float32Planar:
                {
                    var channelStride = (int)BufferCapTable.AlignUp64((ulong)dstTotalFrames * 4UL);
                    var frameByteStart = dstFrameOffset * 4;
                    for (var ch = 0; ch < channelCount; ch++)
                    {
                        var src = srcPlanar[ch];
                        var baseOffset = (ch * channelStride) + frameByteStart;
                        for (var f = 0; f < frameCount; f++)
                        {
                            BinaryPrimitives.WriteSingleLittleEndian(
                                destinationBytes.Slice(baseOffset + (f * 4), 4),
                                FlushSubnormal(src[f]));
                        }
                    }

                    break;
                }

            case SampleFormat.Pcm16Interleaved:
                {
                    var frameStrideBytes = channelCount * 2;
                    var baseOffset = dstFrameOffset * frameStrideBytes;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var frameOffset = baseOffset + (f * frameStrideBytes);
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var s = Math.Clamp(FlushSubnormal(srcPlanar[ch][f]), -1.0f, 1.0f);
                            var scaled = s >= 0.0f ? MathF.Round(s * Pcm16PosScale) : MathF.Round(s * Pcm16NegScale);
                            var pcm16 = (short)Math.Clamp((int)scaled, short.MinValue, short.MaxValue);
                            BinaryPrimitives.WriteInt16LittleEndian(destinationBytes.Slice(frameOffset + (ch * 2), 2), pcm16);
                        }
                    }

                    break;
                }

            case SampleFormat.Pcm24In32Interleaved:
                {
                    var frameStrideBytes = channelCount * 4;
                    var baseOffset = dstFrameOffset * frameStrideBytes;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var frameOffset = baseOffset + (f * frameStrideBytes);
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var s = Math.Clamp(FlushSubnormal(srcPlanar[ch][f]), -1.0f, 1.0f);
                            var scaled = s >= 0.0f ? MathF.Round(s * Pcm24PosScale) : MathF.Round(s * Pcm24NegScale);
                            var pcm24 = Math.Clamp((int)scaled, -8388608, 8388607);
                            // Left-justified in bits 8..31; bits 0..7 guaranteed zeroed.
                            BinaryPrimitives.WriteInt32LittleEndian(destinationBytes.Slice(frameOffset + (ch * 4), 4), pcm24 << 8);
                        }
                    }

                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported sample format.");
        }
    }
}
