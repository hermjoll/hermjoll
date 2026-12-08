using System.Buffers.Binary;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Stateless HMAC-SHA256 anti-amplification cookie generator for UDP HandshakeCookie retries.
/// Zero session table allocation; 48-byte cookie packet keeps pre-auth amplification <= 1x.
/// </summary>
public sealed class HandshakeCookieService
{
    public const int CookieLength = 16;
    public const int CookiePacketPayloadLength = 16;
    private readonly byte[] _secret;
    private readonly ulong _bucketWidthTicks;

    public HandshakeCookieService(INetworkRng? rng = null, ulong bucketWidthTicks = 30_000)
    {
        _secret = new byte[32];
        (rng ?? CryptoNetworkRng.Instance).Fill(_secret);
        _bucketWidthTicks = Math.Max(1_000, bucketWidthTicks);
    }

    public byte[] ComputeCookie(UnderlayEndpoint sourceEndpoint, ulong initiatorSessionId, ulong nowTicks)
    {
        var bucket = nowTicks / _bucketWidthTicks;
        return ComputeCookieForBucket(sourceEndpoint, initiatorSessionId, bucket);
    }

    public bool ValidateCookie(
        UnderlayEndpoint sourceEndpoint,
        ulong initiatorSessionId,
        ulong nowTicks,
        ReadOnlySpan<byte> candidateCookie)
    {
        if (candidateCookie.Length != CookieLength)
        {
            return false;
        }

        var bucket = nowTicks / _bucketWidthTicks;
        var current = ComputeCookieForBucket(sourceEndpoint, initiatorSessionId, bucket);
        if (CryptographicOperations.FixedTimeEquals(current, candidateCookie))
        {
            return true;
        }

        if (bucket > 0)
        {
            var previous = ComputeCookieForBucket(sourceEndpoint, initiatorSessionId, bucket - 1);
            if (CryptographicOperations.FixedTimeEquals(previous, candidateCookie))
            {
                return true;
            }
        }

        return false;
    }

    private byte[] ComputeCookieForBucket(UnderlayEndpoint sourceEndpoint, ulong initiatorSessionId, ulong bucket)
    {
        var epBytes = System.Text.Encoding.UTF8.GetBytes($"{sourceEndpoint.Address}:{sourceEndpoint.Port}");
        var input = new byte[epBytes.Length + 16];
        epBytes.CopyTo(input, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(epBytes.Length, 8), initiatorSessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(epBytes.Length + 8, 8), bucket);

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_secret, input, mac);
        return mac[..CookieLength].ToArray();
    }
}

/// <summary>
/// Established mutually-authenticated FLIP session with directional AEAD traffic keys,
/// 256-packet sliding anti-replay window, AIMD congestion control, and rekey tracking.
/// </summary>
public sealed class FlipSession
{
    public const ulong MaxPacketsBeforeRekey = 1UL << 32;
    public const ulong DefaultRekeyIntervalTicks = 3_600_000;

    private readonly byte[] _sendKey;
    private readonly byte[] _recvKey;
    private long _sendSeq;

    public FlipSession(
        ulong localSessionId,
        ulong remoteSessionId,
        NodeId remoteNodeId,
        UnderlayEndpoint remoteEndpoint,
        SuiteId suiteId,
        byte[] sendKey,
        byte[] recvKey,
        ulong createdAtTicks,
        ulong initialSendSeq = 0)
    {
        LocalSessionId = localSessionId;
        RemoteSessionId = remoteSessionId;
        RemoteNodeId = remoteNodeId;
        RemoteEndpoint = remoteEndpoint;
        SuiteId = suiteId;
        _sendKey = sendKey;
        _recvKey = recvKey;
        CreatedAtTicks = createdAtTicks;
        _sendSeq = (long)initialSendSeq;
    }

    public ulong LocalSessionId { get; }

    public ulong RemoteSessionId { get; }

    public NodeId RemoteNodeId { get; }

    public UnderlayEndpoint RemoteEndpoint { get; set; }

