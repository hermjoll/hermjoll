using System.Numerics;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// AIMD congestion control and RFC 6298 EWMA RTT estimator for paced FLIP block transfers.
/// </summary>
public sealed class AimdCongestionControl
{
    public const int InitialCwnd = 10;
    public const int MinCwnd = 2;
    public const int MaxCwnd = 64;
    public const int DefaultSsthresh = 32;
    public const double MinRtoMs = 50.0;
    public const double MaxRtoMs = 5_000.0;

    private readonly Lock _gate = new();
    private double _cwnd = InitialCwnd;
    private int _ssthresh = DefaultSsthresh;
    private double _srttMs = 100.0;
    private double _rttVarMs = 50.0;
    private bool _hasRttSample;

    public int Cwnd
    {
        get
        {
            lock (_gate)
            {
                return Math.Clamp((int)Math.Floor(_cwnd), MinCwnd, MaxCwnd);
            }
        }
    }

    public int Ssthresh
    {
        get
        {
            lock (_gate)
            {
                return _ssthresh;
            }
        }
    }

    public double SrttMs
    {
        get
        {
            lock (_gate)
            {
                return _srttMs;
            }
        }
    }

    public double RttVarMs
    {
        get
        {
            lock (_gate)
            {
                return _rttVarMs;
            }
        }
    }

    public double RtoMs
    {
        get
        {
            lock (_gate)
            {
                return Math.Clamp(_srttMs + (4.0 * _rttVarMs), MinRtoMs, MaxRtoMs);
            }
        }
    }

    public void OnAck(double? rttSampleMs = null)
    {
        lock (_gate)
        {
            if (rttSampleMs.HasValue && rttSampleMs.Value >= 0.0)
            {
                UpdateRtt(rttSampleMs.Value);
            }

            if (_cwnd < _ssthresh)
            {
                _cwnd = Math.Min(_cwnd + 1.0, MaxCwnd);
            }
            else
            {
                _cwnd = Math.Min(_cwnd + (1.0 / Math.Max(1.0, _cwnd)), MaxCwnd);
            }
        }
    }

    public void OnLossOrTimeout()
    {
        lock (_gate)
        {
            var cwnd = Math.Clamp((int)Math.Floor(_cwnd), MinCwnd, MaxCwnd);
            _ssthresh = Math.Max(MinCwnd, cwnd / 2);
            _cwnd = Math.Max(MinCwnd, _cwnd * 0.5);
        }
    }

    private void UpdateRtt(double sampleMs)
    {
        if (!_hasRttSample)
        {
            _srttMs = sampleMs;
            _rttVarMs = sampleMs * 0.5;
            _hasRttSample = true;
            return;
        }

        _rttVarMs = (0.75 * _rttVarMs) + (0.25 * Math.Abs(_srttMs - sampleMs));
        _srttMs = (0.875 * _srttMs) + (0.125 * sampleMs);
    }
}

public readonly record struct BlockFragment(
    ulong TransferId,
    ushort FragIndex,
    ushort FragCount,
    uint TotalBytes,
    ReadOnlyMemory<byte> Data);

/// <summary>
/// Fragments a canonical HermjollObject envelope (<= 65568 B) into <= 64 indexed fragments
/// fitting within the active session payload MTU.
/// </summary>
public static class BlockFragmenter
{
    public const int MaxFragments = 64;
    public const int DefaultWanFragmentPayload = 1104;

    public static int ComputeFragmentCount(int totalBytes, int maxFragmentPayload)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(totalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFragmentPayload, 1);
        return (totalBytes + maxFragmentPayload - 1) / maxFragmentPayload;
    }

    public static BlockFragment[] Fragment(ulong transferId, ReadOnlyMemory<byte> rawEnvelope, int maxFragmentPayload = DefaultWanFragmentPayload)
    {
        if (rawEnvelope.Length < HermjollObjectCodec.HeaderSize || rawEnvelope.Length > HermjollObjectCodec.MaxEnvelopeSize)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Envelope length {rawEnvelope.Length} out of bounds.");
        }

        var count = ComputeFragmentCount(rawEnvelope.Length, maxFragmentPayload);
        if (count > MaxFragments)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Fragment count {count} exceeds single-u64 SACK limit ({MaxFragments}).");
        }

        var result = new BlockFragment[count];
        for (var i = 0; i < count; i++)
        {
            var offset = i * maxFragmentPayload;
            var len = Math.Min(maxFragmentPayload, rawEnvelope.Length - offset);
            result[i] = new BlockFragment(transferId, (ushort)i, (ushort)count, (uint)rawEnvelope.Length, rawEnvelope.Slice(offset, len));
        }

        return result;
    }
}

