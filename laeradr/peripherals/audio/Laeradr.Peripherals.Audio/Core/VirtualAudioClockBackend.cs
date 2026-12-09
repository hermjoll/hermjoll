using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Laeradr.Peripherals.Audio.Core;

/// <summary>
/// Synthetic capture generator modes supported by <see cref="VirtualAudioClockBackend"/>.
/// </summary>
public enum CaptureGeneratorMode
{
    Silence = 0,
    Sine = 1,
    Chirp = 2,
    PrngNoise = 3,
    PreloadedBuffer = 4,
    Loopback = 5,
}

/// <summary>
/// Configuration for a synthetic capture endpoint in <see cref="VirtualAudioClockBackend"/>.
/// </summary>
public sealed class CaptureGeneratorConfig
{
    public CaptureGeneratorMode Mode { get; set; } = CaptureGeneratorMode.Silence;

    public float FrequencyHz { get; set; } = 440.0f;

    public float EndFrequencyHz { get; set; } = 1760.0f;

    public uint ChirpDurationFrames { get; set; } = 48_000;

    public float Amplitude { get; set; } = 0.5f;

    public ulong PrngSeed { get; set; } = 0x9E37_79B9_7F4A_7C15UL;

    public uint LoopbackSourceOutputEndpointId { get; set; } = VirtualAudioClockBackend.DefaultOutputEndpointId;

    public bool LoopPreloadedBuffer { get; set; } = true;
}

/// <summary>
/// 100% headless, deterministic virtual audio backend (SPEC-HARDWARE-AUDIO-DSP Section 5).
/// Supports synthetic capture generators (silence, sine, chirp, deterministic PRNG noise, pre-loaded buffer),
/// virtual output-to-input loopback, optional debug WAV export, and zero-allocation quantum I/O.
/// </summary>
public sealed class VirtualAudioClockBackend : IAudioHostBackend
{
    public const uint DefaultOutputEndpointId = 1;
    public const uint DefaultInputEndpointId = 2;
    public const uint DefaultLoopbackEndpointId = 3;

    private sealed class EndpointSlot
    {
        public EndpointSlot(AudioEndpointDescriptor descriptor, CaptureGeneratorConfig? generator = null)
        {
            Descriptor = descriptor;
            Generator = generator ?? new CaptureGeneratorConfig();
            PrngState = Generator.PrngSeed == 0 ? 0x9E37_79B9_7F4A_7C15UL : Generator.PrngSeed;
            LastQuantumBuffer = CreatePlanar(AudioDspConstants.MaxChannels, AudioDspConstants.MaxQuantumFrames);
        }

        public AudioEndpointDescriptor Descriptor { get; set; }

        public CaptureGeneratorConfig Generator { get; set; }

        public ulong SampleCursor { get; set; }

        public ulong PrngState { get; set; }

        public float[][]? PreloadedPlanar { get; set; }

        public int PreloadedFrames { get; set; }

        public int PreloadedCursor { get; set; }

        public float[][] LastQuantumBuffer { get; }

        public int LastQuantumChannels { get; set; }

        public int LastQuantumFrames { get; set; }

        public bool RecordOutputHistory { get; set; }

        public List<float[]>? RecordedChunks { get; set; }
    }

    private readonly Dictionary<uint, EndpointSlot> _endpoints = [];
    private readonly List<AudioEndpointDescriptor> _descriptorCache = [];
    private bool _descriptorCacheDirty = true;

