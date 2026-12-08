using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Injectable monotonic clock for deterministic network simulation and timeouts.
/// </summary>
public interface INetworkClock
{
    ulong NowTicks { get; }

    long NowMilliseconds { get; }
}

/// <summary>
/// Deterministic virtual clock whose time advances strictly via AdvanceMilliseconds / AdvanceTicks.
/// </summary>
public sealed class VirtualNetworkClock : INetworkClock
{
    private long _milliseconds;

    public VirtualNetworkClock(long initialMilliseconds = 1_000)
    {
        _milliseconds = initialMilliseconds;
    }

    public ulong NowTicks => (ulong)Math.Max(0, Interlocked.Read(ref _milliseconds));

    public long NowMilliseconds => Interlocked.Read(ref _milliseconds);

    public void AdvanceMilliseconds(long deltaMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMs);
        Interlocked.Add(ref _milliseconds, deltaMs);
    }
}

/// <summary>
/// System wall-clock backed monotonic network clock for real UDP sessions.
/// </summary>
public sealed class SystemNetworkClock : INetworkClock
{
    public static SystemNetworkClock Instance { get; } = new();

    public ulong NowTicks => (ulong)Environment.TickCount64;

    public long NowMilliseconds => Environment.TickCount64;
}

/// <summary>
/// Injectable randomness source supporting deterministic simulation and CSPRNG production use.
/// </summary>
public interface INetworkRng
{
    void Fill(Span<byte> buffer);

    ulong NextUInt64();

    double NextDouble();
}

/// <summary>
/// Deterministic xoshiro256** PRNG seeded with a 64-bit value for reproducible fault injection.
/// </summary>
public sealed class DeterministicNetworkRng : INetworkRng
{
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    public DeterministicNetworkRng(ulong seed)
    {
        var z = seed;
        _s0 = SplitMix64(ref z);
        _s1 = SplitMix64(ref z);
        _s2 = SplitMix64(ref z);
        _s3 = SplitMix64(ref z);
    }

    public void Fill(Span<byte> buffer)
    {
        var i = 0;
        while (i + 8 <= buffer.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.Slice(i, 8), NextUInt64());
            i += 8;
        }

        if (i < buffer.Length)
        {
            Span<byte> tail = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tail, NextUInt64());
            tail[..(buffer.Length - i)].CopyTo(buffer[i..]);
        }
    }

    public ulong NextUInt64()
    {
        var result = System.Numerics.BitOperations.RotateLeft(_s1 * 5UL, 7) * 9UL;
        var t = _s1 << 17;

        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = System.Numerics.BitOperations.RotateLeft(_s3, 45);

        return result;
    }

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    private static ulong SplitMix64(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>
/// Cryptographically secure randomness backed by System.Security.Cryptography.RandomNumberGenerator.
/// </summary>
public sealed class CryptoNetworkRng : INetworkRng
{
    public static CryptoNetworkRng Instance { get; } = new();

    public void Fill(Span<byte> buffer) => RandomNumberGenerator.Fill(buffer);

    public ulong NextUInt64()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));
}

/// <summary>
/// Self-certifying 32-byte machine identity: SHA256("HERMJOLL-NODE-ID-V1\0" || sig_alg_le || pubkey).
/// </summary>
public readonly record struct NodeId(ContentHash Value)
{
    public const int ByteLength = ContentHash.ByteLength;
    private static ReadOnlySpan<byte> Domain => "HERMJOLL-NODE-ID-V1\0"u8;

    public static NodeId Zero => default;

    public static NodeId Derive(SigAlg sigAlg, ReadOnlySpan<byte> publicKey)
    {
        Span<byte> algBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(algBytes, (ushort)sigAlg);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Domain);
        hasher.AppendData(algBytes);
        hasher.AppendData(publicKey);

        Span<byte> digest = stackalloc byte[ByteLength];
        hasher.GetHashAndReset(digest);
        return new NodeId(ContentHash.FromBytes(digest));
    }

    public static NodeId FromBytes(ReadOnlySpan<byte> bytes) => new(ContentHash.FromBytes(bytes));

    public void WriteTo(Span<byte> destination) => Value.WriteTo(destination);

    public void WriteSrcHint6(Span<byte> destination)
    {
        if (destination.Length < 6)
        {
            throw new ArgumentException("Destination must be at least 6 bytes.", nameof(destination));
        }

        Span<byte> full = stackalloc byte[ByteLength];
        Value.WriteTo(full);
        full[..6].CopyTo(destination[..6]);
    }

    public override string ToString() => Value.ToHexString();
}

