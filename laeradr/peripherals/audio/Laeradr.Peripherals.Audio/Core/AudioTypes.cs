using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Laeradr.Peripherals.Bus;

namespace Laeradr.Peripherals.Audio.Core;

/// <summary>
/// Normative constants for the Audio DSP edge-tile peripheral (SPEC-HARDWARE-AUDIO-DSP).
/// </summary>
public static class AudioDspConstants
{
    public const uint SampleRate44100 = 44_100;
    public const uint DefaultSampleRateHz = 48_000;
    public const uint SampleRate96000 = 96_000;

    public const uint SampleRateMask44100 = 1U << 0;
    public const uint SampleRateMask48000 = 1U << 1;
    public const uint SampleRateMask96000 = 1U << 2;
    public const uint AllSupportedRatesMask = SampleRateMask44100 | SampleRateMask48000 | SampleRateMask96000;

    public const ushort MinQuantumFrames = 64;
    public const ushort DefaultQuantumFrames = 128;
    public const ushort MaxQuantumFrames = 1024;

    public const ushort MinChannels = 1;
    public const ushort MaxChannels = 8;

    public const byte MinQueueDepth = 2;
    public const byte DefaultQueueDepth = 4;
    public const byte MaxQueueDepth = 16;

    public const int MaxGraphDepth = 4;
    public const int MaxBiquadsPerBus = 4;
    public const int SpectrumBandCount = 16;

    public const ushort DefaultMaxInputs = 64;
    public const ushort DefaultMaxCaptures = 16;
    public const ushort DefaultMaxMixBuses = 16;
    public const ushort DefaultMaxOutputs = 16;
    public const ushort DefaultMaxTaps = 32;
    public const ushort DefaultMaxRoutes = 256;

    public const ushort MinLimiterCeilingMilli = 100;
    public const ushort DefaultLimiterCeilingMilli = 944;
    public const ushort MaxLimiterCeilingMilli = 1000;

    public const ushort DefaultRampFrames = 64;
    public const ushort MaxRampFrames = 4096;
    public const float MaxGainLinear = 4.0f;
    public const uint MaxMultiQuantumMultiplier = 8;
    public const float SubnormalThreshold = 1.175494e-38f;
    public const int UnderrunFadeFrames = 16;

    public const ulong DefaultMaxBufferBytes = 32UL * 1024 * 1024;
    public const uint DefaultMaxCredits = 512;

    public static bool IsValidSampleRate(uint sampleRateHz) =>
        sampleRateHz is SampleRate44100 or DefaultSampleRateHz or SampleRate96000;

    public static bool IsValidQuantumFrames(ushort quantumFrames) =>
        quantumFrames is 64 or 128 or 256 or 512 or 1024;
}

