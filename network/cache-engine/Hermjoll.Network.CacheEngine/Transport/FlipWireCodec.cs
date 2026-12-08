using System.Buffers.Binary;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;

namespace Hermjoll.Network.CacheEngine.Transport;

/// <summary>
/// Fixed 32-byte little-endian outer FLIP packet header ("HF"), also used verbatim as AEAD AAD.
/// </summary>
public readonly record struct FlipWireHeader(
    byte Version,
    PacketKind Kind,
    FlipPacketFlags Flags,
    byte HopLimit,
    byte Reserved,
    ulong SessionId,
    ulong PacketSeq,
    ushort PayloadLength,
    ulong SrcHintPacked)
{
    public const int ByteLength = 32;
    public const int AeadTagLength = 16;
    public const int DefaultWanMtu = 1200;
    public const int DefaultWanPort = 4318;
    public const ushort L2ProtocolTag = 0x88F0;
    public const byte CurrentVersion = 0x01;

    public bool IsEncrypted => (Flags & FlipPacketFlags.Encrypted) != 0;

    public bool IsFragmented => (Flags & FlipPacketFlags.Fragmented) != 0;

    public static ulong PackSrcHint(NodeId nodeId)
    {
        Span<byte> buf = stackalloc byte[8];
        nodeId.WriteSrcHint6(buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    public static ulong PackSrcHint(ReadOnlySpan<byte> sixBytes)
    {
        Span<byte> buf = stackalloc byte[8];
        sixBytes[..6].CopyTo(buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }
}

/// <summary>
/// Decoded inner session frame (8-byte InnerFrameHeader + payload).
/// </summary>
public readonly record struct InnerFrame(InnerFrameType FrameType, ushort Flags, ReadOnlyMemory<byte> Payload)
{
    public const int HeaderLength = 8;
}

/// <summary>
/// 256-packet sliding anti-replay window over strictly positive monotonic packet_seq numbers.
/// Check() is read-only; Accept() advances window state strictly after AEAD verification.
/// </summary>
public sealed class ReplayWindow
{
    public const int WindowSize = 256;

    private ulong _highestSeq;
    private ulong _w0;
    private ulong _w1;
    private ulong _w2;
    private ulong _w3;

    public ulong HighestSeq => _highestSeq;

    public bool Check(ulong packetSeq)
    {
        if (packetSeq == 0)
        {
            return false;
        }

        if (packetSeq > _highestSeq)
        {
            return true;
        }

        var diff = _highestSeq - packetSeq;
        if (diff >= WindowSize)
        {
            return false;
        }

        return !GetBit((int)diff);
    }

    public bool TryAccept(ulong packetSeq)
    {
        if (!Check(packetSeq))
        {
            return false;
        }

        Accept(packetSeq);
        return true;
    }

    public void Accept(ulong packetSeq)
    {
        if (packetSeq == 0)
        {
            return;
        }

        if (packetSeq > _highestSeq)
        {
            var shift = packetSeq - _highestSeq;
            if (shift >= WindowSize)
            {
                _w0 = 1UL;
                _w1 = 0;
                _w2 = 0;
                _w3 = 0;
            }
            else
            {
                ShiftLeft((int)shift);
                _w0 |= 1UL;
            }

            _highestSeq = packetSeq;
            return;
        }

        var diff = _highestSeq - packetSeq;
        if (diff < WindowSize)
        {
            SetBit((int)diff);
        }
    }

    private bool GetBit(int index) => (index >> 6) switch
    {
        0 => (_w0 & (1UL << (index & 63))) != 0,
        1 => (_w1 & (1UL << (index & 63))) != 0,
        2 => (_w2 & (1UL << (index & 63))) != 0,
        3 => (_w3 & (1UL << (index & 63))) != 0,
        _ => false,
    };

    private void SetBit(int index)
    {
        var mask = 1UL << (index & 63);
        switch (index >> 6)
        {
            case 0:
                _w0 |= mask;
                break;
            case 1:
                _w1 |= mask;
                break;
            case 2:
                _w2 |= mask;
                break;
            case 3:
                _w3 |= mask;
                break;
        }
    }

    private void ShiftLeft(int bits)
    {
        if (bits <= 0)
        {
            return;
        }

        if (bits >= 256)
        {
            _w0 = _w1 = _w2 = _w3 = 0;
            return;
        }

        var wordShift = bits >> 6;
        var bitShift = bits & 63;

        ulong nw0 = 0, nw1 = 0, nw2 = 0, nw3 = 0;
        switch (wordShift)
        {
            case 0:
                nw0 = _w0;
                nw1 = _w1;
                nw2 = _w2;
                nw3 = _w3;
                break;
            case 1:
                nw1 = _w0;
                nw2 = _w1;
                nw3 = _w2;
                break;
            case 2:
                nw2 = _w0;
                nw3 = _w1;
                break;
            case 3:
                nw3 = _w0;
                break;
        }

        if (bitShift != 0)
        {
            var inv = 64 - bitShift;
            nw3 = (nw3 << bitShift) | (nw2 >> inv);
            nw2 = (nw2 << bitShift) | (nw1 >> inv);
            nw1 = (nw1 << bitShift) | (nw0 >> inv);
            nw0 <<= bitShift;
        }

        _w0 = nw0;
        _w1 = nw1;
        _w2 = nw2;
        _w3 = nw3;
    }
}

/// <summary>
/// Wire codec for FlipWireHeader, AEAD-authenticated SessionData packets, and coalesced InnerFrames.
/// </summary>
public static class FlipWireCodec
{
    private static ReadOnlySpan<byte> Magic => "HF"u8;

    public static void WriteHeader(Span<byte> dest, FlipWireHeader header)
    {
        Magic.CopyTo(dest[..2]);
        dest[2] = header.Version;
        dest[3] = (byte)header.Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..6], (ushort)header.Flags);
        dest[6] = header.HopLimit;
        dest[7] = header.Reserved;
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..16], header.SessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], header.PacketSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[24..26], header.PayloadLength);

        Span<byte> hintBuf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(hintBuf, header.SrcHintPacked);
        hintBuf[..6].CopyTo(dest[26..32]);
    }

    public static bool TryDecodeHeader(ReadOnlySpan<byte> datagram, out FlipWireHeader header)
    {
        header = default;
        if (datagram.Length < FlipWireHeader.ByteLength)
        {
            return false;
        }

        if (datagram[0] != Magic[0] || datagram[1] != Magic[1])
        {
            return false;
        }

        var version = datagram[2];
        if (version != FlipWireHeader.CurrentVersion)
        {
            return false;
        }

        var kindByte = datagram[3];
        if (kindByte is < (byte)PacketKind.HandshakeInit or > (byte)PacketKind.SessionClose)
        {
            return false;
        }

        var flagsVal = BinaryPrimitives.ReadUInt16LittleEndian(datagram[4..6]);
        var hopLimit = datagram[6];
        var reserved = datagram[7];
        if (reserved != 0)
        {
            return false;
        }

        var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(datagram[8..16]);
        var packetSeq = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..24]);
        var payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(datagram[24..26]);
        var srcHint = FlipWireHeader.PackSrcHint(datagram[26..32]);

        var flags = (FlipPacketFlags)flagsVal;
        var expectedTotal = FlipWireHeader.ByteLength + payloadLen + ((flags & FlipPacketFlags.Encrypted) != 0 ? FlipWireHeader.AeadTagLength : 0);
        if (datagram.Length != expectedTotal)
        {
            return false;
        }

        var kind = (PacketKind)kindByte;
        if (kind is PacketKind.SessionData or PacketKind.SessionClose && (flags & FlipPacketFlags.Encrypted) == 0)
        {
            return false;
        }

        header = new FlipWireHeader(version, kind, flags, hopLimit, reserved, sessionId, packetSeq, payloadLen, srcHint);
        return true;
    }

    public static byte[] EncodePlainPacket(
        PacketKind kind,
        FlipPacketFlags flags,
        byte hopLimit,
        ulong sessionId,
        ulong packetSeq,
        NodeId srcNodeId,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ushort.MaxValue)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Payload length {payload.Length} exceeds u16 maximum.");
        }

        var result = new byte[FlipWireHeader.ByteLength + payload.Length];
        var header = new FlipWireHeader(
            FlipWireHeader.CurrentVersion,
            kind,
            flags & ~FlipPacketFlags.Encrypted,
            hopLimit,
            Reserved: 0,
            sessionId,
            packetSeq,
            (ushort)payload.Length,
            FlipWireHeader.PackSrcHint(srcNodeId));
        WriteHeader(result, header);
        payload.CopyTo(result.AsSpan(FlipWireHeader.ByteLength));
        return result;
    }

    public static byte[] EncodeEncryptedPacket(
        PacketKind kind,
        FlipPacketFlags extraFlags,
        byte hopLimit,
        ulong sessionId,
        ulong packetSeq,
        NodeId srcNodeId,
        SuiteId suiteId,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> plaintextPayload)
    {
        if (packetSeq == 0)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, "Encrypted packet_seq must be >= 1.");
        }

        if (plaintextPayload.Length > ushort.MaxValue)
        {
            throw new TransportException(TransportErrorCode.InvalidPacket, $"Plaintext payload {plaintextPayload.Length} exceeds u16 maximum.");
        }

        var result = new byte[FlipWireHeader.ByteLength + plaintextPayload.Length + FlipWireHeader.AeadTagLength];
        var header = new FlipWireHeader(
            FlipWireHeader.CurrentVersion,
            kind,
            extraFlags | FlipPacketFlags.Encrypted,
            hopLimit,
            Reserved: 0,
            sessionId,
            packetSeq,
            (ushort)plaintextPayload.Length,
            FlipWireHeader.PackSrcHint(srcNodeId));
        WriteHeader(result, header);

        Span<byte> nonce = stackalloc byte[12];
        WritePacketNonce(packetSeq, nonce);

        var cipherId = SuiteToCipher(suiteId);
        var ciphertext = result.AsSpan(FlipWireHeader.ByteLength, plaintextPayload.Length);
        var tag = result.AsSpan(FlipWireHeader.ByteLength + plaintextPayload.Length, FlipWireHeader.AeadTagLength);
        var aad = result.AsSpan(0, FlipWireHeader.ByteLength);
        ObjectEncryption.EncryptAead(cipherId, key, nonce, plaintextPayload, ciphertext, tag, aad);
        return result;
    }

    public static bool TryDecryptPacket(
        ReadOnlySpan<byte> datagram,
        FlipWireHeader header,
        SuiteId suiteId,
        ReadOnlySpan<byte> key,
        ReplayWindow replayWindow,
        out byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(replayWindow);
        plaintext = [];

        if (!header.IsEncrypted || header.PacketSeq == 0)
        {
            return false;
        }

        // Pre-check replay window without mutating state.
        if (!replayWindow.Check(header.PacketSeq))
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[12];
        WritePacketNonce(header.PacketSeq, nonce);

        var cipherId = SuiteToCipher(suiteId);
        var ciphertext = datagram.Slice(FlipWireHeader.ByteLength, header.PayloadLength);
        var tag = datagram.Slice(FlipWireHeader.ByteLength + header.PayloadLength, FlipWireHeader.AeadTagLength);
        var aad = datagram[..FlipWireHeader.ByteLength];

        var buffer = new byte[header.PayloadLength];
        try
        {
            ObjectEncryption.DecryptAead(cipherId, key, nonce, ciphertext, tag, buffer, aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        // Commit replay window strictly after AEAD authentication succeeds.
        replayWindow.Accept(header.PacketSeq);
        plaintext = buffer;
        return true;
    }

    public static byte[] EncodeInnerFrames(ReadOnlySpan<InnerFrame> frames)
    {
        var total = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            total += InnerFrame.HeaderLength + frames[i].Payload.Length;
        }

        var output = new byte[total];
        var offset = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            var f = frames[i];
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset, 2), (ushort)f.FrameType);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset + 2, 2), f.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset + 4, 4), (uint)f.Payload.Length);
            offset += InnerFrame.HeaderLength;
            f.Payload.Span.CopyTo(output.AsSpan(offset));
            offset += f.Payload.Length;
        }

        return output;
    }

    public static IReadOnlyList<InnerFrame> DecodeInnerFrames(ReadOnlyMemory<byte> payload)
    {
        var list = new List<InnerFrame>();
        var span = payload.Span;
        var offset = 0;
        while (offset < span.Length)
        {
            if (span.Length - offset < InnerFrame.HeaderLength)
            {
                throw new TransportException(TransportErrorCode.InvalidPacket, "Truncated InnerFrameHeader.");
            }

            var frameType = (InnerFrameType)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset + 2, 2));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 4, 4));
            offset += InnerFrame.HeaderLength;

            if (length > (uint)(span.Length - offset))
            {
                throw new TransportException(TransportErrorCode.InvalidPacket, "InnerFrame length exceeds packet payload.");
            }

            list.Add(new InnerFrame(frameType, flags, payload.Slice(offset, (int)length)));
            offset += (int)length;
        }

        return list;
    }

    public static CipherId SuiteToCipher(SuiteId suiteId) => suiteId switch
    {
        SuiteId.HybridX25519MlKem768ChaCha20 => CipherId.ChaCha20Poly1305,
        SuiteId.ClassicalX25519ChaCha20 => CipherId.ChaCha20Poly1305,
        SuiteId.HybridX25519MlKem768Aes256Gcm => CipherId.Aes256Gcm,
        _ => throw new TransportException(TransportErrorCode.UnsupportedSuite, $"Unsupported cipher suite '{suiteId}'."),
    };

    private static void WritePacketNonce(ulong packetSeq, Span<byte> nonce12)
    {
        nonce12[0] = 0;
        nonce12[1] = 0;
        nonce12[2] = 0;
        nonce12[3] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce12[4..12], packetSeq);
    }
}
