using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Cache;

public enum QuotaDecisionKind
{
    Allow = 0,
    QuotaExceeded = 1,
    PaymentRequired = 2,
    Unauthorized = 3,
    RateLimited = 4,
}

public readonly record struct QuotaDecision(QuotaDecisionKind Kind, ulong GrantedLeaseTicks = 0)
{
    public bool IsAllowed => Kind == QuotaDecisionKind.Allow;
}

/// <summary>
/// Pluggable storage quota and egress metering interface cleanly bridging R3-04 peer quotas
/// to R4-04 HermjollOS micropayment voucher settlement without wire-format churn.
/// </summary>
public interface IStorageQuotaPolicy
{
    /// <summary>
    /// Non-mutating pre-admission check evaluated when a remote peer offers a PushBlock before
    /// allocating reassembly state. MUST NOT advance voucher sequence numbers, deduct balances,
    /// or increment domain accounting bytes; commit-time admission always runs via <see cref="AdmitPush"/>.
    /// </summary>
    QuotaDecision PrecheckPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default,
        long inFlightReservedBytes = 0) =>
        AdmitPush(peerNodeId, contentHash, byteSize, requestedLeaseTicks, paymentToken);

    QuotaDecision AdmitPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default);

    QuotaDecision AdmitFetch(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ReadOnlySpan<byte> paymentToken = default);

    void RecordStored(NodeId peerNodeId, int byteSize);

    void RecordReleased(NodeId peerNodeId, int byteSize);
}

/// <summary>
/// Default R3-04 quota policy enforcing per-peer byte quotas, optional allowlists, and token-bucket egress rate limits.
/// </summary>
public sealed class DefaultStorageQuotaPolicy : IStorageQuotaPolicy
{
    private sealed class PeerAccount
    {
        public long UsedBytes;
        public double FetchTokens;
        public long LastRefillMs;
    }

    private readonly long _maxBytesPerPeer;
    private readonly long _maxFetchBytesPerSecond;
    private readonly ulong _maxLeaseTicks;
    private readonly HashSet<NodeId>? _allowList;
    private readonly INetworkClock _clock;
    private readonly ConcurrentDictionary<NodeId, PeerAccount> _accounts = new();