/// <summary>
/// Normative PCM/float sample format codes (SPEC-HARDWARE-AUDIO-DSP Section 2.1).
/// </summary>
[SuppressMessage("Design", "CA1008:Enums should have zero value", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP Section 2.1 wire codes (0x0001..0x0003).")]
public enum SampleFormat
{
    Float32Planar = 0x0001,
    Pcm16Interleaved = 0x0002,
    Pcm24In32Interleaved = 0x0003,
}

/// <summary>
/// Audio DSP feature bitmask advertised in <see cref="DeviceDescriptor.Flags"/> and <see cref="DspInfo.FeatureFlags"/>.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP bitmask naming.")]
public enum AudioDspFeatureFlags
{
    None = 0,
    SupportsCapture = 0x0001,
    SupportsSpatial3D = 0x0002,
    SupportsBusFx = 0x0004,
    SupportsPcmConversion = 0x0008,
    SupportsInlineSpectrum = 0x0010,
    SupportsHotplugEndpoints = 0x0020,
    VirtualBackend = 0x0040,
}

/// <summary>
/// Mixing graph node kinds (SPEC-HARDWARE-AUDIO-DSP Section 3.1).
/// </summary>
[SuppressMessage("Design", "CA1008:Enums should have zero value", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP Section 3.1 wire codes (1..5).")]
public enum AudioNodeKind
{
    InputStream = 1,
    CaptureStream = 2,
    MixBus = 3,
    OutputBus = 4,
    TapNode = 5,
}

/// <summary>
/// Optional creation flags passed in <see cref="CreateNodeRequest.Flags"/>.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP bitmask naming.")]
public enum AudioNodeFlags
{
    None = 0,
    MeteringOnly = 0x0001,
}

/// <summary>
/// Tap observation point on an observed audio node (SPEC-HARDWARE-AUDIO-DSP Section 3.1).
/// </summary>
public enum TapPoint
{
    PreFader = 0,
    PostFader = 1,
    PostLimiter = 2,
}

/// <summary>
/// Spatialization mode on a directed mixer route (SPEC-HARDWARE-AUDIO-DSP Section 3.2).
/// </summary>
public enum SpatialMode
{
    Direct = 0,
    Spatial3D = 1,
}

/// <summary>
/// Distance attenuation model for 3D spatial audio sources (SPEC-HARDWARE-AUDIO-DSP Section 3.3).
/// </summary>
public enum DistanceModel
{
    None = 0,
    InverseClamped = 1,
    LinearClamped = 2,
}

/// <summary>
/// Hardware/virtual audio endpoint direction.
/// </summary>
public enum AudioEndpointDirection
{
    Output = 0,
    Input = 1,
    Loopback = 2,
}

/// <summary>
/// XRun and safety telemetry kinds emitted on stream bit 3 (SPEC-HARDWARE-AUDIO-DSP Section 4.2).
/// </summary>
public enum XRunKind
{
    None = 0,
    Underrun = 1,
    Overrun = 2,
    SanitizedNaN = 3,
}

/// <summary>
/// Status flags returned in <see cref="AudioBufferResult.StatusFlags"/>.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP bitmask naming.")]
public enum AudioBufferStatusFlags
{
    None = 0,
    Underrun = 1 << 0,
    Overrun = 1 << 1,
    Sanitized = 1 << 2,
    LimiterEngaged = 1 << 3,
}

/// <summary>
/// Clip, limiter, spectrum, and mute status flags carried in <see cref="AudioMeterEvent.ClipAndFlags"/>.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HARDWARE-AUDIO-DSP bitmask naming.")]
public enum AudioMeterFlags
{
    None = 0,
    PeakLeftClip = 1 << 0,
    PeakRightClip = 1 << 1,
    LimiterEngaged = 1 << 2,
    SpectrumValid = 1 << 3,
    BusMuted = 1 << 4,
}

/// <summary>
/// Asynchronous subscription stream bitmask for <see cref="Mixer.AudioDspEdgeActor"/>.
/// </summary>
public static class AudioStreamMask
{
    public const uint QuantumTick = 1U << 0;
    public const uint Metering = 1U << 1;
    public const uint EndpointEvents = 1U << 2;
    public const uint XRunTelemetry = 1U << 3;
    public const uint All = QuantumTick | Metering | EndpointEvents | XRunTelemetry;
}

/// <summary>
/// Asynchronous pushed event tags for <see cref="Mixer.AudioDspEdgeActor"/> (SPEC-HARDWARE-AUDIO-DSP Section 4.2).
/// </summary>
public static class AudioEventTag
{
    public const ushort QuantumTick = 0x0001;
    public const ushort AudioMeterEvent = 0x0002;
    public const ushort EndpointConnected = 0x0003;
    public const ushort EndpointDisconnected = 0x0004;
    public const ushort XRunTelemetry = 0x0005;
}

/// <summary>
/// Audio DSP edge-tile command opcodes (SPEC-HARDWARE-AUDIO-DSP Section 4.1).
/// </summary>
public static class AudioDspCommand
{
    public const ulong GetDspInfo = 0x0400;
    public const ulong ListEndpoints = 0x0401;
    public const ulong ConfigureDsp = 0x0402;
    public const ulong AllocAudioBuffer = 0x0403;
    public const ulong FreeAudioBuffer = 0x0404;
    public const ulong CreateNode = 0x0405;
    public const ulong DestroyNode = 0x0406;
    public const ulong SetRoute = 0x0407;
    public const ulong RemoveRoute = 0x0408;
    public const ulong SetSpatialSource = 0x0409;
    public const ulong SetListenerPose = 0x040A;
    public const ulong SetBusFx = 0x040B;
    public const ulong SubmitInputBuffer = 0x040C;
    public const ulong PostCaptureBuffer = 0x040D;
    public const ulong PostTapBuffer = 0x040E;
    public const ulong ConfigureMetering = 0x040F;
    public const ulong GetDspStats = 0x0410;

    public const ulong Subscribe = PeripheralCommandIds.Subscribe;
    public const ulong GrantCredits = PeripheralCommandIds.GrantCredits;
    public const ulong Unsubscribe = PeripheralCommandIds.Unsubscribe;
}

/// <summary>
/// Fixed 16-byte inline spectrum band storage (<c>31.5 Hz .. 16 kHz</c>) for zero-allocation <see cref="AudioMeterEvent"/>.
/// </summary>
[InlineArray(AudioDspConstants.SpectrumBandCount)]
public struct SpectrumBands16 : IEquatable<SpectrumBands16>
{
    private byte _element0;

    public readonly ReadOnlySpan<byte> AsReadOnlySpan() =>
        System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in _element0), AudioDspConstants.SpectrumBandCount);

    public Span<byte> AsSpan() =>
        System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref _element0, AudioDspConstants.SpectrumBandCount);

    public readonly bool SequenceEqual(in SpectrumBands16 other) =>
        AsReadOnlySpan().SequenceEqual(other.AsReadOnlySpan());

    public readonly bool Equals(SpectrumBands16 other) => SequenceEqual(in other);

    public override readonly bool Equals(object? obj) => obj is SpectrumBands16 other && Equals(other);

    public override readonly int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(AsReadOnlySpan());
        return hash.ToHashCode();
    }

    public static bool operator ==(SpectrumBands16 left, SpectrumBands16 right) => left.Equals(right);

    public static bool operator !=(SpectrumBands16 left, SpectrumBands16 right) => !left.Equals(right);
}

