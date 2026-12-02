using Laeradr.Isa.Model;
using Xunit;

namespace Laeradr.Isa.Tests;

public sealed class ModelUnitTests
{
    [Fact]
    public void ContentHash_HexAndBytesRoundTrip()
    {
        var hash = ContentHash.ComputeSha256("laeradr-isa-test"u8);
        var hex = hash.ToHexString();
        Assert.Equal(ContentHash.HexLength, hex.Length);
        Assert.Equal(hex, hash.ToString());

        Assert.True(ContentHash.TryParseHex(hex, out var parsedLower));
        Assert.Equal(hash, parsedLower);

        Assert.True(ContentHash.TryParseHex(hex.ToUpperInvariant(), out var parsedUpper));
        Assert.Equal(hash, parsedUpper);

        Assert.False(ContentHash.TryParseHex("abcd", out _));
        Assert.False(ContentHash.TryParseHex(new string('g', 64), out _));

        Assert.Throws<ArgumentException>(() => ContentHash.FromBytes(new byte[16]));
        Assert.Throws<ArgumentException>(() => hash.WriteTo(new byte[16]));
    }

    [Fact]
    public void RefTargetAndNodeDescriptor_PackingAndGuards()
    {
        var local = RefTarget.LocalTemplate(42);
        Assert.False(RefTarget.IsExternal(local));
        Assert.Equal(42u, RefTarget.GetIndex(local));

        var external = RefTarget.ExternalImport(7);
        Assert.True(RefTarget.IsExternal(external));
        Assert.Equal(7u, RefTarget.GetIndex(external));

        Assert.Throws<ArgumentOutOfRangeException>(() => RefTarget.LocalTemplate(0x8000_0000u));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefTarget.ExternalImport(0x8000_0000u));
        Assert.Throws<ArgumentOutOfRangeException>(() => NodeDescriptor.Dup(0));

        var proxy = NodeDescriptor.Proxy(12, 99999, 2);
        var (tile, slot, port) = NodeDescriptor.UnpackProxy(proxy.Payload);
        Assert.Equal((ushort)12, tile);
        Assert.Equal(99999u, slot);
        Assert.Equal((ushort)2, port);

        var cap = NodeDescriptor.Cap(123, 456, 7);
        var (target, gen) = NodeDescriptor.UnpackCap(cap.Payload);
        Assert.Equal(123u, target);
        Assert.Equal(456u, gen);
        Assert.Equal((ushort)7, cap.SubOpOrLabel);
    }
}