    public SuiteId SuiteId { get; }

    public ulong CreatedAtTicks { get; }

    public ReplayWindow ReplayWindow { get; } = new();

    public AimdCongestionControl Congestion { get; } = new();

    public ReadOnlySpan<byte> SendKey => _sendKey;

    public ReadOnlySpan<byte> RecvKey => _recvKey;

    public ulong NextSendSeq()
    {
        while (true)
        {
            var current = Volatile.Read(ref _sendSeq);
            if ((ulong)current >= MaxPacketsBeforeRekey - 1)
            {
                throw new TransportException(
                    TransportErrorCode.SessionExpired,
                    $"Session {LocalSessionId} exhausted packet sequence limit ({MaxPacketsBeforeRekey}); rekey required.");
            }

            var next = current + 1;
            if (Interlocked.CompareExchange(ref _sendSeq, next, current) == current)
            {
                return (ulong)next;
            }
        }
    }

    public ulong CurrentSendSeq => (ulong)Volatile.Read(ref _sendSeq);

    public bool NeedsRekey(ulong nowTicks, ulong rekeyIntervalTicks = DefaultRekeyIntervalTicks) =>
        CurrentSendSeq >= MaxPacketsBeforeRekey - 1 ||
        (nowTicks >= CreatedAtTicks && (nowTicks - CreatedAtTicks) >= rekeyIntervalTicks);
}

/// <summary>
/// Ephemeral initiator state kept while awaiting HandshakeResp (or HandshakeCookie retry).
/// </summary>
public sealed class PendingInitiatorHandshake
{
    public PendingInitiatorHandshake(
        SuiteId suiteId,
        ulong initiatorSessionId,
        UnderlayEndpoint remoteEndpoint,
        byte[] ephX25519Private,
        byte[] ephX25519Public,
        byte[]? ephMlKemPrivate,
        byte[]? ephMlKemPublic,
        byte[] initTranscriptBytes,
        ulong timestampTicks,
        NodeId? expectedResponderNodeId = null)
    {
        SuiteId = suiteId;
        InitiatorSessionId = initiatorSessionId;
        RemoteEndpoint = remoteEndpoint;
        EphX25519Private = ephX25519Private;
        EphX25519Public = ephX25519Public;
        EphMlKemPrivate = ephMlKemPrivate;
        EphMlKemPublic = ephMlKemPublic;
        InitTranscriptBytes = initTranscriptBytes;
        TimestampTicks = timestampTicks;
        ExpectedResponderNodeId = expectedResponderNodeId;
    }

    public SuiteId SuiteId { get; }

    public ulong InitiatorSessionId { get; }

    public UnderlayEndpoint RemoteEndpoint { get; }

    public NodeId? ExpectedResponderNodeId { get; }

    public ReadOnlyMemory<byte> EphX25519Private { get; }

    public ReadOnlyMemory<byte> EphX25519Public { get; }

    public ReadOnlyMemory<byte>? EphMlKemPrivate { get; }

    public ReadOnlyMemory<byte>? EphMlKemPublic { get; }

    public ReadOnlyMemory<byte> InitTranscriptBytes { get; set; }

    public ulong TimestampTicks { get; }
}

/// <summary>
/// 1-RTT Noise-inspired mutual-authentication handshake implementing hybrid post-quantum
/// X25519 + ML-KEM-768 (FIPS 203) key exchange, PQ-agile NodeId authentication,
/// and HKDF-SHA256 directional session key derivation.
/// </summary>
public static class FlipHandshake
{
    public const int X25519KeyLength = 32;
    public const int MlKem768PublicKeyLength = 1184;
    public const int MlKem768CiphertextLength = 1088;
    public const int MlKem768SharedSecretLength = 32;
    public const int SessionKeyLength = 32;

    private static ReadOnlySpan<byte> InitTranscriptDomain => "HERMJOLL-FLIP-HS-INIT-V1\0"u8;
    private static ReadOnlySpan<byte> RespTranscriptDomain => "HERMJOLL-FLIP-HS-RESP-V1\0"u8;
    private static ReadOnlySpan<byte> KeyExpansionInfo => "HERMJOLL-FLIP-KEYS-V1"u8;