/// <summary>
/// Audio DSP static capability &amp; configuration summary returned by <c>GetDspInfo</c> (<c>0x0400</c>).
/// </summary>
public readonly record struct DspInfo(
    uint SampleRateHz,
    ushort QuantumFrames,
    ushort MaxInputs,
    ushort MaxCaptures,
    ushort MaxMixBuses,
    ushort MaxOutputs,
    ushort MaxTaps,
    ushort MaxRoutes,
    ushort MaxQueueDepth,
    ushort SupportedFormatsMask,
    AudioDspFeatureFlags FeatureFlags,
    ushort LimiterCeilingMilli,
    ushort Reserved = 0)
{
    public const int ByteSize = 30;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"DspInfo requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], SampleRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], QuantumFrames);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], MaxInputs);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], MaxCaptures);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], MaxMixBuses);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[12..14], MaxOutputs);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[14..16], MaxTaps);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..18], MaxRoutes);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[18..20], MaxQueueDepth);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], SupportedFormatsMask);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[22..26], (uint)FeatureFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..28], LimiterCeilingMilli);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[28..30], Reserved);
    }

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DspInfo info)
    {
        if (source.Length < ByteSize)
        {
            info = default;
            return false;
        }

        info = new DspInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[14..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[18..20]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]),
            (AudioDspFeatureFlags)BinaryPrimitives.ReadUInt32LittleEndian(source[22..26]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[26..28]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[28..30]));
        return true;
    }
}

/// <summary>
/// Fixed-width 52-byte audio endpoint descriptor returned by <c>ListEndpoints</c> (<c>0x0401</c>).
/// </summary>
public readonly record struct AudioEndpointDescriptor(
    uint EndpointId,
    AudioEndpointDirection Direction,
    bool Connected,
    byte ChannelCount,
    SampleFormat DefaultFormat,
    uint SupportedRatesMask,
    uint NativeLatencyFrames,
    uint Flags,
    string Name)
{
    public const int ByteSize = 52;
    public const int NameFieldBytes = 32;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"AudioEndpointDescriptor requires at least {ByteSize} bytes.", nameof(destination));
        }

        destination[..ByteSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], EndpointId);
        destination[4] = (byte)Direction;
        destination[5] = Connected ? (byte)1 : (byte)0;
        destination[6] = ChannelCount;
        destination[7] = (byte)DefaultFormat;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], SupportedRatesMask);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], NativeLatencyFrames);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], Flags);

        if (!string.IsNullOrEmpty(Name))
        {
            var utf8 = Encoding.UTF8.GetBytes(Name);
            var copyLen = Math.Min(utf8.Length, NameFieldBytes);
            utf8.AsSpan(0, copyLen).CopyTo(destination[20..52]);
        }
    }

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AudioEndpointDescriptor descriptor)
    {
        if (source.Length < ByteSize)
        {
            descriptor = default;
            return false;
        }

        var endpointId = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var direction = (AudioEndpointDirection)source[4];
        var connected = source[5] != 0;
        var channelCount = source[6];
        var defaultFormat = (SampleFormat)source[7];
        var ratesMask = BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]);
        var latency = BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]);

        var nameSpan = source[20..52];
        var zeroIdx = nameSpan.IndexOf((byte)0);
        if (zeroIdx >= 0)
        {
            nameSpan = nameSpan[..zeroIdx];
        }

        var name = Encoding.UTF8.GetString(nameSpan);
        descriptor = new AudioEndpointDescriptor(
            endpointId,
            direction,
            connected,
            channelCount,
            defaultFormat,
            ratesMask,
            latency,
            flags,
            name);
        return true;
    }

    public static byte[] EncodeList(IReadOnlyList<AudioEndpointDescriptor> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var bytes = new byte[4 + (endpoints.Count * ByteSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), (uint)endpoints.Count);
        for (var i = 0; i < endpoints.Count; i++)
        {
            endpoints[i].WriteTo(bytes.AsSpan(4 + (i * ByteSize), ByteSize));
        }

        return bytes;
    }

    public static bool TryDecodeList(ReadOnlySpan<byte> source, out AudioEndpointDescriptor[] endpoints)
    {
        if (source.Length < 4)
        {
            endpoints = [];
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var expected = 4UL + ((ulong)count * ByteSize);
        if (count > int.MaxValue || (ulong)source.Length < expected)
        {
            endpoints = [];
            return false;
        }

        var result = new AudioEndpointDescriptor[(int)count];
        for (var i = 0; i < result.Length; i++)
        {
            if (!TryDecode(source.Slice(4 + (i * ByteSize), ByteSize), out result[i]))
            {
                endpoints = [];
                return false;
            }
        }

        endpoints = result;
        return true;
    }
}