    public VirtualAudioClockBackend(bool createDefaultEndpoints = true)
    {
        if (createDefaultEndpoints)
        {
            AddEndpoint(new AudioEndpointDescriptor(
                DefaultOutputEndpointId,
                AudioEndpointDirection.Output,
                Connected: true,
                ChannelCount: 2,
                DefaultFormat: SampleFormat.Float32Planar,
                SupportedRatesMask: AudioDspConstants.AllSupportedRatesMask,
                NativeLatencyFrames: AudioDspConstants.DefaultQuantumFrames,
                Flags: 0,
                Name: "VirtualDAC0"));

            AddEndpoint(
                new AudioEndpointDescriptor(
                    DefaultInputEndpointId,
                    AudioEndpointDirection.Input,
                    Connected: true,
                    ChannelCount: 2,
                    DefaultFormat: SampleFormat.Float32Planar,
                    SupportedRatesMask: AudioDspConstants.AllSupportedRatesMask,
                    NativeLatencyFrames: AudioDspConstants.DefaultQuantumFrames,
                    Flags: 0,
                    Name: "VirtualMic0"),
                new CaptureGeneratorConfig { Mode = CaptureGeneratorMode.Silence });

            AddEndpoint(
                new AudioEndpointDescriptor(
                    DefaultLoopbackEndpointId,
                    AudioEndpointDirection.Loopback,
                    Connected: true,
                    ChannelCount: 2,
                    DefaultFormat: SampleFormat.Float32Planar,
                    SupportedRatesMask: AudioDspConstants.AllSupportedRatesMask,
                    NativeLatencyFrames: AudioDspConstants.DefaultQuantumFrames,
                    Flags: 0,
                    Name: "VirtualLoopback0"),
                new CaptureGeneratorConfig
                {
                    Mode = CaptureGeneratorMode.Loopback,
                    LoopbackSourceOutputEndpointId = DefaultOutputEndpointId,
                });
        }
    }

    public bool IsVirtualBackend => true;

    public void AddEndpoint(AudioEndpointDescriptor descriptor, CaptureGeneratorConfig? generator = null)
    {
        _endpoints[descriptor.EndpointId] = new EndpointSlot(descriptor, generator);
        _descriptorCacheDirty = true;
    }

    public bool SetEndpointConnected(uint endpointId, bool connected, out AudioEndpointDescriptor updated)
    {
        if (!_endpoints.TryGetValue(endpointId, out var slot))
        {
            updated = default;
            return false;
        }

        slot.Descriptor = slot.Descriptor with { Connected = connected };
        updated = slot.Descriptor;
        _descriptorCacheDirty = true;
        return true;
    }

    public bool TrySetEndpointConnected(uint endpointId, bool connected, out AudioEndpointDescriptor updated) =>
        SetEndpointConnected(endpointId, connected, out updated);

    public void ConfigureCaptureGenerator(uint endpointId, CaptureGeneratorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!_endpoints.TryGetValue(endpointId, out var slot))
        {
            throw new ArgumentException($"Unknown endpoint {endpointId}.", nameof(endpointId));
        }