/// <summary>
/// Single-u64 SACK sliding-window reassembler for immutable <= 64 KiB HermjollObject blocks.
/// Places out-of-order fragments in O(1) directly into a pre-allocated buffer and runs
/// ContentHash verification immediately once PopCount(ReceivedMask) == FragCount.
/// </summary>
public sealed class BlockReassembler
{
    private readonly Lock _gate = new();
    private readonly ContentHash _expectedHash;
    private readonly int _maxFragmentPayload;
    private byte[]? _buffer;
    private int _effectiveStride;
    private ushort _fragCount;
    private uint _totalBytes;
    private ulong _receivedMask;
    private BlockSackStatus _status = BlockSackStatus.InProgress;
    private HermjollObject? _verifiedObject;

    public BlockReassembler(ulong transferId, ContentHash expectedHash, int maxFragmentPayload = BlockFragmenter.DefaultWanFragmentPayload)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFragmentPayload, 1);
        TransferId = transferId;
        _expectedHash = expectedHash;
        _maxFragmentPayload = maxFragmentPayload;
    }

    public ulong TransferId { get; }

    public ContentHash ExpectedHash => _expectedHash;

    public ulong ReceivedMask
    {
        get
        {
            lock (_gate)
            {
                return _receivedMask;
            }
        }
    }

    public ushort FragmentCount
    {
        get
        {
            lock (_gate)
            {
                return _fragCount;
            }
        }
    }

    public BlockSackStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public HermjollObject? VerifiedObject
    {
        get
        {
            lock (_gate)
            {
                return _verifiedObject;
            }
        }
    }

    public BlockSackStatus AddFragment(BlockFragment fragment)
    {
        lock (_gate)
        {
            if (_status is BlockSackStatus.CompleteVerified or BlockSackStatus.HashMismatch)
            {
                return _status;
            }

            if (fragment.TransferId != TransferId ||
                fragment.FragCount == 0 ||
                fragment.FragCount > BlockFragmenter.MaxFragments ||
                fragment.FragIndex >= fragment.FragCount ||
                fragment.TotalBytes < HermjollObjectCodec.HeaderSize ||
                fragment.TotalBytes > HermjollObjectCodec.MaxEnvelopeSize)
            {
                return _status;
            }

            int effectiveStride;
            if (_buffer is null)
            {
                if (!TryInferEffectiveStride(fragment, _maxFragmentPayload, out effectiveStride))
                {
                    return _status;
                }

                if (fragment.FragCount != BlockFragmenter.ComputeFragmentCount((int)fragment.TotalBytes, effectiveStride))
                {
                    return _status;
                }
            }
            else
            {
                if (_fragCount != fragment.FragCount || _totalBytes != fragment.TotalBytes)
                {
                    return _status;
                }

                effectiveStride = _effectiveStride;
            }

            var bit = 1UL << fragment.FragIndex;
            if ((_receivedMask & bit) != 0)
            {
                return _status;
            }

            var expectedOffset = fragment.FragIndex * effectiveStride;
            var expectedLen = Math.Min(effectiveStride, (int)fragment.TotalBytes - expectedOffset);
            if (expectedOffset < 0 || expectedLen <= 0 || fragment.Data.Length != expectedLen)
            {
                return _status;
            }

            if (_buffer is null)
            {
                _effectiveStride = effectiveStride;
                _fragCount = fragment.FragCount;
                _totalBytes = fragment.TotalBytes;
                _buffer = new byte[_totalBytes];
            }

            fragment.Data.Span.CopyTo(_buffer.AsSpan(expectedOffset, expectedLen));
            _receivedMask |= bit;

            if (BitOperations.PopCount(_receivedMask) == _fragCount)
            {
                try
                {
                    _verifiedObject = HermjollObjectCodec.Decode(_buffer, _expectedHash);
                    _status = BlockSackStatus.CompleteVerified;
                }
                catch (StoreException)
                {
                    _verifiedObject = null;
                    _status = BlockSackStatus.HashMismatch;
                }
            }

            return _status;
        }
    }

    private static bool TryInferEffectiveStride(BlockFragment fragment, int maxFragmentPayload, out int stride)
    {
        var total = (int)fragment.TotalBytes;
        var dataLen = fragment.Data.Length;
        if (dataLen <= 0 || dataLen > maxFragmentPayload)
        {
            stride = 0;
            return false;
        }

        if (fragment.FragCount == 1)
        {
            if (total > maxFragmentPayload || dataLen != total)
            {
                stride = 0;
                return false;
            }

            stride = maxFragmentPayload;
            return true;
        }

        if (fragment.FragIndex < fragment.FragCount - 1)
        {
            stride = dataLen;
            return true;
        }

        // Last fragment of a multi-fragment transfer: (FragCount - 1) * stride + dataLen == total.
        var precedingBytes = total - dataLen;
        var fullFrags = fragment.FragCount - 1;
        if (precedingBytes <= 0 || precedingBytes % fullFrags != 0)
        {
            stride = 0;
            return false;
        }

        var candidate = precedingBytes / fullFrags;
        if (candidate <= 0 || candidate > maxFragmentPayload || dataLen > candidate)
        {
            stride = 0;
            return false;
        }

        stride = candidate;
        return true;
    }
}