/// <summary>
/// Configuration payload for <c>ConfigureDsp</c> (<c>0x0402</c>) request and confirmed reply.
/// </summary>
public readonly record struct DspConfig(
    uint SampleRateHz,
    ushort QuantumFrames,
    ushort LimiterCeilingMilli)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SampleRateHz);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), QuantumFrames);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), LimiterCeilingMilli);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DspConfig config)
    {
        if (source.Length < ByteSize)
        {
            config = default;
            return false;
        }

        config = new DspConfig(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>AllocAudioBuffer</c> (<c>0x0403</c>).
/// </summary>
public readonly record struct AllocAudioBufferRequest(
    uint FrameCount,
    ushort ChannelCount,
    SampleFormat SampleFormat)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), FrameCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), ChannelCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), (ushort)SampleFormat);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AllocAudioBufferRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new AllocAudioBufferRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            (SampleFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>CreateNode</c> (<c>0x0405</c>).
/// </summary>
public readonly record struct CreateNodeRequest(
    AudioNodeKind NodeKind,
    byte ChannelCount,
    SampleFormat SampleFormat,
    uint EndpointOrTargetId = 0,
    TapPoint TapPoint = TapPoint.PostFader,
    byte QueueDepth = AudioDspConstants.DefaultQueueDepth,
    AudioNodeFlags Flags = AudioNodeFlags.None)
{
    public const int ByteSize = 12;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        bytes[0] = (byte)NodeKind;
        bytes[1] = ChannelCount;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2, 2), (ushort)SampleFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), EndpointOrTargetId);
        bytes[8] = (byte)TapPoint;
        bytes[9] = QueueDepth;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), (ushort)Flags);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out CreateNodeRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new CreateNodeRequest(
            (AudioNodeKind)source[0],
            source[1],
            (SampleFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[2..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            (TapPoint)source[8],
            source[9],
            (AudioNodeFlags)BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]));
        return true;
    }
}

/// <summary>
/// Reply payload for <c>CreateNode</c> (<c>0x0405</c>).
/// </summary>
public readonly record struct AudioNodeInfo(
    uint NodeId,
    uint Generation,
    ushort EffectiveQueueDepth,
    ushort Reserved = 0)
{
    public const int ByteSize = 12;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), NodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), Generation);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), EffectiveQueueDepth);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), Reserved);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AudioNodeInfo info)
    {
        if (source.Length < ByteSize)
        {
            info = default;
            return false;
        }

        info = new AudioNodeInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>SetRoute</c> (<c>0x0407</c>).
/// </summary>
public readonly record struct SetRouteRequest(
    uint SrcNodeId,
    uint DstNodeId,
    float GainLinear = 1.0f,
    float Pan = 0.0f,
    ushort RampFrames = AudioDspConstants.DefaultRampFrames,
    SpatialMode SpatialMode = SpatialMode.Direct,
    bool Muted = false)
{
    public const int ByteSize = 20;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SrcNodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), DstNodeId);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8, 4), GainLinear);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), Pan);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), RampFrames);
        bytes[18] = (byte)SpatialMode;
        bytes[19] = Muted ? (byte)1 : (byte)0;
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SetRouteRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        var mutedRaw = source[19];
        if (mutedRaw > 1)
        {
            request = default;
            return false;
        }

        request = new SetRouteRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            (SpatialMode)source[18],
            mutedRaw != 0);
        return true;
    }
}

/// <summary>
/// Reply payload for <c>SetRoute</c> (<c>0x0407</c>).
/// </summary>
public readonly record struct RouteInfo(uint RouteId, uint Generation)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), RouteId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), Generation);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out RouteInfo info)
    {
        if (source.Length < ByteSize)
        {
            info = default;
            return false;
        }

        info = new RouteInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>RemoveRoute</c> (<c>0x0408</c>).
/// </summary>
public readonly record struct RemoveRouteRequest(
    uint SrcNodeId,
    uint DstNodeId,
    ushort RampFrames = AudioDspConstants.DefaultRampFrames,
    ushort Reserved = 0)
{
    public const int ByteSize = 12;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SrcNodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), DstNodeId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), RampFrames);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), Reserved);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out RemoveRouteRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new RemoveRouteRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>SetSpatialSource</c> (<c>0x0409</c>).