    public DefaultStorageQuotaPolicy(
        long maxBytesPerPeer = 64 * 1024 * 1024,
        long maxFetchBytesPerSecond = 16 * 1024 * 1024,
        ulong maxLeaseTicks = 86_400_000,
        IEnumerable<NodeId>? allowList = null,
        INetworkClock? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytesPerPeer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFetchBytesPerSecond);
        _maxBytesPerPeer = maxBytesPerPeer;
        _maxFetchBytesPerSecond = maxFetchBytesPerSecond;
        _maxLeaseTicks = maxLeaseTicks;
        _allowList = allowList is null ? null : [.. allowList];
        _clock = clock ?? SystemNetworkClock.Instance;
    }

    public QuotaDecision PrecheckPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default,
        long inFlightReservedBytes = 0) =>
        CheckPushQuota(peerNodeId, byteSize, requestedLeaseTicks, inFlightReservedBytes);

    public QuotaDecision AdmitPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default) =>
        CheckPushQuota(peerNodeId, byteSize, requestedLeaseTicks, inFlightReservedBytes: 0);

    private QuotaDecision CheckPushQuota(
        NodeId peerNodeId,
        int byteSize,
        ulong requestedLeaseTicks,
        long inFlightReservedBytes)
    {
        if (byteSize < 0 || inFlightReservedBytes < 0)
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        if (_allowList is not null && !_allowList.Contains(peerNodeId))
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        var account = GetAccount(peerNodeId);
        lock (account)
        {
            if (inFlightReservedBytes > _maxBytesPerPeer ||
                byteSize > _maxBytesPerPeer - inFlightReservedBytes ||
                account.UsedBytes > _maxBytesPerPeer - inFlightReservedBytes - byteSize)
            {
                return new QuotaDecision(QuotaDecisionKind.QuotaExceeded);
            }
        }

        var grantedLease = requestedLeaseTicks == 0
            ? _maxLeaseTicks
            : Math.Min(requestedLeaseTicks, _maxLeaseTicks);
        return new QuotaDecision(QuotaDecisionKind.Allow, grantedLease);
    }

    public QuotaDecision AdmitFetch(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ReadOnlySpan<byte> paymentToken = default)
    {
        if (_allowList is not null && !_allowList.Contains(peerNodeId))
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        var account = GetAccount(peerNodeId);
        var nowMs = _clock.NowMilliseconds;
        lock (account)
        {
            var elapsedMs = Math.Max(0, nowMs - account.LastRefillMs);
            if (elapsedMs > 0)
            {
                account.FetchTokens = Math.Min(
                    _maxFetchBytesPerSecond,
                    account.FetchTokens + (_maxFetchBytesPerSecond * (elapsedMs / 1000.0)));
                account.LastRefillMs = nowMs;
            }

            if (account.FetchTokens < byteSize)
            {
                return new QuotaDecision(QuotaDecisionKind.RateLimited);
            }

            account.FetchTokens -= byteSize;
            return new QuotaDecision(QuotaDecisionKind.Allow);
        }
    }

    public void RecordStored(NodeId peerNodeId, int byteSize)
    {
        var account = GetAccount(peerNodeId);
        lock (account)
        {
            account.UsedBytes += byteSize;
        }
    }

    public void RecordReleased(NodeId peerNodeId, int byteSize)
    {
        var account = GetAccount(peerNodeId);
        lock (account)
        {
            account.UsedBytes = Math.Max(0, account.UsedBytes - byteSize);
        }
    }

    public long GetPeerUsedBytes(NodeId peerNodeId)
    {
        if (!_accounts.TryGetValue(peerNodeId, out var account))
        {
            return 0;
        }

        lock (account)
        {
            return account.UsedBytes;
        }
    }

    private PeerAccount GetAccount(NodeId peerNodeId) =>
        _accounts.GetOrAdd(
            peerNodeId,
            _ => new PeerAccount
            {
                FetchTokens = _maxFetchBytesPerSecond,
                LastRefillMs = _clock.NowMilliseconds,
            });
}

/// <summary>
/// PQ-agile signed proof that a storage peer accepted and verified a pushed HermjollObject
/// under a durability lease.
/// </summary>
public sealed class StorageReceipt
{
    private static ReadOnlySpan<byte> Domain => "HERMJOLL-STORAGE-RECEIPT-V1\0"u8;

    public StorageReceipt(
        ContentHash contentHash,
        NodeId peerNodeId,
        ulong leaseExpiryTicks,
        uint byteSize,
        SigAlg sigAlg,
        ushort flags,
        byte[] peerPublicKey,
        byte[] peerSignature)
    {
        ContentHash = contentHash;
        PeerNodeId = peerNodeId;
        LeaseExpiryTicks = leaseExpiryTicks;
        ByteSize = byteSize;
        SigAlg = sigAlg;
        Flags = flags;
        PeerPublicKey = peerPublicKey;
        PeerSignature = peerSignature;
    }

    public ContentHash ContentHash { get; }

    public NodeId PeerNodeId { get; }

    public ulong LeaseExpiryTicks { get; }

    public uint ByteSize { get; }

    public SigAlg SigAlg { get; }

    public ushort Flags { get; }

    public ReadOnlyMemory<byte> PeerPublicKey { get; }

    public ReadOnlyMemory<byte> PeerSignature { get; }

