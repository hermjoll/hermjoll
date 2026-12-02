using System.Collections.Immutable;
using Laeradr.Isa.Model;
using Verdandi.Compiler.Linearize;

namespace Verdandi.Compiler.Regions;

/// <summary>
/// Discovers seams and constructs a recursive <see cref="RegionTree"/> in O(T + N) time:
/// identifies independent calls, recursive SCCs, loops, and actor hard seams; computes
/// boundary_width, estimated_work, and estimated_slots; merges trivially small soft seams
/// below configurable thresholds; and preserves explicit placement hints.
/// </summary>
public static class RegionPartitioner
{
    public static RegionTree Partition(LinearNetGraph graph, CompilerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        options ??= CompilerOptions.Default;

        var templates = graph.Templates;
        var count = templates.Length;
        if (count == 0)
        {
            var emptyRoot = new RegionNode(
                "module",
                -1,
                SeamKind.Root,
                IsHardSeam: true,
                BoundaryWidth: 0,
                EstimatedWork: 0,
                EstimatedSlots: 0,
                PlacementHint: PlacementHint.None,
                MergedIntoParent: false,
                Children: []);
            return new RegionTree(emptyRoot, new Dictionary<int, SeamMetadata>(), 0, 0, 0);
        }

        // 1. Build REF call graph and ownership tree in O(T + N).
        var callees = new List<int>[count];
        var childrenByParent = new List<int>[count];
        var localWork = new uint[count];
        var localSlots = new uint[count];
        var boundaryWidths = new ushort[count];

        for (var i = 0; i < count; i++)
        {
            callees[i] = [];
            childrenByParent[i] = [];
        }

        var topLevelRoots = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var tpl = templates[i];
            localSlots[i] = (uint)tpl.Nodes.Length;
            boundaryWidths[i] = (ushort)Math.Min(tpl.RootPortCount, ushort.MaxValue);

            uint work = 0;
            for (var n = 0; n < tpl.Nodes.Length; n++)
            {
                var node = tpl.Nodes[n];
                work += EstimateNodeWork(node.Kind);

                if (node.Kind == NodeKind.Ref)
                {
                    var rawTarget = (uint)node.Payload;
                    if (!RefTarget.IsExternal(rawTarget))
                    {
                        var targetIdx = (int)RefTarget.GetIndex(rawTarget);
                        if ((uint)targetIdx < (uint)count)
                        {
                            callees[i].Add(targetIdx);
                        }
                    }
                }
            }

            localWork[i] = work;

            if (tpl.ParentTemplateIndex >= 0 && tpl.ParentTemplateIndex < count && tpl.ParentTemplateIndex != i)
            {
                childrenByParent[tpl.ParentTemplateIndex].Add(i);
            }
            else
            {
                topLevelRoots.Add(i);
            }
        }

        // 2. Detect recursive templates (direct self-recursion or mutual SCC) in O(V + E) via Tarjan's algorithm.
        var isRecursive = DetectRecursiveTemplates(count, callees);

        // 3. Build recursive RegionNode tree bottom-up, merging small soft seams into their parents.
        var seamByTemplate = new Dictionary<int, SeamMetadata>(count);
        var totalRegions = 0;
        var mergedCount = 0;
        var hardSeamCount = 0;

        RegionNode BuildNode(int idx, bool isRootLevel)
        {
            var tpl = templates[idx];
            var seamKind = ClassifySeam(tpl, isRecursive[idx], callees[idx].Count);
            var isEntry = graph.EntryTemplateIndex is uint e && e == (uint)idx;
            var isHardSeam = seamKind == SeamKind.Actor
                || tpl.PlacementHint != PlacementHint.None
                || isEntry;

            var childNodes = ImmutableArray.CreateBuilder<RegionNode>(childrenByParent[idx].Count);
            uint aggregatedWork = localWork[idx];
            uint aggregatedSlots = localSlots[idx];

            foreach (var childIdx in childrenByParent[idx])
            {
                var child = BuildNode(childIdx, isRootLevel: false);
                childNodes.Add(child);
                if (child.MergedIntoParent)
                {
                    aggregatedWork = checked(aggregatedWork + child.EstimatedWork);
                    aggregatedSlots = checked(aggregatedSlots + child.EstimatedSlots);
                }
            }

            // A soft non-root seam below both work and slot thresholds merges into its parent region.
            var shouldMerge = !isRootLevel
                && !isHardSeam
                && seamKind is not (SeamKind.Loop or SeamKind.Recursive or SeamKind.Actor)
                && aggregatedWork < options.MinSeamWorkThreshold
                && aggregatedSlots < options.MinSeamSlotsThreshold;

            totalRegions++;
            if (isHardSeam)
            {
                hardSeamCount++;
            }

            if (shouldMerge)
            {
                mergedCount++;
            }

            // Ensure EstimatedSlots >= local node count (VAL008) and BoundaryWidth <= RootPortCount (VAL007).
            var finalSlots = Math.Max(aggregatedSlots, localSlots[idx]);
            var finalWork = Math.Max(aggregatedWork, localWork[idx]);
            var seamMeta = new SeamMetadata(
                boundaryWidths[idx],
                finalWork,
                finalSlots,
                tpl.PlacementHint);
            seamByTemplate[idx] = seamMeta;

            return new RegionNode(
                tpl.Name,
                idx,
                seamKind,
                isHardSeam,
                boundaryWidths[idx],
                finalWork,
                finalSlots,
                tpl.PlacementHint,
                shouldMerge,
                childNodes.MoveToImmutable());
        }

