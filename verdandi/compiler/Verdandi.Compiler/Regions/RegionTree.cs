using System.Collections.Immutable;
using Laeradr.Isa.Model;

namespace Verdandi.Compiler.Regions;

public enum SeamKind
{
    Root = 0,
    Function = 1,
    IndependentCall = 2,
    Recursive = 3,
    Loop = 4,
    Actor = 5,
    Branch = 6,
    Handler = 7,
}

public sealed record RegionNode(
    string Name,
    int TemplateIndex,
    SeamKind Kind,
    bool IsHardSeam,
    ushort BoundaryWidth,
    uint EstimatedWork,
    uint EstimatedSlots,
    PlacementHint PlacementHint,
    bool MergedIntoParent,
    ImmutableArray<RegionNode> Children);

public sealed record RegionTree(
    RegionNode Root,
    IReadOnlyDictionary<int, SeamMetadata> SeamByTemplateIndex,
    int TotalRegions,
    int MergedSeamCount,
    int HardSeamCount);
