using System.Buffers.Binary;
using System.Security.Cryptography;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Laeradr.Peripherals.Storage;

/// <summary>
/// Normative command opcodes for <see cref="CryptoEdgeActor"/> (<c>DeviceKind.CryptoEngine = 0x0008</c>, ADR-002 Section 3.3).
/// </summary>
public static class CryptoCommandIds
{
    public const ulong GetCryptoInfo = 0x0600;
    public const ulong Sha256 = 0x0601;
    public const ulong ChaCha20Poly1305Seal = 0x0602;
    public const ulong ChaCha20Poly1305Open = 0x0603;
    public const ulong Ed25519Keygen = 0x0604;
    public const ulong Ed25519Sign = 0x0605;
    public const ulong Ed25519Verify = 0x0606;
    public const ulong X25519Keygen = 0x0607;
    public const ulong X25519Dh = 0x0608;
    public const ulong MlKem768Keygen = 0x0609;
    public const ulong MlKem768Encap = 0x060A;
    public const ulong MlKem768Decap = 0x060B;
    public const ulong MlDsa65Keygen = 0x060C;
    public const ulong MlDsa65Sign = 0x060D;
    public const ulong MlDsa65Verify = 0x060E;
    public const ulong Argon2idDerive = 0x060F;
    public const ulong AllocBuffer = 0x0610;
    public const ulong FreeBuffer = 0x0611;
}

/// <summary>
/// Request argument mode flags for <see cref="CryptoEdgeActor"/> commands.
/// </summary>
public static class CryptoDispatchMode
{
    /// <summary>Input payload travels inline in <c>EdgeIoRequest.Payload</c>; output returns in <c>EdgeIoResponse.PayloadBytes</c>.</summary>
    public const ulong Inline = 0;

    /// <summary>Input/output payloads reside in linear <see cref="BufferCap"/> DMA buffers described by <see cref="CryptoDmaEnvelope"/>.</summary>
    public const ulong DmaBuffers = 1;
}

[Flags]
public enum CryptoAlgorithmMask
{
    None = 0,
    Sha256 = 1 << 0,
    ChaCha20Poly1305 = 1 << 1,
    Ed25519 = 1 << 2,
    X25519 = 1 << 3,
    MlKem768 = 1 << 4,
    MlDsa65 = 1 << 5,
    Argon2id = 1 << 6,
    All = Sha256 | ChaCha20Poly1305 | Ed25519 | X25519 | MlKem768 | MlDsa65 | Argon2id,
}

/// <summary>
/// 16-byte little-endian descriptor returned by <see cref="CryptoCommandIds.GetCryptoInfo"/>.
/// </summary>
public readonly record struct CryptoInfo(
    CryptoAlgorithmMask SupportedAlgorithms,
    uint Revision,
    ulong MaxBufferBytes)
{
    public const int ByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), (uint)SupportedAlgorithms);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), Revision);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), MaxBufferBytes);
        return bytes;
    }

    public static CryptoInfo Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"CryptoInfo requires at least {ByteSize} bytes.", nameof(source));
        }

        return new CryptoInfo(
            (CryptoAlgorithmMask)BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]));
    }
}

/// <summary>
/// 80-byte little-endian DMA envelope binding an input <see cref="BufferCap"/> slice and output
/// <see cref="BufferCap"/> slice for <see cref="CryptoEdgeActor"/> operations in <see cref="CryptoDispatchMode.DmaBuffers"/> mode.
/// </summary>
public readonly record struct CryptoDmaEnvelope(
    BufferCap InputBuffer,
    uint InputOffset,
    uint InputLength,
    BufferCap OutputBuffer,
    uint OutputOffset,
    uint OutputCapacity)
{
    public const int ByteSize = (BufferCap.ByteSize * 2) + 16;

    public byte[] Encode()
    {
        var bytes = new byte[ByteSize];
        InputBuffer.WriteTo(bytes.AsSpan(0, BufferCap.ByteSize));
        OutputBuffer.WriteTo(bytes.AsSpan(BufferCap.ByteSize, BufferCap.ByteSize));
        var tail = bytes.AsSpan(BufferCap.ByteSize * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[0..4], InputOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..8], InputLength);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[8..12], OutputOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[12..16], OutputCapacity);
        return bytes;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out CryptoDmaEnvelope envelope)
    {
        if (source.Length < ByteSize
            || !BufferCap.TryReadFrom(source[..BufferCap.ByteSize], out var inCap)
            || !BufferCap.TryReadFrom(source.Slice(BufferCap.ByteSize, BufferCap.ByteSize), out var outCap))
        {
            envelope = default;
            return false;
        }

        var tail = source[(BufferCap.ByteSize * 2)..];
        envelope = new CryptoDmaEnvelope(
            inCap,
            BinaryPrimitives.ReadUInt32LittleEndian(tail[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[4..8]),
            outCap,
            BinaryPrimitives.ReadUInt32LittleEndian(tail[8..12]),
            BinaryPrimitives.ReadUInt32LittleEndian(tail[12..16]));
        return true;
    }
}