    public static StorageReceipt CreateSigned(
        ContentHash contentHash,
        SigningKeyPair peerIdentity,
        NodeId peerNodeId,
        ulong leaseExpiryTicks,
        uint byteSize,
        ushort flags = 0)
    {
        ArgumentNullException.ThrowIfNull(peerIdentity);

        var pubKey = peerIdentity.GetPublicKeyCopy();
        var transcript = ComputeTranscript(contentHash, peerNodeId, leaseExpiryTicks, byteSize, peerIdentity.Algorithm, flags, pubKey);
        var signature = peerIdentity.Sign(transcript);
        return new StorageReceipt(contentHash, peerNodeId, leaseExpiryTicks, byteSize, peerIdentity.Algorithm, flags, pubKey, signature);
    }

    public bool Verify(ContentHash expectedHash, NodeId expectedPeerNodeId)
    {
        if (ContentHash != expectedHash || PeerNodeId != expectedPeerNodeId)
        {
            return false;
        }

        if (NodeId.Derive(SigAlg, PeerPublicKey.Span) != PeerNodeId)
        {
            return false;
        }

        var transcript = ComputeTranscript(ContentHash, PeerNodeId, LeaseExpiryTicks, ByteSize, SigAlg, Flags, PeerPublicKey.Span);
        return SigningKeyPair.Verify(SigAlg, PeerPublicKey.Span, transcript, PeerSignature.Span);
    }

    public byte[] Serialize()
    {
        var pub = PeerPublicKey.Span;
        var sig = PeerSignature.Span;
        var len = ContentHash.ByteLength + NodeId.ByteLength + 8 + 4 + 2 + 2 + 2 + 2 + pub.Length + sig.Length;
        var buf = new byte[len];
        var offset = 0;
        ContentHash.WriteTo(buf.AsSpan(offset, ContentHash.ByteLength));
        offset += ContentHash.ByteLength;
        PeerNodeId.WriteTo(buf.AsSpan(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(offset, 8), LeaseExpiryTicks);
        offset += 8;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), ByteSize);
        offset += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)SigAlg);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), Flags);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)pub.Length);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)sig.Length);
        offset += 2;
        pub.CopyTo(buf.AsSpan(offset));
        offset += pub.Length;
        sig.CopyTo(buf.AsSpan(offset));
        return buf;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> data, out StorageReceipt? receipt)
    {
        receipt = null;
        const int fixedSize = ContentHash.ByteLength + NodeId.ByteLength + 20;
        if (data.Length < fixedSize)
        {
            return false;
        }

        var offset = 0;
        var contentHash = ContentHash.FromBytes(data.Slice(offset, ContentHash.ByteLength));
        offset += ContentHash.ByteLength;
        var peerNodeId = NodeId.FromBytes(data.Slice(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        var leaseExpiry = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;
        var byteSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        var sigAlg = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var pubLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        var sigLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;

        if (data.Length != offset + pubLen + sigLen)
        {
            return false;
        }

        var pub = data.Slice(offset, pubLen).ToArray();
        var sig = data.Slice(offset + pubLen, sigLen).ToArray();
        receipt = new StorageReceipt(contentHash, peerNodeId, leaseExpiry, byteSize, sigAlg, flags, pub, sig);
        return true;
    }

    private static byte[] ComputeTranscript(
        ContentHash contentHash,
        NodeId peerNodeId,
        ulong leaseExpiryTicks,
        uint byteSize,
        SigAlg sigAlg,
        ushort flags,
        ReadOnlySpan<byte> peerPublicKey)
    {
        Span<byte> header = stackalloc byte[ContentHash.ByteLength + NodeId.ByteLength + 16];
        contentHash.WriteTo(header[0..32]);
        peerNodeId.WriteTo(header[32..64]);
        BinaryPrimitives.WriteUInt64LittleEndian(header[64..72], leaseExpiryTicks);
        BinaryPrimitives.WriteUInt32LittleEndian(header[72..76], byteSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[76..78], (ushort)sigAlg);
        BinaryPrimitives.WriteUInt16LittleEndian(header[78..80], flags);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Domain);
        hasher.AppendData(header);
        hasher.AppendData(peerPublicKey);
        return hasher.GetHashAndReset();
    }
}