    public static bool IsHybridSuite(SuiteId suiteId) =>
        suiteId is SuiteId.HybridX25519MlKem768ChaCha20 or SuiteId.HybridX25519MlKem768Aes256Gcm;

    public static (byte[] InitPayload, PendingInitiatorHandshake State) CreateInitiatorHello(
        SigningKeyPair localIdentity,
        NodeId localNodeId,
        SuiteId suiteId,
        ulong initiatorSessionId,
        UnderlayEndpoint remoteEndpoint,
        ulong timestampTicks,
        ReadOnlySpan<byte> cookie = default,
        SecureRandom? secureRandom = null,
        bool allowClassicalSuite = true,
        NodeId? expectedResponderNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(localIdentity);
        ValidateSuiteSupported(suiteId, allowClassical: allowClassicalSuite);

        var rng = secureRandom ?? new SecureRandom();

        var x25519Gen = new X25519KeyPairGenerator();
        x25519Gen.Init(new X25519KeyGenerationParameters(rng));
        var xPair = x25519Gen.GenerateKeyPair();
        var xPriv = ((X25519PrivateKeyParameters)xPair.Private).GetEncoded();
        var xPub = ((X25519PublicKeyParameters)xPair.Public).GetEncoded();

        byte[]? mlPriv = null;
        byte[]? mlPub = null;
        if (IsHybridSuite(suiteId))
        {
            var kemGen = new MLKemKeyPairGenerator();
            kemGen.Init(new MLKemKeyGenerationParameters(rng, MLKemParameters.ml_kem_768));
            var kemPair = kemGen.GenerateKeyPair();
            mlPriv = ((MLKemPrivateKeyParameters)kemPair.Private).GetEncoded();
            mlPub = ((MLKemPublicKeyParameters)kemPair.Public).GetEncoded();
        }

        var payload = BuildSignedInitPayload(
            localIdentity,
            localNodeId,
            suiteId,
            initiatorSessionId,
            xPub,
            mlPub,
            cookie,
            timestampTicks);

        var state = new PendingInitiatorHandshake(
            suiteId,
            initiatorSessionId,
            remoteEndpoint,
            xPriv,
            xPub,
            mlPriv,
            mlPub,
            payload,
            timestampTicks,
            expectedResponderNodeId);

        return (payload, state);
    }

    public static byte[] RebuildInitiatorHelloWithCookie(
        SigningKeyPair localIdentity,
        NodeId localNodeId,
        PendingInitiatorHandshake state,
        ReadOnlySpan<byte> cookie)
    {
        ArgumentNullException.ThrowIfNull(localIdentity);
        ArgumentNullException.ThrowIfNull(state);

        var payload = BuildSignedInitPayload(
            localIdentity,
            localNodeId,
            state.SuiteId,
            state.InitiatorSessionId,
            state.EphX25519Public.Span,
            state.EphMlKemPublic.HasValue ? state.EphMlKemPublic.Value.Span : default,
            cookie,
            state.TimestampTicks);
        state.InitTranscriptBytes = payload;
        return payload;
    }

    public static bool TryExtractInitHeaderFields(
        ReadOnlySpan<byte> initPayload,
        out SuiteId suiteId,
        out ulong initiatorSessionId,
        out ReadOnlySpan<byte> cookie)
    {
        suiteId = SuiteId.None;
        initiatorSessionId = 0;
        cookie = default;

        // Fixed header prefix: suite(2) + initSessionId(8) + nodeId(32) + sigAlg(2) + pubLen(2) + mlLen(2) + cookieLen(1) + ts(8) = 57 B,
        // immediately followed by optional_cookie(cookieLen) so fragment 0 on 1200 B WAN UDP always carries the cookie.
        if (initPayload.Length < 57)
        {
            return false;
        }

        suiteId = (SuiteId)BinaryPrimitives.ReadUInt16LittleEndian(initPayload[0..2]);
        initiatorSessionId = BinaryPrimitives.ReadUInt64LittleEndian(initPayload[2..10]);
        var cookieLen = initPayload[48];
        if (57 + cookieLen > initPayload.Length)
        {
            return false;
        }

        cookie = initPayload.Slice(57, cookieLen);
        return true;
    }