/// <summary>
/// Canonical binary wire codecs for <see cref="CryptoEdgeActor"/> request/response payloads.
/// </summary>
public static class CryptoWireCodec
{
    public const int Sha256DigestLength = 32;
    public const int ChaChaKeyLength = 32;
    public const int ChaChaNonceLength = 12;
    public const int ChaChaTagLength = 16;
    public const int Ed25519KeyLength = 32;
    public const int Ed25519SignatureLength = 64;
    public const int X25519KeyLength = 32;
    public const int MlKem768PublicKeyLength = 1184;
    public const int MlKem768CiphertextLength = 1088;
    public const int MlKem768SharedSecretLength = 32;
    public const int MlDsa65PublicKeyLength = 1952;
    public const int MlDsa65SignatureLength = 3309;

    public static byte[] EncodeChaChaSeal(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> plaintext)
    {
        if (key.Length != ChaChaKeyLength)
        {
            throw new ArgumentException($"ChaCha20-Poly1305 key must be exactly {ChaChaKeyLength} bytes.", nameof(key));
        }

        if (nonce.Length != ChaChaNonceLength)
        {
            throw new ArgumentException($"ChaCha20-Poly1305 nonce must be exactly {ChaChaNonceLength} bytes.", nameof(nonce));
        }

        var buf = new byte[ChaChaKeyLength + ChaChaNonceLength + 8 + aad.Length + plaintext.Length];
        key.CopyTo(buf.AsSpan(0, ChaChaKeyLength));
        nonce.CopyTo(buf.AsSpan(ChaChaKeyLength, ChaChaNonceLength));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), (uint)aad.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), (uint)plaintext.Length);
        aad.CopyTo(buf.AsSpan(52, aad.Length));
        plaintext.CopyTo(buf.AsSpan(52 + aad.Length, plaintext.Length));
        return buf;
    }

    public static byte[] EncodeChaChaOpen(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag)
    {
        if (key.Length != ChaChaKeyLength)
        {
            throw new ArgumentException($"ChaCha20-Poly1305 key must be exactly {ChaChaKeyLength} bytes.", nameof(key));
        }

        if (nonce.Length != ChaChaNonceLength)
        {
            throw new ArgumentException($"ChaCha20-Poly1305 nonce must be exactly {ChaChaNonceLength} bytes.", nameof(nonce));
        }

        if (tag.Length != ChaChaTagLength)
        {
            throw new ArgumentException($"ChaCha20-Poly1305 tag must be exactly {ChaChaTagLength} bytes.", nameof(tag));
        }

        var buf = new byte[ChaChaKeyLength + ChaChaNonceLength + 8 + aad.Length + ciphertext.Length + ChaChaTagLength];
        key.CopyTo(buf.AsSpan(0, ChaChaKeyLength));
        nonce.CopyTo(buf.AsSpan(ChaChaKeyLength, ChaChaNonceLength));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), (uint)aad.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), (uint)ciphertext.Length);
        aad.CopyTo(buf.AsSpan(52, aad.Length));
        ciphertext.CopyTo(buf.AsSpan(52 + aad.Length, ciphertext.Length));
        tag.CopyTo(buf.AsSpan(52 + aad.Length + ciphertext.Length, ChaChaTagLength));
        return buf;
    }

    public static byte[] EncodeEd25519Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message)
    {
        var buf = new byte[privateKey.Length + message.Length];
        privateKey.CopyTo(buf);
        message.CopyTo(buf.AsSpan(privateKey.Length));
        return buf;
    }

    public static byte[] EncodeEd25519Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message)
    {
        var buf = new byte[publicKey.Length + signature.Length + message.Length];
        publicKey.CopyTo(buf);
        signature.CopyTo(buf.AsSpan(publicKey.Length));
        message.CopyTo(buf.AsSpan(publicKey.Length + signature.Length));
        return buf;
    }

    public static byte[] EncodeX25519Dh(ReadOnlySpan<byte> localPrivateKey, ReadOnlySpan<byte> peerPublicKey)
    {
        var buf = new byte[localPrivateKey.Length + peerPublicKey.Length];
        localPrivateKey.CopyTo(buf);
        peerPublicKey.CopyTo(buf.AsSpan(localPrivateKey.Length));
        return buf;
    }

    public static byte[] EncodeMlKem768Decap(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> ciphertext)
    {
        var buf = new byte[4 + privateKey.Length + ciphertext.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)privateKey.Length);
        privateKey.CopyTo(buf.AsSpan(4));
        ciphertext.CopyTo(buf.AsSpan(4 + privateKey.Length));
        return buf;
    }

    public static byte[] EncodeMlDsa65Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message)
    {
        var buf = new byte[4 + privateKey.Length + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)privateKey.Length);
        privateKey.CopyTo(buf.AsSpan(4));
        message.CopyTo(buf.AsSpan(4 + privateKey.Length));
        return buf;
    }

    public static byte[] EncodeMlDsa65Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message)
    {
        var buf = new byte[publicKey.Length + signature.Length + message.Length];
        publicKey.CopyTo(buf);
        signature.CopyTo(buf.AsSpan(publicKey.Length));
        message.CopyTo(buf.AsSpan(publicKey.Length + signature.Length));
        return buf;
    }

    public static byte[] EncodeArgon2idDerive(
        uint memoryKiB,
        uint iterations,
        uint parallelism,
        uint outputLength,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> passphrase)
    {
        var buf = new byte[24 + salt.Length + passphrase.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), memoryKiB);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), iterations);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), parallelism);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), outputLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)salt.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)passphrase.Length);
        salt.CopyTo(buf.AsSpan(24, salt.Length));
        passphrase.CopyTo(buf.AsSpan(24 + salt.Length, passphrase.Length));
        return buf;
    }

    public static (byte[] PublicKey, byte[] PrivateKey) DecodeLengthPrefixedKeyPair(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < 8)
        {
            throw new ArgumentException("KeyPair payload truncated.", nameof(encoded));
        }

        var pubLen = BinaryPrimitives.ReadUInt32LittleEndian(encoded[0..4]);
        var privLen = BinaryPrimitives.ReadUInt32LittleEndian(encoded[4..8]);
        if ((ulong)8 + pubLen + privLen != (ulong)encoded.Length)
        {
            throw new ArgumentException("KeyPair payload length mismatch.", nameof(encoded));
        }

        return (encoded.Slice(8, (int)pubLen).ToArray(), encoded.Slice(8 + (int)pubLen, (int)privLen).ToArray());
    }
}