        slot.Generator = config;
        slot.SampleCursor = 0;
        slot.PrngState = config.PrngSeed == 0 ? 0x9E37_79B9_7F4A_7C15UL : config.PrngSeed;
    }

    public void SetPreloadedCaptureBuffer(uint endpointId, float[][] planarFrames, int frameCount, bool loop = true)
    {
        ArgumentNullException.ThrowIfNull(planarFrames);
        if (!_endpoints.TryGetValue(endpointId, out var slot))
        {
            throw new ArgumentException($"Unknown endpoint {endpointId}.", nameof(endpointId));
        }

        var channels = planarFrames.Length;
        var copy = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            copy[c] = new float[frameCount];
            Array.Copy(planarFrames[c], copy[c], frameCount);
        }

        slot.PreloadedPlanar = copy;
        slot.PreloadedFrames = frameCount;
        slot.PreloadedCursor = 0;
        slot.Generator.Mode = CaptureGeneratorMode.PreloadedBuffer;
        slot.Generator.LoopPreloadedBuffer = loop;
    }

    public void SetOutputRecording(uint endpointId, bool enabled)
    {
        if (!_endpoints.TryGetValue(endpointId, out var slot))
        {
            throw new ArgumentException($"Unknown endpoint {endpointId}.", nameof(endpointId));
        }

        slot.RecordOutputHistory = enabled;
        if (enabled)
        {
            slot.RecordedChunks ??= [];
            slot.RecordedChunks.Clear();
        }
    }

    public IReadOnlyList<AudioEndpointDescriptor> GetEndpoints()
    {
        if (_descriptorCacheDirty)
        {
            _descriptorCache.Clear();
            foreach (var kvp in _endpoints.OrderBy(static k => k.Key))
            {
                _descriptorCache.Add(kvp.Value.Descriptor);
            }

            _descriptorCacheDirty = false;
        }

        return _descriptorCache;
    }

    public bool TryGetEndpoint(uint endpointId, out AudioEndpointDescriptor endpoint)
    {
        if (_endpoints.TryGetValue(endpointId, out var slot))
        {
            endpoint = slot.Descriptor;
            return true;
        }

        endpoint = default;
        return false;
    }

    public bool TryCopyLastOutputQuantum(uint endpointId, float[][] destination, out int channelCount, out int frameCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!_endpoints.TryGetValue(endpointId, out var slot) || slot.LastQuantumFrames == 0)
        {
            channelCount = 0;
            frameCount = 0;
            return false;
        }

        channelCount = Math.Min(slot.LastQuantumChannels, destination.Length);
        frameCount = slot.LastQuantumFrames;
        for (var ch = 0; ch < channelCount; ch++)
        {
            Array.Copy(slot.LastQuantumBuffer[ch], destination[ch], frameCount);
        }

        return true;
    }

    public void FillCaptureQuantum(
        uint endpointId,
        float[][] planarDestination,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq)
    {
        ArgumentNullException.ThrowIfNull(planarDestination);

        if (!_endpoints.TryGetValue(endpointId, out var slot) || !slot.Descriptor.Connected)
        {
            ClearPlanar(planarDestination, channelCount, frameCount);
            return;
        }

        var cfg = slot.Generator;
        switch (cfg.Mode)
        {
            case CaptureGeneratorMode.Silence:
                ClearPlanar(planarDestination, channelCount, frameCount);
                slot.SampleCursor += (ulong)frameCount;
                break;

            case CaptureGeneratorMode.Sine:
                {
                    var twoPiFreqOverSr = 2.0 * Math.PI * cfg.FrequencyHz / sampleRateHz;
                    var amp = cfg.Amplitude;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var sample = AudioSampleConverter.FlushSubnormal(
                            (float)(Math.Sin(twoPiFreqOverSr * (slot.SampleCursor + (ulong)f)) * amp));
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            planarDestination[ch][f] = sample;
                        }
                    }

                    slot.SampleCursor += (ulong)frameCount;
                    break;
                }

            case CaptureGeneratorMode.Chirp:
                {
                    var dur = Math.Max(1U, cfg.ChirpDurationFrames);
                    var f0 = (double)cfg.FrequencyHz;
                    var f1 = (double)cfg.EndFrequencyHz;
                    var amp = cfg.Amplitude;
                    for (var f = 0; f < frameCount; f++)
                    {
                        var n = (double)((slot.SampleCursor + (ulong)f) % dur);
                        var t = n / sampleRateHz;
                        var tDur = (double)dur / sampleRateHz;
                        var phase = 2.0 * Math.PI * ((f0 * t) + (0.5 * (f1 - f0) * t * t / tDur));
                        var sample = AudioSampleConverter.FlushSubnormal((float)(Math.Sin(phase) * amp));
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            planarDestination[ch][f] = sample;
                        }
                    }

                    slot.SampleCursor += (ulong)frameCount;
                    break;
                }

            case CaptureGeneratorMode.PrngNoise:
                {
                    var state = slot.PrngState;
                    var amp = cfg.Amplitude;
                    for (var f = 0; f < frameCount; f++)
                    {
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            state ^= state >> 12;
                            state ^= state << 25;
                            state ^= state >> 27;
                            var mixed = state * 2685821657736338717UL;
                            // Deterministic signed float in [-1, 1)
                            var unit = ((long)(mixed >> 40) / 8388608.0f) - 1.0f;
                            planarDestination[ch][f] = AudioSampleConverter.FlushSubnormal(unit * amp);
                        }
                    }

                    slot.PrngState = state;
                    slot.SampleCursor += (ulong)frameCount;
                    break;
                }

            case CaptureGeneratorMode.PreloadedBuffer:
                {
                    if (slot.PreloadedPlanar is null || slot.PreloadedFrames <= 0)
                    {
                        ClearPlanar(planarDestination, channelCount, frameCount);
                        break;
                    }

                    var srcCh = slot.PreloadedPlanar.Length;
                    for (var f = 0; f < frameCount; f++)
                    {
                        if (slot.PreloadedCursor >= slot.PreloadedFrames)
                        {
                            if (cfg.LoopPreloadedBuffer)
                            {
                                slot.PreloadedCursor = 0;
                            }
                            else
                            {
                                for (var ch = 0; ch < channelCount; ch++)
                                {
                                    planarDestination[ch][f] = 0.0f;
                                }

                                continue;
                            }
                        }

                        var idx = slot.PreloadedCursor++;
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var mapped = ch < srcCh ? ch : srcCh - 1;
                            planarDestination[ch][f] = AudioSampleConverter.FlushSubnormal(slot.PreloadedPlanar[mapped][idx]);
                        }
                    }

                    slot.SampleCursor += (ulong)frameCount;
                    break;
                }

            case CaptureGeneratorMode.Loopback:
                {
                    if (_endpoints.TryGetValue(cfg.LoopbackSourceOutputEndpointId, out var srcSlot)
                        && srcSlot.LastQuantumFrames > 0)
                    {
                        var copyFrames = Math.Min(frameCount, srcSlot.LastQuantumFrames);
                        for (var ch = 0; ch < channelCount; ch++)
                        {
                            var srcCh = Math.Min(ch, Math.Max(0, srcSlot.LastQuantumChannels - 1));
                            Array.Copy(srcSlot.LastQuantumBuffer[srcCh], planarDestination[ch], copyFrames);
                            if (copyFrames < frameCount)
                            {
                                Array.Clear(planarDestination[ch], copyFrames, frameCount - copyFrames);
                            }
                        }
                    }
                    else
                    {
                        ClearPlanar(planarDestination, channelCount, frameCount);
                    }

                    slot.SampleCursor += (ulong)frameCount;
                    break;
                }

            default:
                ClearPlanar(planarDestination, channelCount, frameCount);
                break;
        }
    }

    public void ConsumeOutputQuantum(
        uint endpointId,
        float[][] planarSource,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq)
    {
        ArgumentNullException.ThrowIfNull(planarSource);

        if (!_endpoints.TryGetValue(endpointId, out var slot))
        {
            return;
        }

        var clampedCh = Math.Min(channelCount, AudioDspConstants.MaxChannels);
        var clampedFrames = Math.Min(frameCount, AudioDspConstants.MaxQuantumFrames);
        slot.LastQuantumChannels = clampedCh;
        slot.LastQuantumFrames = clampedFrames;

        for (var ch = 0; ch < clampedCh; ch++)
        {
            Array.Copy(planarSource[ch], slot.LastQuantumBuffer[ch], clampedFrames);
        }

        if (slot.RecordOutputHistory)
        {
            slot.RecordedChunks ??= [];
            var interleaved = new float[clampedFrames * clampedCh];
            for (var f = 0; f < clampedFrames; f++)
            {
                for (var ch = 0; ch < clampedCh; ch++)
                {
                    interleaved[(f * clampedCh) + ch] = planarSource[ch][f];
                }
            }

            slot.RecordedChunks.Add(interleaved);
        }
    }

    /// <summary>
    /// Exports recorded output for <paramref name="endpointId"/> as a standard 16-bit PCM RIFF/WAVE byte array.
    /// </summary>
    public byte[] ExportRecordedWav16(uint endpointId, uint sampleRateHz)
    {
        if (!_endpoints.TryGetValue(endpointId, out var slot) || slot.RecordedChunks is null || slot.RecordedChunks.Count == 0)
        {
            return EncodeWav16([], channelCount: 2, sampleRateHz);
        }

        var channelCount = Math.Max(1, slot.LastQuantumChannels);
        var totalSamples = 0;
        for (var i = 0; i < slot.RecordedChunks.Count; i++)
        {
            totalSamples += slot.RecordedChunks[i].Length;
        }

        var combined = new float[totalSamples];
        var offset = 0;
        for (var i = 0; i < slot.RecordedChunks.Count; i++)
        {
            var chunk = slot.RecordedChunks[i];
            Array.Copy(chunk, 0, combined, offset, chunk.Length);
            offset += chunk.Length;
        }

        return EncodeWav16(combined, channelCount, sampleRateHz);
    }

    /// <summary>
    /// Encodes interleaved <c>f32</c> audio into a standard little-endian 16-bit PCM RIFF/WAVE file.
    /// </summary>
    public static byte[] EncodeWav16(ReadOnlySpan<float> interleavedSamples, int channelCount, uint sampleRateHz)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, AudioDspConstants.MaxChannels);

        var dataBytes = interleavedSamples.Length * 2;
        var wav = new byte[44 + dataBytes];

        // "RIFF"
        wav[0] = (byte)'R';
        wav[1] = (byte)'I';
        wav[2] = (byte)'F';
        wav[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + dataBytes));
        // "WAVE"
        wav[8] = (byte)'W';
        wav[9] = (byte)'A';
        wav[10] = (byte)'V';
        wav[11] = (byte)'E';
        // "fmt "
        wav[12] = (byte)'f';
        wav[13] = (byte)'m';
        wav[14] = (byte)'t';
        wav[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16U); // PCM chunk size
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM format
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), (ushort)channelCount);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), sampleRateHz);
        var byteRate = sampleRateHz * (uint)channelCount * 2U;
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)(channelCount * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16); // bits per sample
        // "data"
        wav[36] = (byte)'d';
        wav[37] = (byte)'a';
        wav[38] = (byte)'t';
        wav[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)dataBytes);

        for (var i = 0; i < interleavedSamples.Length; i++)
        {
            var s = Math.Clamp(AudioSampleConverter.FlushSubnormal(interleavedSamples[i]), -1.0f, 1.0f);
            var scaled = s >= 0.0f ? MathF.Round(s * 32767.0f) : MathF.Round(s * 32768.0f);
            var pcm16 = (short)Math.Clamp((int)scaled, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + (i * 2), 2), pcm16);
        }

        return wav;
    }

    private static float[][] CreatePlanar(int channels, int frames)
    {
        var arr = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            arr[c] = new float[frames];
        }

        return arr;
    }

    private static void ClearPlanar(float[][] planar, int channelCount, int frameCount)
    {
        for (var ch = 0; ch < channelCount; ch++)
        {
            Array.Clear(planar[ch], 0, frameCount);
        }
    }
}

