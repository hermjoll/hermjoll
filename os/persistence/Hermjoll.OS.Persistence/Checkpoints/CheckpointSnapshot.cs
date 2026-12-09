using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Persistence.ChipMem;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.Checkpoints;

/// <summary>
/// Flags stored in the 176-byte canonical "HCHK" CheckpointSnapshot header
/// (SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 2.1). Unknown bits MUST fail closed.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE flags field.")]
public enum CheckpointFlags
{
    None = 0,
    IsCausalBarrier = 1 << 0,
    IsEncryptedReadCap = 1 << 1,
}

/// <summary>
/// Member compartment checkpoint reference carried inside a cross-compartment causal barrier snapshot.
/// </summary>
public readonly record struct WorkspaceBarrierMember(
    ulong CompartmentId,
    ContentHash CheckpointHash,
    ContentHash SignedRootHash);

/// <summary>
/// In-flight inter-compartment message captured at a Lamport-epoch workspace barrier cut.
/// </summary>
public sealed record InFlightMessageRecord(
    ulong SenderCompartmentId,
    ulong TargetCompartmentId,
    ulong Opcode,
    ulong ClockTicks,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Canonical entry inside a checkpoint's region table mapping RegionId -> (ContentHash, ReadCap?, metadata).
/// </summary>
public readonly record struct PersistedRegionRecord(
    byte RegionId,
    ushort TileId,
    PinClass PinClass,
    uint SlotCount,
    int TargetReplicationFactor,
    ContentHash RegionImageHash,
    ReadCap? ReadCap);

/// <summary>
/// Classification of persisted capabilities inside a checkpoint's cap_table_root.
/// Raw ephemeral HardwareCap actor pointers are NEVER persisted.
/// </summary>
public enum PersistedCapabilityKind
{
    None = 0,
    ReadCap = 1,
    CapToken = 2,
    LogicalService = 3,
    EphemeralHardwareMarker = 4,
}

/// <summary>
/// One persisted capability entry stored inside cap_table_root.
/// </summary>
public sealed record PersistedCapabilityRecord(
    PersistedCapabilityKind Kind,
    OsResourceKind ResourceKind,
    CapPermissions Permissions,
    string DisplayLabel,
    ReadCap? ReadCap = null,
    ReadOnlyMemory<byte> CapTokenBytes = default,
    string LogicalServiceName = "");

/// <summary>
/// Canonical binary "HCHK" CheckpointSnapshot (fixed 176-byte header + optional authenticated
/// sealed key-bag and causal-barrier member/message sections) per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 2.1.
/// </summary>
public sealed record CheckpointSnapshot(
    ushort Version,
    CheckpointFlags Flags,
    ulong CompartmentId,
    ulong CheckpointSeq,
    ulong ClockTicks,
    ContentHash PrevCheckpointHash,
    ContentHash CodeBundleHash,
    ContentHash RegionTableRoot,
    ContentHash CapTableRoot,
    ulong DeltaLogAnchorSeq,
    uint RegionCount,
    uint DirtyRegionCount,
    ReadOnlyMemory<byte> SealedKeyBag = default,
    ImmutableArray<WorkspaceBarrierMember> BarrierMembers = default,
    ImmutableArray<InFlightMessageRecord> InFlightMessages = default)
{
    public const int HeaderByteLength = 176;
    public const ushort CurrentVersion = 1;
    public const ushort AllowedFlagsMask = (ushort)(CheckpointFlags.IsCausalBarrier | CheckpointFlags.IsEncryptedReadCap);

    private static ReadOnlySpan<byte> Magic => "HCHK"u8;
    private static ReadOnlySpan<byte> RegionTableMagic => "HRGT"u8;
    private static ReadOnlySpan<byte> CapTableMagic => "HCPT"u8;
    private static ReadOnlySpan<byte> InFlightMsgMagic => "HMSG"u8;
    private static ReadOnlySpan<byte> KeySealAadPrefix => "HCHK-KEYSEAL-V1\0"u8;

    public bool IsCausalBarrier => (Flags & CheckpointFlags.IsCausalBarrier) != 0;

    public bool IsEncryptedReadCap => (Flags & CheckpointFlags.IsEncryptedReadCap) != 0;

    /// <summary>
    /// Encodes the exact 176-byte canonical "HCHK" header.
    /// </summary>
    public void WriteHeaderTo(Span<byte> destination)
    {
        if (destination.Length < HeaderByteLength)
        {
            throw new ArgumentException($"Destination must be at least {HeaderByteLength} bytes.", nameof(destination));
        }

        Magic.CopyTo(destination[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], (ushort)Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], CompartmentId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], CheckpointSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], ClockTicks);
        PrevCheckpointHash.WriteTo(destination[32..64]);
        CodeBundleHash.WriteTo(destination[64..96]);
        RegionTableRoot.WriteTo(destination[96..128]);
        CapTableRoot.WriteTo(destination[128..160]);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[160..168], DeltaLogAnchorSeq);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[168..172], RegionCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[172..176], DirtyRegionCount);
    }

    /// <summary>
    /// Encodes the full canonical "HCHK" payload (exact 176 bytes when no extension sections are present).
    /// </summary>
    public byte[] EncodePayload()
    {
        var members = BarrierMembers.IsDefault ? [] : BarrierMembers;
        var messages = InFlightMessages.IsDefault ? [] : InFlightMessages;
        var hasExtension = !SealedKeyBag.IsEmpty || !members.IsEmpty || !messages.IsEmpty;

        if (!hasExtension)
        {
            var headerOnly = new byte[HeaderByteLength];
            WriteHeaderTo(headerOnly);
            return headerOnly;
        }

        var extSize = 12 // keyBagLen(4) + memberCount(4) + messageCount(4)
            + SealedKeyBag.Length
            + (members.Length * (8 + ContentHash.ByteLength + ContentHash.ByteLength));

        for (var i = 0; i < messages.Length; i++)
        {
            extSize = checked(extSize + 36 + messages[i].Payload.Length);
        }

        var buffer = new byte[HeaderByteLength + extSize];
        WriteHeaderTo(buffer);

        var span = buffer.AsSpan();
        var cursor = HeaderByteLength;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), (uint)SealedKeyBag.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), (uint)members.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 8, 4), (uint)messages.Length);
        cursor += 12;

        if (!SealedKeyBag.IsEmpty)
        {
            SealedKeyBag.Span.CopyTo(span.Slice(cursor, SealedKeyBag.Length));
            cursor += SealedKeyBag.Length;
        }

        for (var i = 0; i < members.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor, 8), members[i].CompartmentId);
            members[i].CheckpointHash.WriteTo(span.Slice(cursor + 8, ContentHash.ByteLength));
            members[i].SignedRootHash.WriteTo(span.Slice(cursor + 8 + ContentHash.ByteLength, ContentHash.ByteLength));
            cursor += 8 + (ContentHash.ByteLength * 2);
        }

        for (var i = 0; i < messages.Length; i++)
        {
            var msg = messages[i];
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor, 8), msg.SenderCompartmentId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 8, 8), msg.TargetCompartmentId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 16, 8), msg.Opcode);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 24, 8), msg.ClockTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 32, 4), (uint)msg.Payload.Length);
            cursor += 36;
            if (!msg.Payload.IsEmpty)
            {
                msg.Payload.Span.CopyTo(span.Slice(cursor, msg.Payload.Length));
                cursor += msg.Payload.Length;
            }
        }

        return buffer;
    }

    public static bool TryDecodePayload(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out CheckpointSnapshot? snapshot,
        out ushort errorCode)
    {
        snapshot = null;
        errorCode = PersistenceErrorCodes.CheckpointCorrupted;

        if (source.Length < HeaderByteLength || !source[0..4].SequenceEqual(Magic))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        if (version != CurrentVersion)
        {
            return false;
        }

        var rawFlags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]);
        if ((rawFlags & ~AllowedFlagsMask) != 0)
        {
            // Fail-closed on unknown flags bits per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 2.1.
            return false;
        }

        var compartmentId = BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]);
        var checkpointSeq = BinaryPrimitives.ReadUInt64LittleEndian(source[16..24]);
        if (checkpointSeq == 0)
        {
            return false;
        }

        var clockTicks = BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]);
        var prevHash = ContentHash.FromBytes(source[32..64]);
        var codeBundleHash = ContentHash.FromBytes(source[64..96]);
        var regionTableRoot = ContentHash.FromBytes(source[96..128]);
        var capTableRoot = ContentHash.FromBytes(source[128..160]);
        var deltaAnchorSeq = BinaryPrimitives.ReadUInt64LittleEndian(source[160..168]);
        var regionCount = BinaryPrimitives.ReadUInt32LittleEndian(source[168..172]);
        var dirtyRegionCount = BinaryPrimitives.ReadUInt32LittleEndian(source[172..176]);

        if (dirtyRegionCount > regionCount)
        {
            return false;
        }

        var sealedKeyBag = ReadOnlyMemory<byte>.Empty;
        var members = ImmutableArray<WorkspaceBarrierMember>.Empty;
        var messages = ImmutableArray<InFlightMessageRecord>.Empty;

        if (source.Length > HeaderByteLength)
        {
            var cursor = HeaderByteLength;
            if (source.Length - cursor < 12)
            {
                return false;
            }

            var keyBagLen = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            var memberCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
            var msgCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 8, 4));
            cursor += 12;

            if (keyBagLen > (uint)(source.Length - cursor))
            {
                return false;
            }

            if (keyBagLen > 0)
            {
                sealedKeyBag = source.Slice(cursor, (int)keyBagLen).ToArray();
                cursor += (int)keyBagLen;
            }

            var memberBytes = (long)memberCount * (8 + (ContentHash.ByteLength * 2));
            if (memberBytes > source.Length - cursor)
            {
                return false;
            }

            if (memberCount > 0)
            {
                var mb = ImmutableArray.CreateBuilder<WorkspaceBarrierMember>((int)memberCount);
                for (var i = 0; i < (int)memberCount; i++)
                {
                    var mCompId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor, 8));
                    var mChkHash = ContentHash.FromBytes(source.Slice(cursor + 8, ContentHash.ByteLength));
                    var mRootHash = ContentHash.FromBytes(source.Slice(cursor + 8 + ContentHash.ByteLength, ContentHash.ByteLength));
                    mb.Add(new WorkspaceBarrierMember(mCompId, mChkHash, mRootHash));
                    cursor += 8 + (ContentHash.ByteLength * 2);
                }

                members = mb.MoveToImmutable();
            }

            if ((long)msgCount * 36 > source.Length - cursor)
            {
                return false;
            }

            if (msgCount > 0)
            {
                var msgBuilder = ImmutableArray.CreateBuilder<InFlightMessageRecord>((int)msgCount);
                for (var i = 0; i < (int)msgCount; i++)
                {
                    if (source.Length - cursor < 36)
                    {
                        return false;
                    }

                    var senderId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor, 8));
                    var targetId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 8, 8));
                    var opcode = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 16, 8));
                    var ticks = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 24, 8));
                    var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 32, 4));
                    cursor += 36;
                    if (payloadLen > (uint)(source.Length - cursor))
                    {
                        return false;
                    }

                    var payload = payloadLen == 0 ? ReadOnlyMemory<byte>.Empty : source.Slice(cursor, (int)payloadLen).ToArray();
                    cursor += (int)payloadLen;
                    msgBuilder.Add(new InFlightMessageRecord(senderId, targetId, opcode, ticks, payload));
                }

                messages = msgBuilder.MoveToImmutable();
            }

            if (cursor != source.Length)
            {
                return false;
            }
        }

        snapshot = new CheckpointSnapshot(
            version,
            (CheckpointFlags)rawFlags,
            compartmentId,
            checkpointSeq,
            clockTicks,
            prevHash,
            codeBundleHash,
            regionTableRoot,
            capTableRoot,
            deltaAnchorSeq,
            regionCount,
            dirtyRegionCount,
            sealedKeyBag,
            members,
            messages);
        errorCode = PersistenceErrorCodes.None;
        return true;
    }

    /// <summary>
    /// Seals the two 68-byte ReadCaps (region table and cap table) with ChaCha20-Poly1305 under
    /// the compartment's 32-byte storage key so zero ReadCap keys ever appear in plaintext on T2/T3.
    /// </summary>
    public static byte[] SealTableReadCaps(
        ReadOnlySpan<byte> compartmentStorageKey,
        ulong compartmentId,
        ulong checkpointSeq,
        ReadCap regionTableCap,
        ReadCap capTableCap)
    {
        if (compartmentStorageKey.Length != ReadCap.KeyByteLength)
        {
            throw new ArgumentException($"Compartment storage key must be {ReadCap.KeyByteLength} bytes.", nameof(compartmentStorageKey));
        }

        Span<byte> plaintext = stackalloc byte[ReadCap.ByteLength * 2];
        regionTableCap.WriteTo(plaintext[..ReadCap.ByteLength]);
        capTableCap.WriteTo(plaintext[ReadCap.ByteLength..]);

        Span<byte> aad = stackalloc byte[KeySealAadPrefix.Length + 16];
        BuildKeySealAad(compartmentId, checkpointSeq, aad);

        var output = new byte[ObjectEncryption.NonceLength + plaintext.Length + ObjectEncryption.TagLength];
        var nonce = output.AsSpan(0, ObjectEncryption.NonceLength);
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = output.AsSpan(ObjectEncryption.NonceLength, plaintext.Length);
        var tag = output.AsSpan(ObjectEncryption.NonceLength + plaintext.Length, ObjectEncryption.TagLength);

        using var aead = new ChaCha20Poly1305(compartmentStorageKey);
        aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    public static bool TryUnsealTableReadCaps(
        ReadOnlySpan<byte> compartmentStorageKey,
        ulong compartmentId,
        ulong checkpointSeq,
        ReadOnlySpan<byte> sealedKeyBag,
        out ReadCap regionTableCap,
        out ReadCap capTableCap)
    {
        regionTableCap = default;
        capTableCap = default;

        const int expectedLen = ObjectEncryption.NonceLength + (ReadCap.ByteLength * 2) + ObjectEncryption.TagLength;
        if (compartmentStorageKey.Length != ReadCap.KeyByteLength || sealedKeyBag.Length != expectedLen)
        {
            return false;
        }

        Span<byte> aad = stackalloc byte[KeySealAadPrefix.Length + 16];
        BuildKeySealAad(compartmentId, checkpointSeq, aad);

        var nonce = sealedKeyBag[..ObjectEncryption.NonceLength];
        var ciphertext = sealedKeyBag.Slice(ObjectEncryption.NonceLength, ReadCap.ByteLength * 2);
        var tag = sealedKeyBag.Slice(ObjectEncryption.NonceLength + (ReadCap.ByteLength * 2), ObjectEncryption.TagLength);
        Span<byte> plaintext = stackalloc byte[ReadCap.ByteLength * 2];

        try
        {
            using var aead = new ChaCha20Poly1305(compartmentStorageKey);
            aead.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        regionTableCap = ReadCap.FromBytes(plaintext[..ReadCap.ByteLength]);
        capTableCap = ReadCap.FromBytes(plaintext[ReadCap.ByteLength..]);
        return true;
    }

    /// <summary>
    /// Seals a single 68-byte ReadCap (e.g., encrypted workspace InFlightMessages blob) with ChaCha20-Poly1305.
    /// </summary>
    public static byte[] SealSingleReadCap(
        ReadOnlySpan<byte> storageKey,
        ulong scopeId,
        ulong seq,
        ReadCap readCap)
    {
        if (storageKey.Length != ReadCap.KeyByteLength)
        {
            throw new ArgumentException($"Storage key must be {ReadCap.KeyByteLength} bytes.", nameof(storageKey));
        }

        Span<byte> plaintext = stackalloc byte[ReadCap.ByteLength];
        readCap.WriteTo(plaintext);

        Span<byte> aad = stackalloc byte[KeySealAadPrefix.Length + 16];
        BuildKeySealAad(scopeId, seq, aad);

        var output = new byte[ObjectEncryption.NonceLength + ReadCap.ByteLength + ObjectEncryption.TagLength];
        var nonce = output.AsSpan(0, ObjectEncryption.NonceLength);
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = output.AsSpan(ObjectEncryption.NonceLength, ReadCap.ByteLength);
        var tag = output.AsSpan(ObjectEncryption.NonceLength + ReadCap.ByteLength, ObjectEncryption.TagLength);

        using var aead = new ChaCha20Poly1305(storageKey);
        aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    public static bool TryUnsealSingleReadCap(
        ReadOnlySpan<byte> storageKey,
        ulong scopeId,
        ulong seq,
        ReadOnlySpan<byte> sealedKeyBag,
        out ReadCap readCap)
    {
        readCap = default;

        const int expectedLen = ObjectEncryption.NonceLength + ReadCap.ByteLength + ObjectEncryption.TagLength;
        if (storageKey.Length != ReadCap.KeyByteLength || sealedKeyBag.Length != expectedLen)
        {
            return false;
        }

        Span<byte> aad = stackalloc byte[KeySealAadPrefix.Length + 16];
        BuildKeySealAad(scopeId, seq, aad);

        var nonce = sealedKeyBag[..ObjectEncryption.NonceLength];
        var ciphertext = sealedKeyBag.Slice(ObjectEncryption.NonceLength, ReadCap.ByteLength);
        var tag = sealedKeyBag.Slice(ObjectEncryption.NonceLength + ReadCap.ByteLength, ObjectEncryption.TagLength);
        Span<byte> plaintext = stackalloc byte[ReadCap.ByteLength];

        try
        {
            using var aead = new ChaCha20Poly1305(storageKey);
            aead.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        readCap = ReadCap.FromBytes(plaintext);
        return true;
    }

    /// <summary>
    /// Canonical binary codec for workspace barrier InFlightMessages (encrypted inside a ReadCap RawLeaf
    /// whenever any participating workspace compartment is encrypted).
    /// </summary>
    public static byte[] EncodeInFlightMessages(ReadOnlySpan<InFlightMessageRecord> messages)
    {
        var total = 8; // magic(4) + count(4)
        for (var i = 0; i < messages.Length; i++)
        {
            total = checked(total + 36 + messages[i].Payload.Length);
        }

        var buffer = new byte[total];
        var span = buffer.AsSpan();
        InFlightMsgMagic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)messages.Length);

        var cursor = 8;
        for (var i = 0; i < messages.Length; i++)
        {
            var msg = messages[i];
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor, 8), msg.SenderCompartmentId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 8, 8), msg.TargetCompartmentId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 16, 8), msg.Opcode);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(cursor + 24, 8), msg.ClockTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 32, 4), (uint)msg.Payload.Length);
            cursor += 36;
            if (!msg.Payload.IsEmpty)
            {
                msg.Payload.Span.CopyTo(span.Slice(cursor, msg.Payload.Length));
                cursor += msg.Payload.Length;
            }
        }

        return buffer;
    }

    public static bool TryDecodeInFlightMessages(
        ReadOnlySpan<byte> source,
        out ImmutableArray<InFlightMessageRecord> messages)
    {
        messages = [];
        if (source.Length < 8 || !source[0..4].SequenceEqual(InFlightMsgMagic))
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var cursor = 8;
        if ((long)count * 36 > source.Length - cursor)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<InFlightMessageRecord>((int)count);
        for (uint i = 0; i < count; i++)
        {
            if (source.Length - cursor < 36)
            {
                return false;
            }

            var senderId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor, 8));
            var targetId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 8, 8));
            var opcode = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 16, 8));
            var ticks = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(cursor + 24, 8));
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 32, 4));
            cursor += 36;
            if (payloadLen > (uint)(source.Length - cursor))
            {
                return false;
            }

            var payload = payloadLen == 0 ? ReadOnlyMemory<byte>.Empty : source.Slice(cursor, (int)payloadLen).ToArray();
            cursor += (int)payloadLen;
            builder.Add(new InFlightMessageRecord(senderId, targetId, opcode, ticks, payload));
        }

        if (cursor != source.Length)
        {
            return false;
        }

        messages = builder.ToImmutable();
        return true;
    }

    /// <summary>
    /// Encodes a canonical region table mapping RegionId -> (RegionImage ContentHash, ReadCap?, metadata).
    /// </summary>
    public static byte[] EncodeRegionTable(ReadOnlySpan<PersistedRegionRecord> records)
    {
        var total = 8; // magic(4) + count(4)
        for (var i = 0; i < records.Length; i++)
        {
            total += 1 + 2 + 1 + 4 + 4 + ContentHash.ByteLength + 1 + (records[i].ReadCap.HasValue ? ReadCap.ByteLength : 0);
        }

        var buffer = new byte[total];
        var span = buffer.AsSpan();
        RegionTableMagic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)records.Length);

        var cursor = 8;
        for (var i = 0; i < records.Length; i++)
        {
            var r = records[i];
            span[cursor] = r.RegionId;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 1, 2), r.TileId);
            span[cursor + 3] = (byte)r.PinClass;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor + 4, 4), r.SlotCount);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor + 8, 4), r.TargetReplicationFactor);
            r.RegionImageHash.WriteTo(span.Slice(cursor + 12, ContentHash.ByteLength));
            cursor += 12 + ContentHash.ByteLength;
            if (r.ReadCap is ReadCap cap)
            {
                span[cursor++] = 1;
                cap.WriteTo(span.Slice(cursor, ReadCap.ByteLength));
                cursor += ReadCap.ByteLength;
            }
            else
            {
                span[cursor++] = 0;
            }
        }

        return buffer;
    }

    public static bool TryDecodeRegionTable(
        ReadOnlySpan<byte> source,
        out ImmutableArray<PersistedRegionRecord> records)
    {
        records = [];
        if (source.Length < 8 || !source[0..4].SequenceEqual(RegionTableMagic))
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var cursor = 8;
        var builder = ImmutableArray.CreateBuilder<PersistedRegionRecord>((int)Math.Min(count, 4096u));

        for (uint i = 0; i < count; i++)
        {
            if (source.Length - cursor < 13 + ContentHash.ByteLength)
            {
                return false;
            }

            var regionId = source[cursor];
            var tileId = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(cursor + 1, 2));
            var pinRaw = source[cursor + 3];
            if (pinRaw > (byte)PinClass.ReplicatedNet)
            {
                return false;
            }

            var slotCount = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor + 4, 4));
            var targetRf = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(cursor + 8, 4));
            if (targetRf < 1)
            {
                return false;
            }

            var hash = ContentHash.FromBytes(source.Slice(cursor + 12, ContentHash.ByteLength));
            cursor += 12 + ContentHash.ByteLength;
            var hasCap = source[cursor++];
            ReadCap? readCap = null;
            if (hasCap == 1)
            {
                if (source.Length - cursor < ReadCap.ByteLength)
                {
                    return false;
                }

                readCap = ReadCap.FromBytes(source.Slice(cursor, ReadCap.ByteLength));
                cursor += ReadCap.ByteLength;
            }
            else if (hasCap != 0)
            {
                return false;
            }

            builder.Add(new PersistedRegionRecord(regionId, tileId, (PinClass)pinRaw, slotCount, targetRf, hash, readCap));
        }

        if (cursor != source.Length)
        {
            return false;
        }

        records = builder.ToImmutable();
        return true;
    }

    /// <summary>
    /// Encodes a canonical persisted OsCap table (ReadCaps, CapTokens, logical service references,
    /// and non-pointer ephemeral hardware markers — never raw HardwareCap actor pointers).
    /// </summary>
    public static byte[] EncodeCapTable(ReadOnlySpan<PersistedCapabilityRecord> records)
    {
        var labelBytes = new byte[records.Length][];
        var svcBytes = new byte[records.Length][];
        var total = 8; // magic(4) + count(4)

        for (var i = 0; i < records.Length; i++)
        {
            var r = records[i];
            labelBytes[i] = string.IsNullOrEmpty(r.DisplayLabel) ? [] : Encoding.UTF8.GetBytes(r.DisplayLabel);
            svcBytes[i] = string.IsNullOrEmpty(r.LogicalServiceName) ? [] : Encoding.UTF8.GetBytes(r.LogicalServiceName);

            var payloadLen = r.Kind switch
            {
                PersistedCapabilityKind.ReadCap => ReadCap.ByteLength,
                PersistedCapabilityKind.CapToken => r.CapTokenBytes.Length,
                PersistedCapabilityKind.LogicalService => svcBytes[i].Length,
                PersistedCapabilityKind.EphemeralHardwareMarker => 0,
                _ => throw new ArgumentException($"Unsupported persisted capability kind '{r.Kind}'.", nameof(records)),
            };

            total = checked(total + 1 + 2 + 2 + 2 + labelBytes[i].Length + 4 + payloadLen);
        }

        var buffer = new byte[total];
        var span = buffer.AsSpan();
        CapTableMagic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)records.Length);

        var cursor = 8;
        for (var i = 0; i < records.Length; i++)
        {
            var r = records[i];
            span[cursor] = (byte)r.Kind;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 1, 2), (ushort)r.ResourceKind);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 3, 2), (ushort)r.Permissions);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 5, 2), (ushort)labelBytes[i].Length);
            cursor += 7;

            if (labelBytes[i].Length > 0)
            {
                labelBytes[i].AsSpan().CopyTo(span.Slice(cursor, labelBytes[i].Length));
                cursor += labelBytes[i].Length;
            }

            switch (r.Kind)
            {
                case PersistedCapabilityKind.ReadCap:
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), ReadCap.ByteLength);
                    cursor += 4;
                    r.ReadCap!.Value.WriteTo(span.Slice(cursor, ReadCap.ByteLength));
                    cursor += ReadCap.ByteLength;
                    break;

                case PersistedCapabilityKind.CapToken:
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), (uint)r.CapTokenBytes.Length);
                    cursor += 4;
                    if (!r.CapTokenBytes.IsEmpty)
                    {
                        r.CapTokenBytes.Span.CopyTo(span.Slice(cursor, r.CapTokenBytes.Length));
                        cursor += r.CapTokenBytes.Length;
                    }

                    break;

                case PersistedCapabilityKind.LogicalService:
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), (uint)svcBytes[i].Length);
                    cursor += 4;
                    if (svcBytes[i].Length > 0)
                    {
                        svcBytes[i].AsSpan().CopyTo(span.Slice(cursor, svcBytes[i].Length));
                        cursor += svcBytes[i].Length;
                    }

                    break;

                case PersistedCapabilityKind.EphemeralHardwareMarker:
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(cursor, 4), 0u);
                    cursor += 4;
                    break;
            }
        }

        return buffer;
    }

    public static bool TryDecodeCapTable(
        ReadOnlySpan<byte> source,
        out ImmutableArray<PersistedCapabilityRecord> records)
    {
        records = [];
        if (source.Length < 8 || !source[0..4].SequenceEqual(CapTableMagic))
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var cursor = 8;
        var builder = ImmutableArray.CreateBuilder<PersistedCapabilityRecord>((int)Math.Min(count, 4096u));

        for (uint i = 0; i < count; i++)
        {
            if (source.Length - cursor < 11)
            {
                return false;
            }

            var kindRaw = source[cursor];
            if (kindRaw is < (byte)PersistedCapabilityKind.ReadCap or > (byte)PersistedCapabilityKind.EphemeralHardwareMarker)
            {
                return false;
            }

            var kind = (PersistedCapabilityKind)kindRaw;
            var resKind = (OsResourceKind)BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(cursor + 1, 2));
            var perms = (CapPermissions)BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(cursor + 3, 2));
            var labelLen = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(cursor + 5, 2));
            cursor += 7;

            if (source.Length - cursor < labelLen + 4)
            {
                return false;
            }

            var label = labelLen == 0 ? string.Empty : Encoding.UTF8.GetString(source.Slice(cursor, labelLen));
            cursor += labelLen;

            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(cursor, 4));
            cursor += 4;

            if (payloadLen > (uint)(source.Length - cursor))
            {
                return false;
            }

            var payload = source.Slice(cursor, (int)payloadLen);
            cursor += (int)payloadLen;

            switch (kind)
            {
                case PersistedCapabilityKind.ReadCap:
                    if (payload.Length != ReadCap.ByteLength)
                    {
                        return false;
                    }

                    builder.Add(new PersistedCapabilityRecord(kind, resKind, perms, label, ReadCap.FromBytes(payload)));
                    break;

                case PersistedCapabilityKind.CapToken:
                    if (payload.Length == 0)
                    {
                        return false;
                    }

                    builder.Add(new PersistedCapabilityRecord(kind, resKind, perms, label, CapTokenBytes: payload.ToArray()));
                    break;

                case PersistedCapabilityKind.LogicalService:
                    var svcName = payload.Length == 0 ? string.Empty : Encoding.UTF8.GetString(payload);
                    builder.Add(new PersistedCapabilityRecord(kind, resKind, perms, label, LogicalServiceName: svcName));
                    break;

                case PersistedCapabilityKind.EphemeralHardwareMarker:
                    if (payload.Length != 0)
                    {
                        return false;
                    }

                    builder.Add(new PersistedCapabilityRecord(kind, resKind, perms, label));
                    break;
            }
        }

        if (cursor != source.Length)
        {
            return false;
        }

        records = builder.ToImmutable();
        return true;
    }

    private static void BuildKeySealAad(ulong compartmentId, ulong checkpointSeq, Span<byte> destination)
    {
        KeySealAadPrefix.CopyTo(destination[..KeySealAadPrefix.Length]);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(KeySealAadPrefix.Length, 8), compartmentId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(KeySealAadPrefix.Length + 8, 8), checkpointSeq);
    }
}
