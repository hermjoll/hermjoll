using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Truthful, read-only, zero-secret capability metadata returned by InspectCap (0x0008)
/// and InspectPort.ReadCapabilityInventory (SPEC-HERMJOLLOS-CAPABILITY-MODEL Section 5).
/// </summary>
public sealed record CapDescriptor(
    OsResourceKind ResourceKind,
    CapPermissions EffectivePerms,
    ulong EffectiveNotAfterTicks,
    ushort DelegationDepth,
    bool IsRevocable,
    bool IsRemote,
    ImmutableArray<Caveat> Caveats,
    string DisplayLabel)
{
    public const int FixedHeaderBytes = 82;
    public const int DisplayLabelBytes = 64;

    public byte[] Encode()
    {
        var caveats = Caveats.IsDefault ? [] : Caveats;
        var caveatsLength = 0;
        for (var i = 0; i < caveats.Length; i++)
        {
            caveatsLength += caveats[i].EncodedLength;
        }

        var output = new byte[FixedHeaderBytes + caveatsLength];
        var span = output.AsSpan();

        BinaryPrimitives.WriteUInt16LittleEndian(span[0..2], (ushort)ResourceKind);
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..4], (ushort)EffectivePerms);
        BinaryPrimitives.WriteUInt64LittleEndian(span[4..12], EffectiveNotAfterTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..14], DelegationDepth);
        span[14] = IsRevocable ? (byte)1 : (byte)0;
        span[15] = IsRemote ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..18], (ushort)caveats.Length);

        var labelSpan = span.Slice(18, DisplayLabelBytes);
        labelSpan.Clear();
        if (!string.IsNullOrEmpty(DisplayLabel))
        {
            var utf8 = Encoding.UTF8.GetBytes(DisplayLabel);
            var copyLen = Math.Min(utf8.Length, DisplayLabelBytes);
            utf8.AsSpan(0, copyLen).CopyTo(labelSpan);
        }

        var cursor = FixedHeaderBytes;
        for (var i = 0; i < caveats.Length; i++)
        {
            caveats[i].WriteTo(span[cursor..]);
            cursor += caveats[i].EncodedLength;
        }

        return output;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, [NotNullWhen(true)] out CapDescriptor? descriptor)
    {
        descriptor = null;
        if (source.Length < FixedHeaderBytes)
        {
            return false;
        }

        var resourceKind = (OsResourceKind)BinaryPrimitives.ReadUInt16LittleEndian(source[0..2]);
        var effectivePerms = (CapPermissions)BinaryPrimitives.ReadUInt16LittleEndian(source[2..4]);
        var notAfter = BinaryPrimitives.ReadUInt64LittleEndian(source[4..12]);
        var depth = BinaryPrimitives.ReadUInt16LittleEndian(source[12..14]);
        var isRevocable = source[14] != 0;
        var isRemote = source[15] != 0;
        var caveatCount = BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]);

        var labelSlice = source.Slice(18, DisplayLabelBytes);
        var zeroIdx = labelSlice.IndexOf((byte)0);
        if (zeroIdx >= 0)
        {
            labelSlice = labelSlice[..zeroIdx];
        }

        var label = Encoding.UTF8.GetString(labelSlice);

        var cursor = FixedHeaderBytes;
        var builder = ImmutableArray.CreateBuilder<Caveat>(caveatCount);
        for (var i = 0; i < caveatCount; i++)
        {
            if (!Caveat.TryDecode(source[cursor..], out var cav, out var consumed, out _))
            {
                return false;
            }

            builder.Add(cav);
            cursor += consumed;
        }

        if (cursor != source.Length)
        {
            return false;
        }

        descriptor = new CapDescriptor(
            resourceKind,
            effectivePerms,
            notAfter,
            depth,
            isRevocable,
            isRemote,
            builder.MoveToImmutable(),
            label);
        return true;
    }
}