    public static (byte[] RespPayload, FlipSession Session) ProcessInitiatorHello(
        ReadOnlySpan<byte> initPayload,
        SigningKeyPair responderIdentity,
        NodeId responderNodeId,
        ulong responderSessionId,
        UnderlayEndpoint remoteEndpoint,
        ulong nowTicks,
        bool allowClassicalSuite = false,
        SecureRandom? secureRandom = null)
    {
        ArgumentNullException.ThrowIfNull(responderIdentity);

        var offset = 0;
        if (initPayload.Length < 57)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "HandshakeInit payload is truncated.");
        }

        var suiteId = (SuiteId)BinaryPrimitives.ReadUInt16LittleEndian(initPayload.Slice(offset, 2));
        offset += 2;
        ValidateSuiteSupported(suiteId, allowClassicalSuite);

        var initSessionId = BinaryPrimitives.ReadUInt64LittleEndian(initPayload.Slice(offset, 8));
        offset += 8;
        var initNodeId = NodeId.FromBytes(initPayload.Slice(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        var initSigAlg = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(initPayload.Slice(offset, 2));
        offset += 2;
        var initPubLen = BinaryPrimitives.ReadUInt16LittleEndian(initPayload.Slice(offset, 2));
        offset += 2;
        var mlPubLen = BinaryPrimitives.ReadUInt16LittleEndian(initPayload.Slice(offset, 2));
        offset += 2;
        var cookieLen = initPayload[offset++];
        offset += 8; // timestampTicks

        var expectedMlPubLen = IsHybridSuite(suiteId) ? MlKem768PublicKeyLength : 0;
        if (mlPubLen != expectedMlPubLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, $"Unexpected ML-KEM public key length {mlPubLen}.");
        }

        if (!SigningKeyPair.TryGetExpectedLengths(initSigAlg, out var expPubLen, out var expSigLen) || initPubLen != expPubLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "Initiator signature algorithm or public key length invalid.");
        }

        var sigStart = offset + cookieLen + initPubLen + X25519KeyLength + mlPubLen;
        if (initPayload.Length != sigStart + expSigLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "HandshakeInit length mismatch.");
        }

        offset += cookieLen;
        var initPub = initPayload.Slice(offset, initPubLen);
        offset += initPubLen;
        var initXPub = initPayload.Slice(offset, X25519KeyLength);
        offset += X25519KeyLength;
        var initMlPub = initPayload.Slice(offset, mlPubLen);
        offset += mlPubLen;
        var initSig = initPayload.Slice(offset, expSigLen);

        if (NodeId.Derive(initSigAlg, initPub) != initNodeId)
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Initiator NodeId does not match public key.");
        }

        var initSigInput = ComputeInitSignatureDigest(initPayload[..sigStart]);
        if (!SigningKeyPair.Verify(initSigAlg, initPub, initSigInput, initSig))
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Initiator handshake transcript signature invalid.");
        }

        var rng = secureRandom ?? new SecureRandom();
        var x25519Gen = new X25519KeyPairGenerator();
        x25519Gen.Init(new X25519KeyGenerationParameters(rng));
        var rPair = x25519Gen.GenerateKeyPair();
        var rXPriv = (X25519PrivateKeyParameters)rPair.Private;
        var rXPub = ((X25519PublicKeyParameters)rPair.Public).GetEncoded();

        byte[] ssX25519;
        try
        {
            var agreement = new X25519Agreement();
            agreement.Init(rXPriv);
            ssX25519 = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(initXPub.ToArray()), ssX25519, 0);
        }
        catch (Exception ex) when (ex is not TransportException)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "Invalid initiator X25519 ephemeral public key.", ex);
        }

        if (IsAllZero(ssX25519))
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Low-order initiator X25519 public key rejected.");
        }

        byte[] mlCt = [];
        byte[] ssMlKem = [];
        if (IsHybridSuite(suiteId))
        {
            try
            {
                var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
                var ek = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, initMlPub.ToArray());
                encapsulator.Init(new ParametersWithRandom(ek, rng));
                mlCt = new byte[encapsulator.EncapsulationLength];
                ssMlKem = new byte[encapsulator.SecretLength];
                encapsulator.Encapsulate(mlCt, 0, mlCt.Length, ssMlKem, 0, ssMlKem.Length);
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                throw new TransportException(TransportErrorCode.HandshakeFailed, "Invalid initiator ML-KEM-768 encapsulation key.", ex);
            }
        }

        var respPub = responderIdentity.PublicKey.Span;
        var unsignedRespLen = 2 + 8 + NodeId.ByteLength + 2 + 2 + 2 + respPub.Length + X25519KeyLength + mlCt.Length;
        var unsignedResp = new byte[unsignedRespLen];
        var ro = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedResp.AsSpan(ro, 2), (ushort)suiteId);
        ro += 2;
        BinaryPrimitives.WriteUInt64LittleEndian(unsignedResp.AsSpan(ro, 8), responderSessionId);
        ro += 8;
        responderNodeId.WriteTo(unsignedResp.AsSpan(ro, NodeId.ByteLength));
        ro += NodeId.ByteLength;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedResp.AsSpan(ro, 2), (ushort)responderIdentity.Algorithm);
        ro += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedResp.AsSpan(ro, 2), (ushort)respPub.Length);
        ro += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedResp.AsSpan(ro, 2), (ushort)mlCt.Length);
        ro += 2;
        respPub.CopyTo(unsignedResp.AsSpan(ro));
        ro += respPub.Length;
        rXPub.CopyTo(unsignedResp.AsSpan(ro));
        ro += X25519KeyLength;
        mlCt.CopyTo(unsignedResp.AsSpan(ro));

        var respSigDigest = ComputeRespSignatureDigest(initPayload, unsignedResp);
        var respSig = responderIdentity.Sign(respSigDigest);

        var respPayload = new byte[unsignedRespLen + respSig.Length];
        unsignedResp.CopyTo(respPayload, 0);
        respSig.CopyTo(respPayload, unsignedRespLen);

        var (keyI2R, keyR2I) = DeriveTrafficKeys(initPayload, respPayload, ssX25519, ssMlKem);
        var session = new FlipSession(
            localSessionId: responderSessionId,
            remoteSessionId: initSessionId,
            remoteNodeId: initNodeId,
            remoteEndpoint: remoteEndpoint,
            suiteId: suiteId,
            sendKey: keyR2I,
            recvKey: keyI2R,
            createdAtTicks: nowTicks);

        return (respPayload, session);
    }

    public static FlipSession CompleteInitiatorHandshake(
        PendingInitiatorHandshake state,
        ReadOnlySpan<byte> respPayload,
        ulong nowTicks,
        NodeId? expectedResponderNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (respPayload.Length < 48)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "HandshakeResp payload is truncated.");
        }

        var offset = 0;
        var suiteId = (SuiteId)BinaryPrimitives.ReadUInt16LittleEndian(respPayload.Slice(offset, 2));
        offset += 2;
        if (suiteId != state.SuiteId)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, $"HandshakeResp suite {suiteId} does not match requested {state.SuiteId}.");
        }

        var respSessionId = BinaryPrimitives.ReadUInt64LittleEndian(respPayload.Slice(offset, 8));
        offset += 8;
        var respNodeId = NodeId.FromBytes(respPayload.Slice(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        if (expectedResponderNodeId.HasValue && respNodeId != expectedResponderNodeId.Value)
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Responder NodeId does not match expected target.");
        }

        var respSigAlg = (SigAlg)BinaryPrimitives.ReadUInt16LittleEndian(respPayload.Slice(offset, 2));
        offset += 2;
        var respPubLen = BinaryPrimitives.ReadUInt16LittleEndian(respPayload.Slice(offset, 2));
        offset += 2;
        var mlCtLen = BinaryPrimitives.ReadUInt16LittleEndian(respPayload.Slice(offset, 2));
        offset += 2;

        var expectedCtLen = IsHybridSuite(suiteId) ? MlKem768CiphertextLength : 0;
        if (mlCtLen != expectedCtLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, $"Unexpected ML-KEM ciphertext length {mlCtLen}.");
        }

        if (!SigningKeyPair.TryGetExpectedLengths(respSigAlg, out var expPubLen, out var expSigLen) || respPubLen != expPubLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "Responder signature algorithm or public key length invalid.");
        }

        var sigStart = offset + respPubLen + X25519KeyLength + mlCtLen;
        if (respPayload.Length != sigStart + expSigLen)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "HandshakeResp length mismatch.");
        }

        var respPub = respPayload.Slice(offset, respPubLen);
        offset += respPubLen;
        var respXPub = respPayload.Slice(offset, X25519KeyLength);
        offset += X25519KeyLength;
        var mlCt = respPayload.Slice(offset, mlCtLen);
        offset += mlCtLen;
        var respSig = respPayload.Slice(offset, expSigLen);

        if (NodeId.Derive(respSigAlg, respPub) != respNodeId)
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Responder NodeId does not match public key.");
        }

        var respSigDigest = ComputeRespSignatureDigest(state.InitTranscriptBytes.Span, respPayload[..sigStart]);
        if (!SigningKeyPair.Verify(respSigAlg, respPub, respSigDigest, respSig))
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Responder handshake transcript signature invalid.");
        }

        byte[] ssX25519;
        try
        {
            var agreement = new X25519Agreement();
            agreement.Init(new X25519PrivateKeyParameters(state.EphX25519Private.ToArray()));
            ssX25519 = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(respXPub.ToArray()), ssX25519, 0);
        }
        catch (Exception ex) when (ex is not TransportException)
        {
            throw new TransportException(TransportErrorCode.HandshakeFailed, "Invalid responder X25519 ephemeral public key.", ex);
        }

        if (IsAllZero(ssX25519))
        {
            throw new TransportException(TransportErrorCode.AuthenticationFailed, "Low-order responder X25519 public key rejected.");
        }

        byte[] ssMlKem = [];
        if (IsHybridSuite(suiteId))
        {
            try
            {
                var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
                var dk = MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, state.EphMlKemPrivate!.Value.ToArray());
                decapsulator.Init(dk);
                ssMlKem = new byte[decapsulator.SecretLength];
                var ctArr = mlCt.ToArray();
                decapsulator.Decapsulate(ctArr, 0, ctArr.Length, ssMlKem, 0, ssMlKem.Length);
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                throw new TransportException(TransportErrorCode.HandshakeFailed, "Responder ML-KEM-768 decapsulation failed.", ex);
            }
        }

        var (keyI2R, keyR2I) = DeriveTrafficKeys(state.InitTranscriptBytes.Span, respPayload, ssX25519, ssMlKem);
        return new FlipSession(
            localSessionId: state.InitiatorSessionId,
            remoteSessionId: respSessionId,
            remoteNodeId: respNodeId,
            remoteEndpoint: state.RemoteEndpoint,
            suiteId: suiteId,
            sendKey: keyI2R,
            recvKey: keyR2I,
            createdAtTicks: nowTicks);
    }

    private static byte[] BuildSignedInitPayload(
        SigningKeyPair localIdentity,
        NodeId localNodeId,
        SuiteId suiteId,
        ulong initiatorSessionId,
        ReadOnlySpan<byte> ephX25519Pub,
        ReadOnlySpan<byte> ephMlKemPub,
        ReadOnlySpan<byte> cookie,
        ulong timestampTicks)
    {
        var pubKey = localIdentity.PublicKey.Span;
        var unsignedLen = 2 + 8 + NodeId.ByteLength + 2 + 2 + 2 + 1 + 8 + pubKey.Length + ephX25519Pub.Length + ephMlKemPub.Length + cookie.Length;
        var unsignedBuf = new byte[unsignedLen];
        var offset = 0;

        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)suiteId);
        offset += 2;
        BinaryPrimitives.WriteUInt64LittleEndian(unsignedBuf.AsSpan(offset, 8), initiatorSessionId);
        offset += 8;
        localNodeId.WriteTo(unsignedBuf.AsSpan(offset, NodeId.ByteLength));
        offset += NodeId.ByteLength;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)localIdentity.Algorithm);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)pubKey.Length);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(unsignedBuf.AsSpan(offset, 2), (ushort)ephMlKemPub.Length);
        offset += 2;
        unsignedBuf[offset++] = (byte)cookie.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(unsignedBuf.AsSpan(offset, 8), timestampTicks);
        offset += 8;

        cookie.CopyTo(unsignedBuf.AsSpan(offset));
        offset += cookie.Length;
        pubKey.CopyTo(unsignedBuf.AsSpan(offset));
        offset += pubKey.Length;
        ephX25519Pub.CopyTo(unsignedBuf.AsSpan(offset));
        offset += ephX25519Pub.Length;
        ephMlKemPub.CopyTo(unsignedBuf.AsSpan(offset));

        var sigDigest = ComputeInitSignatureDigest(unsignedBuf);
        var signature = localIdentity.Sign(sigDigest);

        var full = new byte[unsignedLen + signature.Length];
        unsignedBuf.CopyTo(full, 0);
        signature.CopyTo(full, unsignedLen);
        return full;
    }

    private static byte[] ComputeInitSignatureDigest(ReadOnlySpan<byte> unsignedInit)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(InitTranscriptDomain);
        hasher.AppendData(unsignedInit);
        return hasher.GetHashAndReset();
    }

    private static byte[] ComputeRespSignatureDigest(ReadOnlySpan<byte> initPayload, ReadOnlySpan<byte> unsignedResp)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(RespTranscriptDomain);
        hasher.AppendData(initPayload);
        hasher.AppendData(unsignedResp);
        return hasher.GetHashAndReset();
    }

    private static (byte[] KeyI2R, byte[] KeyR2I) DeriveTrafficKeys(
        ReadOnlySpan<byte> initPayload,
        ReadOnlySpan<byte> respPayload,
        ReadOnlySpan<byte> ssX25519,
        ReadOnlySpan<byte> ssMlKem)
    {
        Span<byte> transcriptHash = stackalloc byte[32];
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            hasher.AppendData(initPayload);
            hasher.AppendData(respPayload);
            hasher.GetHashAndReset(transcriptHash);
        }

        Span<byte> ikm = stackalloc byte[ssX25519.Length + ssMlKem.Length];
        ssX25519.CopyTo(ikm);
        ssMlKem.CopyTo(ikm[ssX25519.Length..]);

        Span<byte> prk = stackalloc byte[32];
        HKDF.Extract(HashAlgorithmName.SHA256, ikm, transcriptHash, prk);

        Span<byte> okm = stackalloc byte[SessionKeyLength * 2];
        HKDF.Expand(HashAlgorithmName.SHA256, prk, okm, KeyExpansionInfo);

        return (okm[..SessionKeyLength].ToArray(), okm[SessionKeyLength..].ToArray());
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        byte acc = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            acc |= bytes[i];
        }

        return acc == 0;
    }

    private static void ValidateSuiteSupported(SuiteId suiteId, bool allowClassical)
    {
        switch (suiteId)
        {
            case SuiteId.HybridX25519MlKem768ChaCha20:
            case SuiteId.HybridX25519MlKem768Aes256Gcm:
                return;
            case SuiteId.ClassicalX25519ChaCha20 when allowClassical:
                return;
            default:
                throw new TransportException(TransportErrorCode.UnsupportedSuite, $"Cipher suite '{suiteId}' is not permitted.");
        }
    }
}
