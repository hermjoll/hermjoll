using System.Collections.Immutable;
using Laeradr.Isa.Model;

namespace Verdandi.Compiler.Linearize;

public enum LinearTemplateRole
{
    Function = 0,
    Method = 1,
    Branch = 2,
    Loop = 3,
    Handler = 4,
    ActorMailbox = 5,
    ActorMethod = 6,
}

public sealed record LinearTemplate(
    string Name,
    LinearTemplateRole Role,
    uint RootPortCount,
    PlacementHint PlacementHint,
    int ParentTemplateIndex,
    ImmutableArray<NodeDescriptor> Nodes,
    ImmutableArray<Wire> Wires,
    ImmutableArray<ActivePair> ActivePairs);

public sealed record LinearNetGraph(
    ImmutableArray<LinearTemplate> Templates,
    ImmutableArray<ConstantChunk> ConstantChunks,
    uint? EntryTemplateIndex,
    IReadOnlyDictionary<string, int> TemplateIndexByName,
    ImmutableArray<ImportEntry> Imports = default);