/// <summary>
/// Self-certifying 32-byte migratory actor/service address:
/// SHA256("HERMJOLL-FLIP-ADDR-V1\0" || sig_alg_le || endpoint_pubkey).
/// </summary>
public readonly record struct FlipAddr(ContentHash Value)
{
    public const int ByteLength = ContentHash.ByteLength;
    private static ReadOnlySpan<byte> Domain => "HERMJOLL-FLIP-ADDR-V1\0"u8;

    public static FlipAddr Zero => default;

    public static FlipAddr Derive(SigAlg sigAlg, ReadOnlySpan<byte> endpointPublicKey)
    {
        Span<byte> algBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(algBytes, (ushort)sigAlg);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Domain);
        hasher.AppendData(algBytes);
        hasher.AppendData(endpointPublicKey);

        Span<byte> digest = stackalloc byte[ByteLength];
        hasher.GetHashAndReset(digest);
        return new FlipAddr(ContentHash.FromBytes(digest));
    }

    public static FlipAddr FromBytes(ReadOnlySpan<byte> bytes) => new(ContentHash.FromBytes(bytes));

    public void WriteTo(Span<byte> destination) => Value.WriteTo(destination);

    public override string ToString() => Value.ToHexString();
}

/// <summary>
/// Underlay network address (UDP/IP host:port or L2 virtual-switch address).
/// </summary>
public readonly record struct UnderlayEndpoint(string Address, int Port, bool IsL2 = false)
{
    public override string ToString() => IsL2 ? $"l2://{Address}:{Port}" : $"{Address}:{Port}";
}

public enum PacketKind
{
    None = 0,
    HandshakeInit = 0x01,
    HandshakeResp = 0x02,
    HandshakeCookie = 0x03,
    SessionData = 0x04,
    Locate = 0x05,
    HereIs = 0x06,
    SessionClose = 0x07,
}

[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-NETWORK-IP-PROTOCOL flags field.")]
public enum FlipPacketFlags
{
    None = 0,
    Encrypted = 1 << 0,
    Fragmented = 1 << 1,
    HasSack = 1 << 2,
    UnderlayL2 = 1 << 3,
}

public enum SuiteId
{
    None = 0,
    HybridX25519MlKem768ChaCha20 = 0x0001,
    HybridX25519MlKem768Aes256Gcm = 0x0002,
    ClassicalX25519ChaCha20 = 0x0003,
}

public enum InnerFrameType
{
    None = 0,
    PingPong = 0x0001,
    DhtRpc = 0x0002,
    HaveQuery = 0x0010,
    HaveResp = 0x0011,
    GetBlock = 0x0012,
    BlockFrag = 0x0013,
    BlockSack = 0x0014,
    PushBlock = 0x0015,
    SignedRootExchange = 0x0016,
    ActorSend = 0x0020,
    ActorAck = 0x0021,
    ActorNotHere = 0x0022,
    PushBlockResp = 0x0023,
}

public enum BlockSackStatus
{
    InProgress = 0,
    CompleteVerified = 1,
    HashMismatch = 2,
    NotFound = 3,
    Busy = 4,
}

public enum LocateTargetKind
{
    FlipAddr = 0,
    ContentHash = 1,
    AnyNode = 2,
}

public enum DhtRpcKind
{
    None = 0,
    FindNode = 1,
    FindNodeResp = 2,
    FindProviders = 3,
    FindProvidersResp = 4,
    AnnounceProvider = 5,
    PeerExchange = 6,
}

public enum TransportErrorCode
{
    None = 0,
    InvalidPacket = 1,
    AuthenticationFailed = 2,
    ReplayDetected = 3,
    HandshakeFailed = 4,
    UnsupportedSuite = 5,
    Timeout = 6,
    QuorumUnavailable = 7,
    RouteNotFound = 8,
    SessionExpired = 9,
}

public sealed class TransportException : Exception
{
    public TransportException()
        : base("A FLIP transport error occurred.")
    {
        ErrorCode = TransportErrorCode.InvalidPacket;
    }

    public TransportException(string message)
        : base(message)
    {
        ErrorCode = TransportErrorCode.InvalidPacket;
    }

    public TransportException(string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = TransportErrorCode.InvalidPacket;
    }

    public TransportException(TransportErrorCode errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public TransportException(TransportErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public TransportErrorCode ErrorCode { get; }
}