/// </summary>
public readonly record struct SetSpatialSourceRequest(
    uint SrcNodeId,
    uint DstNodeId,
    float X,
    float Y,
    float Z,
    float RefDistance = 1.0f,
    float MaxDistance = 50.0f,
    float RolloffFactor = 1.0f,
    DistanceModel DistanceModel = DistanceModel.InverseClamped,
    ushort HrtfProfileId = 0)
{
    public const int ByteSize = 36;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), SrcNodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), DstNodeId);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8, 4), X);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), Y);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(16, 4), Z);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(20, 4), RefDistance);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(24, 4), MaxDistance);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(28, 4), RolloffFactor);
        bytes[32] = (byte)DistanceModel;
        bytes[33] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34, 2), HrtfProfileId);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SetSpatialSourceRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new SetSpatialSourceRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(source[16..20]),
            BinaryPrimitives.ReadSingleLittleEndian(source[20..24]),
            BinaryPrimitives.ReadSingleLittleEndian(source[24..28]),
            BinaryPrimitives.ReadSingleLittleEndian(source[28..32]),
            (DistanceModel)source[32],
            BinaryPrimitives.ReadUInt16LittleEndian(source[34..36]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>SetListenerPose</c> (<c>0x040A</c>).
/// </summary>
public readonly record struct SetListenerPoseRequest(
    float PosX,
    float PosY,
    float PosZ,
    float ForwardX,
    float ForwardY,
    float ForwardZ,
    float UpX,
    float UpY,
    float UpZ)
{
    public const int ByteSize = 36;

    public static SetListenerPoseRequest Default => new(0f, 0f, 0f, 0f, 0f, -1f, 0f, 1f, 0f);

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0, 4), PosX);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4, 4), PosY);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8, 4), PosZ);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), ForwardX);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(16, 4), ForwardY);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(20, 4), ForwardZ);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(24, 4), UpX);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(28, 4), UpY);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(32, 4), UpZ);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SetListenerPoseRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        request = new SetListenerPoseRequest(
            BinaryPrimitives.ReadSingleLittleEndian(source[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(source[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(source[16..20]),
            BinaryPrimitives.ReadSingleLittleEndian(source[20..24]),
            BinaryPrimitives.ReadSingleLittleEndian(source[24..28]),
            BinaryPrimitives.ReadSingleLittleEndian(source[28..32]),
            BinaryPrimitives.ReadSingleLittleEndian(source[32..36]));
        return true;
    }
}

/// <summary>
/// Direct Form II Transposed biquad filter coefficients (<c>b0, b1, b2, a1, a2</c>).
/// </summary>
public readonly record struct BiquadCoefficients(
    float B0,
    float B1,
    float B2,
    float A1,
    float A2)
{
    public const int ByteSize = 20;

    public static BiquadCoefficients Identity => new(1f, 0f, 0f, 0f, 0f);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"BiquadCoefficients requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteSingleLittleEndian(destination[0..4], B0);
        BinaryPrimitives.WriteSingleLittleEndian(destination[4..8], B1);
        BinaryPrimitives.WriteSingleLittleEndian(destination[8..12], B2);
        BinaryPrimitives.WriteSingleLittleEndian(destination[12..16], A1);
        BinaryPrimitives.WriteSingleLittleEndian(destination[16..20], A2);
    }

    public static BiquadCoefficients ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"BiquadCoefficients requires at least {ByteSize} bytes.", nameof(source));
        }

        return new BiquadCoefficients(
            BinaryPrimitives.ReadSingleLittleEndian(source[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(source[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(source[16..20]));
    }
}

/// <summary>
/// Optional feed-forward bus compressor parameters for <c>SetBusFx</c> (<c>0x040B</c>).
/// </summary>
public readonly record struct CompressorParams(
    float ThresholdDb,
    float Ratio,
    float AttackMs,
    float ReleaseMs,
    float MakeupDb)
{
    public const int ByteSize = 20;

    public static CompressorParams Default => new(-12f, 4f, 5f, 50f, 0f);

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"CompressorParams requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteSingleLittleEndian(destination[0..4], ThresholdDb);
        BinaryPrimitives.WriteSingleLittleEndian(destination[4..8], Ratio);
        BinaryPrimitives.WriteSingleLittleEndian(destination[8..12], AttackMs);
        BinaryPrimitives.WriteSingleLittleEndian(destination[12..16], ReleaseMs);
        BinaryPrimitives.WriteSingleLittleEndian(destination[16..20], MakeupDb);
    }

    public static CompressorParams ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"CompressorParams requires at least {ByteSize} bytes.", nameof(source));
        }

        return new CompressorParams(
            BinaryPrimitives.ReadSingleLittleEndian(source[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(source[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(source[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(source[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(source[16..20]));
    }
}

/// <summary>
/// Request payload for <c>SetBusFx</c> (<c>0x040B</c>).
/// </summary>
public sealed record SetBusFxRequest(
    uint NodeId,
    IReadOnlyList<BiquadCoefficients> Biquads,
    bool CompressorEnabled = false,
    CompressorParams? Compressor = null)
{
    public const int HeaderByteSize = 8;

    public byte[] Encode()
    {
        var biquads = Biquads ?? [];
        var biquadCount = biquads.Count;
        var totalSize = HeaderByteSize + (biquadCount * BiquadCoefficients.ByteSize) + (CompressorEnabled ? CompressorParams.ByteSize : 0);
        var bytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), NodeId);
        bytes[4] = (byte)biquadCount;
        bytes[5] = CompressorEnabled ? (byte)1 : (byte)0;
        // Bytes 6..8 reserved (0).
        var offset = HeaderByteSize;
        for (var i = 0; i < biquadCount; i++)
        {
            biquads[i].WriteTo(bytes.AsSpan(offset, BiquadCoefficients.ByteSize));
            offset += BiquadCoefficients.ByteSize;
        }

        if (CompressorEnabled)
        {
            (Compressor ?? CompressorParams.Default).WriteTo(bytes.AsSpan(offset, CompressorParams.ByteSize));
        }

        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out SetBusFxRequest? request)
    {
        if (source.Length < HeaderByteSize)
        {
            request = null;
            return false;
        }

        var nodeId = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var biquadCount = source[4];
        var compRaw = source[5];
        if (compRaw > 1)
        {
            request = null;
            return false;
        }

        var compEnabled = compRaw != 0;
        var expected = HeaderByteSize + (biquadCount * BiquadCoefficients.ByteSize) + (compEnabled ? CompressorParams.ByteSize : 0);
        if (source.Length < expected)
        {
            request = null;
            return false;
        }

        var biquads = new BiquadCoefficients[biquadCount];
        var offset = HeaderByteSize;
        for (var i = 0; i < biquadCount; i++)
        {
            biquads[i] = BiquadCoefficients.ReadFrom(source.Slice(offset, BiquadCoefficients.ByteSize));
            offset += BiquadCoefficients.ByteSize;
        }

        CompressorParams? comp = compEnabled
            ? CompressorParams.ReadFrom(source.Slice(offset, CompressorParams.ByteSize))
            : null;
        request = new SetBusFxRequest(nodeId, biquads, compEnabled, comp);
        return true;
    }
}

/// <summary>
/// Submission payload for <c>SubmitInputBuffer</c> (<c>0x040C</c>), <c>PostCaptureBuffer</c> (<c>0x040D</c>),
/// and <c>PostTapBuffer</c> (<c>0x040E</c>).
/// </summary>
public readonly record struct AudioBufferSubmission(
    BufferCap Buffer,
    uint NodeId,
    uint FrameCount,
    ushort ChannelCount,
    SampleFormat SampleFormat,
    uint Flags = 0)
{
    public const int ByteSize = BufferCap.ByteSize + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), NodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), FrameCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(40, 2), ChannelCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(42, 2), (ushort)SampleFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44, 4), Flags);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AudioBufferSubmission submission)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            submission = default;
            return false;
        }

        submission = new AudioBufferSubmission(
            cap,
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[36..40]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[40..42]),
            (SampleFormat)BinaryPrimitives.ReadUInt16LittleEndian(source[42..44]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[44..48]));
        return true;
    }
}