/// <summary>
/// Stateless, deterministic, replay-logged hardware cryptography edge-tile actor
/// (<c>DeviceKind.CryptoEngine = 0x0008</c>, ADR-002 Section 3.3).
/// Exposes SHA-256, ChaCha20-Poly1305, Ed25519, X25519, FIPS 203 ML-KEM-768,
/// FIPS 204 ML-DSA-65, and RFC 9106 Argon2id over both inline and <see cref="BufferCap"/> DMA transport.
/// </summary>
public sealed class CryptoEdgeActor : IPeripheralEdgeActor, IReplayableEdgeTileActor
{
    public const ulong DefaultMaxBufferBytes = 16UL * 1024 * 1024;
    public const uint DefaultMaxArgon2MemoryKiB = 262_144;
    public const uint DefaultMaxArgon2Iterations = 16;

    private readonly Lock _rngLock = new();
    private readonly BufferCapTable _buffers;
    private readonly SecureRandom _random;
    private readonly uint _maxArgon2MemoryKiB;
    private readonly uint _maxArgon2Iterations;
    private long _totalOperations;

    public CryptoEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        ushort edgeTileId = 0,
        string name = "HardwareCryptoEngine",
        SecureRandom? secureRandom = null,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = false,
        uint maxArgon2MemoryKiB = DefaultMaxArgon2MemoryKiB,
        uint maxArgon2Iterations = DefaultMaxArgon2Iterations)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxArgon2MemoryKiB, 64u);
        ArgumentOutOfRangeException.ThrowIfEqual(maxArgon2Iterations, 0u);
        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _random = secureRandom ?? new SecureRandom();
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;
        _maxArgon2MemoryKiB = maxArgon2MemoryKiB;
        _maxArgon2Iterations = maxArgon2Iterations;
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.CryptoEngine;

    public uint DescriptorFlags => (uint)CryptoAlgorithmMask.All;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ulong TotalOperations => (ulong)Volatile.Read(ref _totalOperations);

    public uint MaxArgon2MemoryKiB => _maxArgon2MemoryKiB;

    public uint MaxArgon2Iterations => _maxArgon2Iterations;

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback)
    {
    }

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        CryptoCommandIds.GetCryptoInfo => CapPermissions.Send | CapPermissions.Read,
        CryptoCommandIds.Sha256 => CapPermissions.Send | CapPermissions.Read,
        CryptoCommandIds.ChaCha20Poly1305Seal => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.ChaCha20Poly1305Open => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.Ed25519Keygen => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.Ed25519Sign => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.Ed25519Verify => CapPermissions.Send | CapPermissions.Read,
        CryptoCommandIds.X25519Keygen => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.X25519Dh => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlKem768Keygen => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlKem768Encap => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlKem768Decap => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlDsa65Keygen => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlDsa65Sign => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.MlDsa65Verify => CapPermissions.Send | CapPermissions.Read,
        CryptoCommandIds.Argon2idDerive => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.AllocBuffer => CapPermissions.Send | CapPermissions.Write,
        CryptoCommandIds.FreeBuffer => CapPermissions.Send | CapPermissions.Write,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case CryptoCommandIds.GetCryptoInfo:
                return HandleGetInfo();
            case CryptoCommandIds.AllocBuffer:
                return HandleAllocBuffer(request.Argument);
            case CryptoCommandIds.FreeBuffer:
                return HandleFreeBuffer(request.Payload.Span);
        }

        if (request.Argument == CryptoDispatchMode.DmaBuffers)
        {
            return ExecuteDmaCommand(request.CommandOrTag, request.Payload.Span);
        }

        if (request.Argument != CryptoDispatchMode.Inline)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        return ExecuteCryptoPrimitive(request.CommandOrTag, request.Payload.Span);
    }

    public void ApplyRecordedReply(EdgeIoRequest request, EdgeIoResponse recordedResponse)
    {
        if (request.CommandOrTag is CryptoCommandIds.AllocBuffer or CryptoCommandIds.FreeBuffer)
        {
            _ = HandleMessage(request);
            return;
        }

        if (request.Argument != CryptoDispatchMode.DmaBuffers || !recordedResponse.Succeeded)
        {
            return;
        }

        if (!CryptoDmaEnvelope.TryDecode(request.Payload.Span, out var env))
        {
            return;
        }

        var recordedSpan = recordedResponse.PayloadBytes.Span;
        if (recordedSpan.Length > (int)env.OutputCapacity)
        {
            return;
        }

        if (!_buffers.TryTransferToDevice(env.OutputBuffer, ActorId, CapPermissions.Write, out var outBacking, out _))
        {
            return;
        }

        try
        {
            if ((long)env.OutputOffset + recordedSpan.Length <= outBacking.Length)
            {
                recordedSpan.CopyTo(outBacking.AsSpan((int)env.OutputOffset, recordedSpan.Length));
            }
        }
        finally
        {
            _buffers.TryReturnToCompute(env.OutputBuffer, out _);
        }
    }

    public void ResetDevice(ushort abortErrorCode) => _buffers.ReclaimAllForDevice(ActorId);

    private EdgeIoResponse HandleGetInfo()
    {
        var info = new CryptoInfo(CryptoAlgorithmMask.All, Revision, MaxBufferBytes);
        return EdgeIoResponse.OkScalar((ulong)CryptoAlgorithmMask.All, info.Encode());
    }

    private EdgeIoResponse HandleAllocBuffer(ulong requestedBytes)
    {
        if (!_buffers.TryAllocate(
                ActorId,
                requestedBytes,
                CapPermissions.Read | CapPermissions.Write,
                MaxBufferBytes,
                out var cap,
                out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(cap.BufferId, cap.ToBytes());
    }

    private EdgeIoResponse HandleFreeBuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        return _buffers.TryFree(cap, ActorId, out var err)
            ? EdgeIoResponse.OkScalar(0)
            : EdgeIoResponse.Fail(err);
    }

    private EdgeIoResponse ExecuteDmaCommand(ulong commandOrTag, ReadOnlySpan<byte> envelopePayload)
    {
        if (!CryptoDmaEnvelope.TryDecode(envelopePayload, out var env))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if ((env.InputBuffer.Permissions & CapPermissions.Read) == 0
            || (env.OutputBuffer.Permissions & CapPermissions.Write) == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if ((ulong)env.InputOffset + env.InputLength > env.InputBuffer.ByteLength
            || (ulong)env.OutputOffset + env.OutputCapacity > env.OutputBuffer.ByteLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        var sameBuffer = env.InputBuffer.BufferId == env.OutputBuffer.BufferId;
        var inputRequiredPerms = sameBuffer ? (CapPermissions.Read | CapPermissions.Write) : CapPermissions.Read;
        if (!_buffers.TryTransferToDevice(env.InputBuffer, ActorId, inputRequiredPerms, out var inBacking, out var inErr))
        {
            return EdgeIoResponse.Fail(inErr);
        }

        byte[] outBacking;
        if (sameBuffer)
        {
            if (env.OutputBuffer.Generation != env.InputBuffer.Generation)
            {
                _buffers.TryReturnToCompute(env.InputBuffer, out _);
                return EdgeIoResponse.Fail(HardwareErrorCodes.Revoked);
            }

            outBacking = inBacking;
        }
        else if (!_buffers.TryTransferToDevice(env.OutputBuffer, ActorId, CapPermissions.Write, out outBacking, out var outErr))
        {
            _buffers.TryReturnToCompute(env.InputBuffer, out _);
            return EdgeIoResponse.Fail(outErr);
        }

        try
        {
            if ((long)env.InputOffset + env.InputLength > inBacking.Length
                || (long)env.OutputOffset + env.OutputCapacity > outBacking.Length)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            var inputSlice = inBacking.AsSpan((int)env.InputOffset, (int)env.InputLength);
            var response = ExecuteCryptoPrimitive(commandOrTag, inputSlice);
            if (!response.Succeeded)
            {
                return response;
            }

            var outSpan = response.PayloadBytes.Span;
            if (outSpan.Length > (int)env.OutputCapacity)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            outSpan.CopyTo(outBacking.AsSpan((int)env.OutputOffset, outSpan.Length));
            return EdgeIoResponse.OkScalar(response.ScalarResult, response.PayloadBytes);
        }
        finally
        {
            _buffers.TryReturnToCompute(env.InputBuffer, out _);
            if (!sameBuffer)
            {
                _buffers.TryReturnToCompute(env.OutputBuffer, out _);
            }
        }
    }

    private EdgeIoResponse ExecuteCryptoPrimitive(ulong commandOrTag, ReadOnlySpan<byte> input)
    {
        Interlocked.Increment(ref _totalOperations);
        return commandOrTag switch
        {
            CryptoCommandIds.Sha256 => ExecSha256(input),
            CryptoCommandIds.ChaCha20Poly1305Seal => ExecChaChaSeal(input),
            CryptoCommandIds.ChaCha20Poly1305Open => ExecChaChaOpen(input),
            CryptoCommandIds.Ed25519Keygen => ExecEd25519Keygen(input),
            CryptoCommandIds.Ed25519Sign => ExecEd25519Sign(input),
            CryptoCommandIds.Ed25519Verify => ExecEd25519Verify(input),
            CryptoCommandIds.X25519Keygen => ExecX25519Keygen(input),
            CryptoCommandIds.X25519Dh => ExecX25519Dh(input),
            CryptoCommandIds.MlKem768Keygen => ExecMlKem768Keygen(),
            CryptoCommandIds.MlKem768Encap => ExecMlKem768Encap(input),
            CryptoCommandIds.MlKem768Decap => ExecMlKem768Decap(input),
            CryptoCommandIds.MlDsa65Keygen => ExecMlDsa65Keygen(),
            CryptoCommandIds.MlDsa65Sign => ExecMlDsa65Sign(input),
            CryptoCommandIds.MlDsa65Verify => ExecMlDsa65Verify(input),
            CryptoCommandIds.Argon2idDerive => ExecArgon2idDerive(input),
            _ => EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation),
        };
    }

    private static EdgeIoResponse ExecSha256(ReadOnlySpan<byte> input)
    {
        var digest = SHA256.HashData(input);
        return EdgeIoResponse.OkScalar((ulong)digest.Length, digest);
    }

    private static EdgeIoResponse ExecChaChaSeal(ReadOnlySpan<byte> input)
    {
        if (input.Length < 52)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var key = input[..32];
        var nonce = input.Slice(32, 12);
        var aadLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(44, 4));
        var ptLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(48, 4));
        if ((ulong)52 + aadLen + ptLen != (ulong)input.Length)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var aad = input.Slice(52, (int)aadLen);
        var pt = input.Slice(52 + (int)aadLen, (int)ptLen);
        var output = new byte[(int)ptLen + CryptoWireCodec.ChaChaTagLength];
        var ct = output.AsSpan(0, (int)ptLen);
        var tag = output.AsSpan((int)ptLen, CryptoWireCodec.ChaChaTagLength);

        using var aead = new ChaCha20Poly1305(key);
        aead.Encrypt(nonce, pt, ct, tag, aad);
        return EdgeIoResponse.OkScalar((ulong)output.Length, output);
    }

    private static EdgeIoResponse ExecChaChaOpen(ReadOnlySpan<byte> input)
    {
        if (input.Length < 52 + CryptoWireCodec.ChaChaTagLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var key = input[..32];
        var nonce = input.Slice(32, 12);
        var aadLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(44, 4));
        var ctLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(48, 4));
        if ((ulong)52 + aadLen + ctLen + CryptoWireCodec.ChaChaTagLength != (ulong)input.Length)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var aad = input.Slice(52, (int)aadLen);
        var ct = input.Slice(52 + (int)aadLen, (int)ctLen);
        var tag = input.Slice(52 + (int)aadLen + (int)ctLen, CryptoWireCodec.ChaChaTagLength);
        var pt = new byte[(int)ctLen];

        try
        {
            using var aead = new ChaCha20Poly1305(key);
            aead.Decrypt(nonce, ct, tag, pt, aad);
            return EdgeIoResponse.OkScalar((ulong)pt.Length, pt);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(pt);
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    private EdgeIoResponse ExecEd25519Keygen(ReadOnlySpan<byte> input)
    {
        Ed25519PrivateKeyParameters privParams;
        if (input.IsEmpty)
        {
            lock (_rngLock)
            {
                var gen = new Ed25519KeyPairGenerator();
                gen.Init(new Ed25519KeyGenerationParameters(_random));
                var pair = gen.GenerateKeyPair();
                privParams = (Ed25519PrivateKeyParameters)pair.Private;
            }
        }
        else if (input.Length == CryptoWireCodec.Ed25519KeyLength)
        {
            privParams = new Ed25519PrivateKeyParameters(input.ToArray());
        }
        else
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var pub = privParams.GeneratePublicKey().GetEncoded();
        var priv = privParams.GetEncoded();
        var output = new byte[CryptoWireCodec.Ed25519KeyLength * 2];
        pub.CopyTo(output, 0);
        priv.CopyTo(output, CryptoWireCodec.Ed25519KeyLength);
        CryptographicOperations.ZeroMemory(priv);
        return EdgeIoResponse.OkScalar((ulong)output.Length, output);
    }

    private static EdgeIoResponse ExecEd25519Sign(ReadOnlySpan<byte> input)
    {
        if (input.Length < CryptoWireCodec.Ed25519KeyLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privBytes = input[..CryptoWireCodec.Ed25519KeyLength].ToArray();
        var msgBytes = input[CryptoWireCodec.Ed25519KeyLength..].ToArray();
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, new Ed25519PrivateKeyParameters(privBytes));
            signer.BlockUpdate(msgBytes, 0, msgBytes.Length);
            var sig = signer.GenerateSignature();
            return EdgeIoResponse.OkScalar((ulong)sig.Length, sig);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
        }
    }

    private static EdgeIoResponse ExecEd25519Verify(ReadOnlySpan<byte> input)
    {
        const int prefix = CryptoWireCodec.Ed25519KeyLength + CryptoWireCodec.Ed25519SignatureLength;
        if (input.Length < prefix)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        try
        {
            var pub = input[..CryptoWireCodec.Ed25519KeyLength].ToArray();
            var sig = input.Slice(CryptoWireCodec.Ed25519KeyLength, CryptoWireCodec.Ed25519SignatureLength).ToArray();
            var msg = input[prefix..].ToArray();
            var signer = new Ed25519Signer();
            signer.Init(forSigning: false, new Ed25519PublicKeyParameters(pub));
            signer.BlockUpdate(msg, 0, msg.Length);
            var valid = signer.VerifySignature(sig);
            return EdgeIoResponse.OkScalar(valid ? 1UL : 0UL, new byte[] { valid ? (byte)1 : (byte)0 });
        }
        catch (ArgumentException)
        {
            return EdgeIoResponse.OkScalar(0UL, new byte[] { 0 });
        }
    }

    private EdgeIoResponse ExecX25519Keygen(ReadOnlySpan<byte> input)
    {
        X25519PrivateKeyParameters privParams;
        if (input.IsEmpty)
        {
            lock (_rngLock)
            {
                var gen = new X25519KeyPairGenerator();
                gen.Init(new X25519KeyGenerationParameters(_random));
                var pair = gen.GenerateKeyPair();
                privParams = (X25519PrivateKeyParameters)pair.Private;
            }
        }
        else if (input.Length == CryptoWireCodec.X25519KeyLength)
        {
            privParams = new X25519PrivateKeyParameters(input.ToArray());
        }
        else
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var pub = privParams.GeneratePublicKey().GetEncoded();
        var priv = privParams.GetEncoded();
        var output = new byte[CryptoWireCodec.X25519KeyLength * 2];
        pub.CopyTo(output, 0);
        priv.CopyTo(output, CryptoWireCodec.X25519KeyLength);
        CryptographicOperations.ZeroMemory(priv);
        return EdgeIoResponse.OkScalar((ulong)output.Length, output);
    }

    private static EdgeIoResponse ExecX25519Dh(ReadOnlySpan<byte> input)
    {
        if (input.Length != CryptoWireCodec.X25519KeyLength * 2)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privBytes = input[..CryptoWireCodec.X25519KeyLength].ToArray();
        var peerPubBytes = input.Slice(CryptoWireCodec.X25519KeyLength, CryptoWireCodec.X25519KeyLength).ToArray();
        try
        {
            var agreement = new X25519Agreement();
            agreement.Init(new X25519PrivateKeyParameters(privBytes));
            var shared = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPubBytes), shared, 0);

            byte acc = 0;
            for (var i = 0; i < shared.Length; i++)
            {
                acc |= shared[i];
            }

            if (acc == 0)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            return EdgeIoResponse.OkScalar((ulong)shared.Length, shared);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
        }
    }

    private EdgeIoResponse ExecMlKem768Keygen()
    {
        AsymmetricCipherKeyPair pair;
        lock (_rngLock)
        {
            var gen = new MLKemKeyPairGenerator();
            gen.Init(new MLKemKeyGenerationParameters(_random, MLKemParameters.ml_kem_768));
            pair = gen.GenerateKeyPair();
        }

        var pub = ((MLKemPublicKeyParameters)pair.Public).GetEncoded();
        var priv = ((MLKemPrivateKeyParameters)pair.Private).GetEncoded();
        try
        {
            var output = new byte[8 + pub.Length + priv.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), (uint)pub.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)priv.Length);
            pub.CopyTo(output, 8);
            priv.CopyTo(output, 8 + pub.Length);
            return EdgeIoResponse.OkScalar((ulong)output.Length, output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    private EdgeIoResponse ExecMlKem768Encap(ReadOnlySpan<byte> input)
    {
        if (input.Length != CryptoWireCodec.MlKem768PublicKeyLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        try
        {
            var ek = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, input.ToArray());
            var encap = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
            byte[] output;
            lock (_rngLock)
            {
                encap.Init(new ParametersWithRandom(ek, _random));
                output = new byte[encap.EncapsulationLength + encap.SecretLength];
                encap.Encapsulate(output, 0, encap.EncapsulationLength, output, encap.EncapsulationLength, encap.SecretLength);
            }

            return EdgeIoResponse.OkScalar((ulong)output.Length, output);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or CryptoException)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }
    }

    private static EdgeIoResponse ExecMlKem768Decap(ReadOnlySpan<byte> input)
    {
        if (input.Length < 4 + CryptoWireCodec.MlKem768CiphertextLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privLen = BinaryPrimitives.ReadUInt32LittleEndian(input[0..4]);
        if ((ulong)4 + privLen + CryptoWireCodec.MlKem768CiphertextLength != (ulong)input.Length || privLen == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privBytes = input.Slice(4, (int)privLen).ToArray();
        var ctBytes = input.Slice(4 + (int)privLen, CryptoWireCodec.MlKem768CiphertextLength).ToArray();
        try
        {
            var dk = MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, privBytes);
            var decap = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decap.Init(dk);
            var shared = new byte[decap.SecretLength];
            decap.Decapsulate(ctBytes, 0, ctBytes.Length, shared, 0, shared.Length);
            return EdgeIoResponse.OkScalar((ulong)shared.Length, shared);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or CryptoException)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
        }
    }

    private EdgeIoResponse ExecMlDsa65Keygen()
    {
        AsymmetricCipherKeyPair pair;
        lock (_rngLock)
        {
            var gen = new MLDsaKeyPairGenerator();
            gen.Init(new MLDsaKeyGenerationParameters(_random, MLDsaParameters.ml_dsa_65));
            pair = gen.GenerateKeyPair();
        }

        var pub = ((MLDsaPublicKeyParameters)pair.Public).GetEncoded();
        var priv = ((MLDsaPrivateKeyParameters)pair.Private).GetEncoded();
        try
        {
            var output = new byte[8 + pub.Length + priv.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), (uint)pub.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)priv.Length);
            pub.CopyTo(output, 8);
            priv.CopyTo(output, 8 + pub.Length);
            return EdgeIoResponse.OkScalar((ulong)output.Length, output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    private static EdgeIoResponse ExecMlDsa65Sign(ReadOnlySpan<byte> input)
    {
        if (input.Length < 4)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privLen = BinaryPrimitives.ReadUInt32LittleEndian(input[0..4]);
        if (privLen == 0 || (ulong)4 + privLen > (ulong)input.Length)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var privBytes = input.Slice(4, (int)privLen).ToArray();
        var msgBytes = input[(4 + (int)privLen)..].ToArray();
        try
        {
            var privParams = MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, privBytes);
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            signer.Init(forSigning: true, privParams);
            signer.BlockUpdate(msgBytes, 0, msgBytes.Length);
            var sig = signer.GenerateSignature();
            return EdgeIoResponse.OkScalar((ulong)sig.Length, sig);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or CryptoException)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
        }
    }

    private static EdgeIoResponse ExecMlDsa65Verify(ReadOnlySpan<byte> input)
    {
        const int prefix = CryptoWireCodec.MlDsa65PublicKeyLength + CryptoWireCodec.MlDsa65SignatureLength;
        if (input.Length < prefix)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        try
        {
            var pub = input[..CryptoWireCodec.MlDsa65PublicKeyLength].ToArray();
            var sig = input.Slice(CryptoWireCodec.MlDsa65PublicKeyLength, CryptoWireCodec.MlDsa65SignatureLength).ToArray();
            var msg = input[prefix..].ToArray();
            var pubParams = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, pub);
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            signer.Init(forSigning: false, pubParams);
            signer.BlockUpdate(msg, 0, msg.Length);
            var valid = signer.VerifySignature(sig);
            return EdgeIoResponse.OkScalar(valid ? 1UL : 0UL, new byte[] { valid ? (byte)1 : (byte)0 });
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or CryptoException)
        {
            return EdgeIoResponse.OkScalar(0UL, new byte[] { 0 });
        }
    }

    private EdgeIoResponse ExecArgon2idDerive(ReadOnlySpan<byte> input)
    {
        if (input.Length < 24)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var memoryKiB = BinaryPrimitives.ReadUInt32LittleEndian(input[0..4]);
        var iterations = BinaryPrimitives.ReadUInt32LittleEndian(input[4..8]);
        var parallelism = BinaryPrimitives.ReadUInt32LittleEndian(input[8..12]);
        var outLen = BinaryPrimitives.ReadUInt32LittleEndian(input[12..16]);
        var saltLen = BinaryPrimitives.ReadUInt32LittleEndian(input[16..20]);
        var passLen = BinaryPrimitives.ReadUInt32LittleEndian(input[20..24]);

        if (memoryKiB < 64 || memoryKiB > _maxArgon2MemoryKiB
            || iterations < 1 || iterations > _maxArgon2Iterations
            || parallelism < 1 || parallelism > 16
            || memoryKiB < 8 * parallelism
            || outLen < 16 || outLen > 1024
            || saltLen < 8 || saltLen > 256
            || (ulong)24 + saltLen + passLen != (ulong)input.Length)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var salt = input.Slice(24, (int)saltLen).ToArray();
        var pass = input.Slice(24 + (int)saltLen, (int)passLen).ToArray();
        var output = new byte[(int)outLen];
        try
        {
            var builder = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithSalt(salt)
                .WithMemoryAsKB((int)memoryKiB)
                .WithIterations((int)iterations)
                .WithParallelism((int)parallelism);

            var generator = new Argon2BytesGenerator();
            generator.Init(builder.Build());
            generator.GenerateBytes(pass, output, 0, output.Length);
            return EdgeIoResponse.OkScalar(outLen, output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pass);
        }
    }
}
