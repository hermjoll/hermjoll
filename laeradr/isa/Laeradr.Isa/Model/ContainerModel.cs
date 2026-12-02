using System.Collections.Immutable;

namespace Laeradr.Isa.Model;

public readonly record struct ImportEntry(ContentHash Hash, uint MemberIndex, string? Alias = null);

public sealed record ConstantChunk(ContentHash ContentHash, ReadOnlyMemory<byte> Data, string? Name = null)
{
    public const int AlignmentBytes = 64;

    public static ConstantChunk Create(ReadOnlyMemory<byte> data, string? name = null) =>
        new(ContentHash.ComputeSha256(data.Span), data, name);
}

public sealed record NetTemplate(
    string Name,
    ContentHash ContentHash,
    uint RootPortCount,
    SeamMetadata Seam,
    ImmutableArray<NodeDescriptor> Nodes,
    ImmutableArray<Wire> Wires,
    ImmutableArray<ActivePair> ActivePairs);

public sealed record LaeradrContainer(
    uint FormatVersion,
    uint FeatureFlags,
    ImmutableArray<ImportEntry> Imports,
    ImmutableArray<NetTemplate> Templates,
    ImmutableArray<ConstantChunk> ConstantChunks,
    uint? EntryTemplateIndex);