/// <summary>
/// Completion record resolved via <c>Later[AudioBufferResult]</c> returning exclusive linear <see cref="BufferCap"/> ownership.
/// </summary>
public readonly record struct AudioBufferResult(
    BufferCap Buffer,
    uint NodeId,
    ulong QuantumSeq,
    ulong ClockTicks,
    uint FramesTransferred,
    uint DroppedQuanta,
    AudioBufferStatusFlags StatusFlags,
    ushort Reserved = 0)
{
    public const int ByteSize = BufferCap.ByteSize + 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        Buffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), NodeId);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(36, 8), QuantumSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(44, 8), ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52, 4), FramesTransferred);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56, 4), DroppedQuanta);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(60, 2), (ushort)StatusFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(62, 2), Reserved);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AudioBufferResult result)
    {
        if (source.Length < ByteSize || !BufferCap.TryReadFrom(source, out var cap))
        {
            result = default;
            return false;
        }

        result = new AudioBufferResult(
            cap,
            BinaryPrimitives.ReadUInt32LittleEndian(source[32..36]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[36..44]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[44..52]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[52..56]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[56..60]),
            (AudioBufferStatusFlags)BinaryPrimitives.ReadUInt16LittleEndian(source[60..62]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[62..64]));
        return true;
    }
}