        var rootChildren = ImmutableArray.CreateBuilder<RegionNode>(topLevelRoots.Count);
        uint totalWork = 0;
        uint totalSlots = 0;
        foreach (var rootIdx in topLevelRoots)
        {
            var node = BuildNode(rootIdx, isRootLevel: true);
            rootChildren.Add(node);
            totalWork = checked(totalWork + node.EstimatedWork);
            totalSlots = checked(totalSlots + node.EstimatedSlots);
        }

        var moduleRoot = new RegionNode(
            "module",
            -1,
            SeamKind.Root,
            IsHardSeam: true,
            BoundaryWidth: 0,
            EstimatedWork: totalWork,
            EstimatedSlots: totalSlots,
            PlacementHint: PlacementHint.None,
            MergedIntoParent: false,
            Children: rootChildren.MoveToImmutable());

        return new RegionTree(moduleRoot, seamByTemplate, totalRegions, mergedCount, hardSeamCount);
    }

    private static SeamKind ClassifySeam(LinearTemplate tpl, bool isRecursive, int calleeCount)
    {
        if (tpl.Role is LinearTemplateRole.ActorMailbox or LinearTemplateRole.ActorMethod)
        {
            return SeamKind.Actor;
        }

        if (tpl.Role == LinearTemplateRole.Loop)
        {
            return SeamKind.Loop;
        }

        if (isRecursive)
        {
            return SeamKind.Recursive;
        }

        if (tpl.Role == LinearTemplateRole.Handler)
        {
            return SeamKind.Handler;
        }

        if (tpl.Role == LinearTemplateRole.Branch)
        {
            return SeamKind.Branch;
        }

        if (calleeCount >= 2)
        {
            return SeamKind.IndependentCall;
        }

        return SeamKind.Function;
    }

    private static uint EstimateNodeWork(NodeKind kind) => kind switch
    {
        NodeKind.Era or NodeKind.ImmI8 or NodeKind.ImmI16 or NodeKind.ImmI32
            or NodeKind.ImmU8 or NodeKind.ImmU16 or NodeKind.ImmU32
            or NodeKind.ImmF32 or NodeKind.ImmBool or NodeKind.ImmSingleton
            or NodeKind.Num64 or NodeKind.Err => 1u,
        NodeKind.Comb or NodeKind.Tag or NodeKind.Proxy => 2u,
        NodeKind.Swi or NodeKind.OpInt or NodeKind.OpBit or NodeKind.OpCmp or NodeKind.OpFlt => 3u,
        NodeKind.Ref or NodeKind.Chunk or NodeKind.ExtMem or NodeKind.Send or NodeKind.Merge or NodeKind.Cap => 4u,
        _ => 1u,
    };

    private static bool[] DetectRecursiveTemplates(int count, List<int>[] callees)
    {
        var recursive = new bool[count];
        var index = new int[count];
        var lowlink = new int[count];
        var onStack = new bool[count];
        Array.Fill(index, -1);

        var currentIndex = 0;
        var sccStack = new Stack<int>();
        var dfsStack = new Stack<(int Node, int EdgeIdx)>();

        for (var start = 0; start < count; start++)
        {
            if (index[start] != -1)
            {
                continue;
            }

            index[start] = currentIndex;
            lowlink[start] = currentIndex;
            currentIndex++;
            sccStack.Push(start);
            onStack[start] = true;
            dfsStack.Push((start, 0));

            while (dfsStack.Count > 0)
            {
                var (v, edgeIdx) = dfsStack.Pop();
                var edges = callees[v];
                if (edgeIdx < edges.Count)
                {
                    dfsStack.Push((v, edgeIdx + 1));
                    var w = edges[edgeIdx];
                    if (w == v)
                    {
                        recursive[v] = true;
                    }

                    if (index[w] == -1)
                    {
                        index[w] = currentIndex;
                        lowlink[w] = currentIndex;
                        currentIndex++;
                        sccStack.Push(w);
                        onStack[w] = true;
                        dfsStack.Push((w, 0));
                    }
                    else if (onStack[w])
                    {
                        lowlink[v] = Math.Min(lowlink[v], index[w]);
                    }
                }
                else
                {
                    if (dfsStack.Count > 0)
                    {
                        var parent = dfsStack.Peek().Node;
                        lowlink[parent] = Math.Min(lowlink[parent], lowlink[v]);
                    }

                    if (lowlink[v] == index[v])
                    {
                        var sccMembers = new List<int>();
                        while (true)
                        {
                            var member = sccStack.Pop();
                            onStack[member] = false;
                            sccMembers.Add(member);
                            if (member == v)
                            {
                                break;
                            }
                        }

                        if (sccMembers.Count > 1)
                        {
                            foreach (var m in sccMembers)
                            {
                                recursive[m] = true;
                            }
                        }
                    }
                }
            }
        }

        return recursive;
    }
}