/// <summary>
/// Lock-free SPSC ring-buffered host audio bridge wrapping a deterministic inner <see cref="IAudioHostBackend"/>
/// (SPEC-HARDWARE-AUDIO-DSP Section 5). Disabled by default for headless/CI runs so zero host audio driver calls
/// occur; toggleable interactively in <c>Laeradr.Workbench</c>.
/// </summary>
public sealed class HostAudioBridgeBackend : IAudioHostBackend
{
    private readonly IAudioHostBackend _inner;
    private readonly float[] _outputRing;
    private readonly float[] _captureRing;
    private readonly int _ringMask;

    private int _outWrite;
    private int _outRead;
    private int _capWrite;
    private int _capRead;
    private long _outputOverflowDrops;
    private long _captureUnderflows;

    public HostAudioBridgeBackend(IAudioHostBackend inner, int ringCapacitySamplesPowerOfTwo = 16_384)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (ringCapacitySamplesPowerOfTwo < 256
            || (ringCapacitySamplesPowerOfTwo & (ringCapacitySamplesPowerOfTwo - 1)) != 0
            || ringCapacitySamplesPowerOfTwo > 16_384)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ringCapacitySamplesPowerOfTwo),
                "Ring capacity must be a power of two in [256, 16384] to stay well below the LOH threshold.");
        }

        _inner = inner;
        _outputRing = new float[ringCapacitySamplesPowerOfTwo];
        _captureRing = new float[ringCapacitySamplesPowerOfTwo];
        _ringMask = ringCapacitySamplesPowerOfTwo - 1;
    }

    public bool IsVirtualBackend => !IsLiveHostBridgeEnabled;

    /// <summary>
    /// Feature toggle (default <see langword="false"/> for headless/CI determinism).
    /// </summary>
    public bool IsLiveHostBridgeEnabled { get; set; }

    public int RingCapacitySamples => _outputRing.Length;

    public long OutputOverflowDrops => Volatile.Read(ref _outputOverflowDrops);

    public long CaptureUnderflows => Volatile.Read(ref _captureUnderflows);

    public int AvailableOutputSamples =>
        (Volatile.Read(ref _outWrite) - Volatile.Read(ref _outRead)) & _ringMask;

    public int AvailableCaptureSamples =>
        (Volatile.Read(ref _capWrite) - Volatile.Read(ref _capRead)) & _ringMask;

    public IReadOnlyList<AudioEndpointDescriptor> GetEndpoints() => _inner.GetEndpoints();

    public bool TryGetEndpoint(uint endpointId, out AudioEndpointDescriptor endpoint) =>
        _inner.TryGetEndpoint(endpointId, out endpoint);

    public bool TrySetEndpointConnected(uint endpointId, bool connected, out AudioEndpointDescriptor updated) =>
        _inner.TrySetEndpointConnected(endpointId, connected, out updated);

    /// <summary>
    /// Resets lock-free ring pointers cleanly.
    /// </summary>
    public void ResetRings()
    {
        Volatile.Write(ref _outWrite, 0);
        Volatile.Write(ref _outRead, 0);
        Volatile.Write(ref _capWrite, 0);
        Volatile.Write(ref _capRead, 0);
    }

    /// <summary>
    /// Called by an interactive host audio callback thread to pull interleaved output samples without blocking.
    /// </summary>
    [SuppressMessage("Design", "CA1062:Validate arguments of public methods", Justification = "Span cannot be null.")]
    public int ReadHostOutputInterleaved(Span<float> destination)
    {
        var read = Volatile.Read(ref _outRead);
        var write = Volatile.Read(ref _outWrite);
        var available = (write - read) & _ringMask;
        var toRead = Math.Min(available, destination.Length);

        for (var i = 0; i < toRead; i++)
        {
            destination[i] = _outputRing[(read + i) & _ringMask];
        }

        Volatile.Write(ref _outRead, (read + toRead) & _ringMask);
        if (toRead < destination.Length)
        {
            destination[toRead..].Clear();
        }

        return toRead;
    }

    /// <summary>
    /// Called by an interactive host microphone callback thread to push interleaved capture samples without blocking.
    /// </summary>
    [SuppressMessage("Design", "CA1062:Validate arguments of public methods", Justification = "Span cannot be null.")]
    public int WriteHostCaptureInterleaved(ReadOnlySpan<float> source)
    {
        var write = Volatile.Read(ref _capWrite);
        var read = Volatile.Read(ref _capRead);
        var used = (write - read) & _ringMask;
        var free = _ringMask - used;
        var toWrite = Math.Min(free, source.Length);

        for (var i = 0; i < toWrite; i++)
        {
            _captureRing[(write + i) & _ringMask] = AudioSampleConverter.FlushSubnormal(source[i]);
        }

        Volatile.Write(ref _capWrite, (write + toWrite) & _ringMask);
        return toWrite;
    }

    public void FillCaptureQuantum(
        uint endpointId,
        float[][] planarDestination,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq)
    {
        ArgumentNullException.ThrowIfNull(planarDestination);

        if (!IsLiveHostBridgeEnabled
            || (_inner.TryGetEndpoint(endpointId, out var ep) && ep.Direction == AudioEndpointDirection.Loopback))
        {
            _inner.FillCaptureQuantum(endpointId, planarDestination, channelCount, frameCount, sampleRateHz, quantumSeq);
            return;
        }

        var needed = frameCount * channelCount;
        var read = Volatile.Read(ref _capRead);
        var write = Volatile.Read(ref _capWrite);
        var available = (write - read) & _ringMask;
        if (available < needed)
        {
            Interlocked.Increment(ref _captureUnderflows);
            _inner.FillCaptureQuantum(endpointId, planarDestination, channelCount, frameCount, sampleRateHz, quantumSeq);
            return;
        }

        for (var f = 0; f < frameCount; f++)
        {
            for (var ch = 0; ch < channelCount; ch++)
            {
                planarDestination[ch][f] = _captureRing[read];
                read = (read + 1) & _ringMask;
            }
        }

        Volatile.Write(ref _capRead, read);
    }

    public void ConsumeOutputQuantum(
        uint endpointId,
        float[][] planarSource,
        int channelCount,
        int frameCount,
        uint sampleRateHz,
        ulong quantumSeq)
    {
        ArgumentNullException.ThrowIfNull(planarSource);

        _inner.ConsumeOutputQuantum(endpointId, planarSource, channelCount, frameCount, sampleRateHz, quantumSeq);

        if (!IsLiveHostBridgeEnabled)
        {
            return;
        }

        var samples = frameCount * channelCount;
        var write = Volatile.Read(ref _outWrite);
        var read = Volatile.Read(ref _outRead);
        var used = (write - read) & _ringMask;
        var free = _ringMask - used;
        if (free < samples)
        {
            Interlocked.Increment(ref _outputOverflowDrops);
            return;
        }

        for (var f = 0; f < frameCount; f++)
        {
            for (var ch = 0; ch < channelCount; ch++)
            {
                _outputRing[write] = planarSource[ch][f];
                write = (write + 1) & _ringMask;
            }
        }

        Volatile.Write(ref _outWrite, write);
    }
}