/// <summary>
/// Request payload for <c>ConfigureMetering</c> (<c>0x040F</c>).
/// </summary>
public readonly record struct ConfigureMeteringRequest(
    uint NodeId,
    ushort IntervalQuanta,
    bool IncludeSpectrum = true,
    byte Reserved = 0)
{
    public const int ByteSize = 8;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), NodeId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), IntervalQuanta);
        bytes[6] = IncludeSpectrum ? (byte)1 : (byte)0;
        bytes[7] = Reserved;
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out ConfigureMeteringRequest request)
    {
        if (source.Length < ByteSize)
        {
            request = default;
            return false;
        }

        var spectrumRaw = source[6];
        if (spectrumRaw > 1)
        {
            request = default;
            return false;
        }

        request = new ConfigureMeteringRequest(
            BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]),
            spectrumRaw != 0,
            source[7]);
        return true;
    }
}

/// <summary>
/// Monotonic DSP runtime statistics returned by <c>GetDspStats</c> (<c>0x0410</c>).
/// </summary>
public readonly record struct DspStats(
    ulong QuantaProcessed,
    ulong SamplesProcessed,
    ulong UnderrunCount,
    ulong OverrunCount,
    ulong SanitizedSamples,
    ulong LimiterEngagements,
    uint ActiveNodes,
    uint ActiveRoutes)
{
    public const int ByteSize = 56;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), QuantaProcessed);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), SamplesProcessed);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), UnderrunCount);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), OverrunCount);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), SanitizedSamples);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), LimiterEngagements);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48, 4), ActiveNodes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52, 4), ActiveRoutes);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DspStats stats)
    {
        if (source.Length < ByteSize)
        {
            stats = default;
            return false;
        }

        stats = new DspStats(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[32..40]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[40..48]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[48..52]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[52..56]));
        return true;
    }
}

/// <summary>
/// 32-byte <c>QuantumTick</c> event pushed on Stream Bit 0 (<c>0x0001</c>).
/// </summary>
public readonly record struct QuantumTickEvent(
    ulong QuantumSeq,
    ulong SampleFrameIndex,
    ulong ClockTicks,
    uint CoalescedQuanta,
    uint ActiveRoutes)
{
    public const int ByteSize = 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"QuantumTickEvent requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], QuantumSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], SampleFrameIndex);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..28], CoalescedQuanta);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[28..32], ActiveRoutes);
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out QuantumTickEvent evt)
    {
        if (source.Length < ByteSize)
        {
            evt = default;
            return false;
        }

        evt = new QuantumTickEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[28..32]));
        return true;
    }
}

/// <summary>
/// Exact 56-byte inline metering &amp; 16-band spectrum event pushed on Stream Bit 1 (<c>0x0002</c>,
/// SPEC-HARDWARE-AUDIO-DSP Section 4.2).
/// </summary>
public readonly struct AudioMeterEvent : IEquatable<AudioMeterEvent>
{
    public const int ByteSize = 56;

    public AudioMeterEvent(
        ulong quantumSeq,
        ulong clockTicks,
        uint nodeId,
        uint coalescedQuanta,
        ushort peakLTenthsMilli,
        ushort peakRTenthsMilli,
        ushort rmsLTenthsMilli,
        ushort rmsRTenthsMilli,
        AudioMeterFlags clipAndFlags,
        ushort channelCount,
        SpectrumBands16 spectrumBands,
        uint reserved = 0)
    {
        QuantumSeq = quantumSeq;
        ClockTicks = clockTicks;
        NodeId = nodeId;
        CoalescedQuanta = coalescedQuanta;
        PeakLTenthsMilli = peakLTenthsMilli;
        PeakRTenthsMilli = peakRTenthsMilli;
        RmsLTenthsMilli = rmsLTenthsMilli;
        RmsRTenthsMilli = rmsRTenthsMilli;
        ClipAndFlags = clipAndFlags;
        ChannelCount = channelCount;
        SpectrumBands = spectrumBands;
        Reserved = reserved;
    }

    public ulong QuantumSeq { get; }

    public ulong ClockTicks { get; }

    public uint NodeId { get; }

    public uint CoalescedQuanta { get; }

    public ushort PeakLTenthsMilli { get; }

    public ushort PeakRTenthsMilli { get; }

    public ushort RmsLTenthsMilli { get; }

    public ushort RmsRTenthsMilli { get; }

    public AudioMeterFlags ClipAndFlags { get; }

    public ushort ChannelCount { get; }

    public SpectrumBands16 SpectrumBands { get; }

    public uint Reserved { get; }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"AudioMeterEvent requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], QuantumSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], NodeId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], CoalescedQuanta);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[24..26], PeakLTenthsMilli);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..28], PeakRTenthsMilli);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[28..30], RmsLTenthsMilli);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..32], RmsRTenthsMilli);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[32..34], (ushort)ClipAndFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[34..36], ChannelCount);
        if (ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid))
        {
            SpectrumBands.AsReadOnlySpan().CopyTo(destination[36..52]);
        }
        else
        {
            destination[36..52].Clear();
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[52..56], 0U);
    }

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out AudioMeterEvent evt)
    {
        if (source.Length < ByteSize)
        {
            evt = default;
            return false;
        }

        var bands = default(SpectrumBands16);
        source[36..52].CopyTo(bands.AsSpan());
        evt = new AudioMeterEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[24..26]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[26..28]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[28..30]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[30..32]),
            (AudioMeterFlags)BinaryPrimitives.ReadUInt16LittleEndian(source[32..34]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[34..36]),
            bands,
            BinaryPrimitives.ReadUInt32LittleEndian(source[52..56]));
        return true;
    }

    public bool Equals(AudioMeterEvent other) =>
        QuantumSeq == other.QuantumSeq
        && ClockTicks == other.ClockTicks
        && NodeId == other.NodeId
        && CoalescedQuanta == other.CoalescedQuanta
        && PeakLTenthsMilli == other.PeakLTenthsMilli
        && PeakRTenthsMilli == other.PeakRTenthsMilli
        && RmsLTenthsMilli == other.RmsLTenthsMilli
        && RmsRTenthsMilli == other.RmsRTenthsMilli
        && ClipAndFlags == other.ClipAndFlags
        && ChannelCount == other.ChannelCount
        && Reserved == other.Reserved
        && SpectrumBands.SequenceEqual(other.SpectrumBands);

    public override bool Equals(object? obj) => obj is AudioMeterEvent other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(QuantumSeq, ClockTicks, NodeId, CoalescedQuanta, PeakLTenthsMilli, PeakRTenthsMilli, ClipAndFlags, ChannelCount);

    public static bool operator ==(AudioMeterEvent left, AudioMeterEvent right) => left.Equals(right);

    public static bool operator !=(AudioMeterEvent left, AudioMeterEvent right) => !left.Equals(right);
}

/// <summary>
/// 64-byte <c>EndpointConnected</c> event pushed on Stream Bit 2 (<c>0x0003</c>).
/// </summary>
public readonly record struct EndpointConnectedEvent(
    ulong ClockTicks,
    AudioEndpointDescriptor Endpoint)
{
    public const int ByteSize = 64;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ClockTicks);
        Endpoint.WriteTo(bytes.AsSpan(8, AudioEndpointDescriptor.ByteSize));
        // Bytes 60..64 reserved (0).
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out EndpointConnectedEvent evt)
    {
        if (source.Length < ByteSize
            || !AudioEndpointDescriptor.TryDecode(source.Slice(8, AudioEndpointDescriptor.ByteSize), out var endpoint))
        {
            evt = default;
            return false;
        }

        evt = new EndpointConnectedEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            endpoint);
        return true;
    }
}

/// <summary>
/// 24-byte <c>EndpointDisconnected</c> event pushed on Stream Bit 2 (<c>0x0004</c>).
/// </summary>
public readonly record struct EndpointDisconnectedEvent(
    ulong ClockTicks,
    uint EndpointId,
    ushort Reason,
    uint ActiveStreamsAffected,
    ushort Reserved = 0,
    uint Pad = 0)
{
    public const int ByteSize = 24;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), EndpointId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), Reason);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14, 2), Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), ActiveStreamsAffected);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), Pad);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out EndpointDisconnectedEvent evt)
    {
        if (source.Length < ByteSize)
        {
            evt = default;
            return false;
        }

        evt = new EndpointDisconnectedEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[14..16]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]));
        return true;
    }
}

/// <summary>
/// 32-byte <c>XRunTelemetry</c> event pushed on Stream Bit 3 (<c>0x0005</c>).
/// </summary>
public readonly record struct XRunTelemetryEvent(
    ulong QuantumSeq,
    ulong ClockTicks,
    uint NodeId,
    XRunKind XRunKind,
    ulong AccumulatedCount,
    ushort Reserved = 0)
{
    public const int ByteSize = 32;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), QuantumSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), ClockTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), NodeId);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20, 2), (ushort)XRunKind);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22, 2), Reserved);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), AccumulatedCount);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out XRunTelemetryEvent evt)
    {
        if (source.Length < ByteSize)
        {
            evt = default;
            return false;
        }

        evt = new XRunTelemetryEvent(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]),
            (XRunKind)BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[22..24]));
        return true;
    }
}
