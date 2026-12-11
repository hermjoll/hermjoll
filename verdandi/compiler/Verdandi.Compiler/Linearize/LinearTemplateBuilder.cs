using System.Buffers;
using System.Collections.Immutable;
using Laeradr.Isa.Model;

namespace Verdandi.Compiler.Linearize;

/// <summary>
/// Incremental linear interaction-net builder for a single template.
/// Guarantees exact-once port wiring and O(N + W) simplification of redundant DUP+ERA tails.
/// </summary>
internal sealed class LinearTemplateBuilder
{
    private readonly List<NodeDescriptor> _nodes = [];
    private readonly List<Wire> _wires = [];

    public LinearTemplateBuilder(
        string name,
        LinearTemplateRole role,
        uint rootPortCount,
        PlacementHint placementHint,
        int parentTemplateIndex)
    {
        Name = name;
        Role = role;
        RootPortCount = rootPortCount;
        PlacementHint = placementHint;
        ParentTemplateIndex = parentTemplateIndex;
    }

    public string Name { get; }

    public LinearTemplateRole Role { get; }

    public uint RootPortCount { get; }

    public PlacementHint PlacementHint { get; }

    public int ParentTemplateIndex { get; }

    public int NodeCount => _nodes.Count;

    public uint AddNode(NodeDescriptor descriptor)
    {
        var idx = checked((uint)_nodes.Count);
        _nodes.Add(descriptor);
        return idx;
    }

    public void AddWire(PortRef a, PortRef b)
    {
        if (a == b)
        {
            throw new InvalidOperationException($"Cannot wire port {a} to itself in template '{Name}'.");
        }

        _wires.Add(new Wire(a, b));
    }

    public PortRef EmitLeaf(NodeDescriptor leaf)
    {
        var idx = AddNode(leaf);
        return PortRef.Node(idx, PortSlot.Principal);
    }

    public void Erase(PortRef port)
    {
        var era = AddNode(NodeDescriptor.Era());
        AddWire(PortRef.Node(era, PortSlot.Principal), port);
    }

    /// <summary>
    /// Packs zero or more open ports into a right-nested CON binary tree (or None singleton if empty).
    /// </summary>
    public PortRef PackTuple(IReadOnlyList<PortRef> ports)
    {
        if (ports.Count == 0)
        {
            return EmitLeaf(NodeDescriptor.ImmSingleton(0));
        }

        if (ports.Count == 1)
        {
            return ports[0];
        }

        var current = ports[^1];
        for (var i = ports.Count - 2; i >= 0; i--)
        {
            var con = AddNode(NodeDescriptor.Con());
            AddWire(PortRef.Node(con, PortSlot.Aux0), ports[i]);
            AddWire(PortRef.Node(con, PortSlot.Aux1), current);
            current = PortRef.Node(con, PortSlot.Principal);
        }

        return current;
    }

    /// <summary>
    /// Unpacks a right-nested CON binary tree into <paramref name="count"/> open ports.
    /// If <paramref name="count"/> is 0, erases <paramref name="tuplePort"/>.
    /// </summary>
    public PortRef[] UnpackTuple(PortRef tuplePort, int count)
    {
        if (count <= 0)
        {
            Erase(tuplePort);
            return [];
        }

        if (count == 1)
        {
            return [tuplePort];
        }

        var result = new PortRef[count];
        var current = tuplePort;
        for (var i = 0; i < count - 1; i++)
        {
            var con = AddNode(NodeDescriptor.Con());
            AddWire(current, PortRef.Node(con, PortSlot.Principal));
            result[i] = PortRef.Node(con, PortSlot.Aux0);
            current = PortRef.Node(con, PortSlot.Aux1);
        }

        result[count - 1] = current;
        return result;
    }

    /// <summary>
    /// Emits a binary operation node (OP_INT / OP_BIT / OP_CMP / OP_FLT) wiring left -> p, right -> a0, returning a1.
    /// </summary>
    public PortRef EmitBinaryOp(NodeDescriptor opNode, PortRef left, PortRef right)
    {
        var idx = AddNode(opNode);
        AddWire(PortRef.Node(idx, PortSlot.Principal), left);
        AddWire(PortRef.Node(idx, PortSlot.Aux0), right);
        return PortRef.Node(idx, PortSlot.Aux1);
    }

    /// <summary>
    /// Emits a REF call to a 2-root template (root.0 = args, root.1 = result).
    /// </summary>
    public PortRef EmitRefCall(uint localTemplateIndex, PortRef argPort)
    {
        var refNode = AddNode(NodeDescriptor.Ref(RefTarget.LocalTemplate(localTemplateIndex), auxCount: 1));
        AddWire(PortRef.Node(refNode, PortSlot.Principal), argPort);
        return PortRef.Node(refNode, PortSlot.Aux0);
    }

    /// <summary>
    /// Emits a REF call to an external imported 2-root template (root.0 = args, root.1 = result).
    /// </summary>
    public PortRef EmitExternalRefCall(uint importIndex, PortRef argPort)
    {
        var refNode = AddNode(NodeDescriptor.Ref(RefTarget.ExternalImport(importIndex), auxCount: 1));
        AddWire(PortRef.Node(refNode, PortSlot.Principal), argPort);
        return PortRef.Node(refNode, PortSlot.Aux0);
    }

    /// <summary>
    /// Wraps a 2-root template REF as a Lafont closure CON(ref.p, ref.a0) whose principal port can be routed through SWI.
    /// </summary>
    public PortRef EmitRefClosure(uint localTemplateIndex)
    {
        var refNode = AddNode(NodeDescriptor.Ref(RefTarget.LocalTemplate(localTemplateIndex), auxCount: 1));
        var closure = AddNode(NodeDescriptor.Con());
        AddWire(PortRef.Node(closure, PortSlot.Aux0), PortRef.Node(refNode, PortSlot.Principal));
        AddWire(PortRef.Node(closure, PortSlot.Aux1), PortRef.Node(refNode, PortSlot.Aux0));
        return PortRef.Node(closure, PortSlot.Principal);
    }

    /// <summary>
    /// Emits a SWI routing <paramref name="condition"/> between <paramref name="falseBranchClosure"/> and
    /// <paramref name="trueBranchClosure"/>, applying the chosen closure to <paramref name="envPort"/>.
    /// </summary>
    public PortRef EmitSwitchApply(
        PortRef condition,
        PortRef falseBranchClosure,
        PortRef trueBranchClosure,
        PortRef envPort)
    {
        var swi = AddNode(NodeDescriptor.Swi());
        var branchPair = AddNode(NodeDescriptor.Con());
        var apply = AddNode(NodeDescriptor.Con());

        AddWire(PortRef.Node(swi, PortSlot.Principal), condition);
        AddWire(PortRef.Node(swi, PortSlot.Aux0), PortRef.Node(branchPair, PortSlot.Principal));
        AddWire(PortRef.Node(branchPair, PortSlot.Aux0), falseBranchClosure);
        AddWire(PortRef.Node(branchPair, PortSlot.Aux1), trueBranchClosure);
        AddWire(PortRef.Node(swi, PortSlot.Aux1), PortRef.Node(apply, PortSlot.Principal));
        AddWire(PortRef.Node(apply, PortSlot.Aux0), envPort);

        return PortRef.Node(apply, PortSlot.Aux1);
    }

    /// <summary>
    /// Builds the immutable <see cref="LinearTemplate"/>, collapsing trivial DUP+ERA tails in O(N + W)
    /// and collecting canonical initial active pairs.
    /// </summary>
    public LinearTemplate Build()
    {
        var nodeCount = _nodes.Count;
        var rootCount = (int)RootPortCount;

        // Build adjacency map for O(1) port partner lookup:
        // slots 0..(nodeCount*3 - 1) for nodes, followed by root ports.
        var totalSlots = (nodeCount * 3) + rootCount;
        var partner = ArrayPool<PortRef>.Shared.Rent(totalSlots);
        var hasPartner = ArrayPool<bool>.Shared.Rent(totalSlots);
        var removed = ArrayPool<bool>.Shared.Rent(Math.Max(nodeCount, 1));
        var remap = ArrayPool<int>.Shared.Rent(Math.Max(nodeCount, 1));
        var emittedSlot = ArrayPool<bool>.Shared.Rent(totalSlots);

        try
        {
            hasPartner.AsSpan(0, totalSlots).Clear();
            removed.AsSpan(0, nodeCount).Clear();
            emittedSlot.AsSpan(0, totalSlots).Clear();

            foreach (var wire in _wires)
            {
                var idxA = GetSlotIndex(wire.A, nodeCount);
                var idxB = GetSlotIndex(wire.B, nodeCount);
                partner[idxA] = wire.B;
                hasPartner[idxA] = true;
                partner[idxB] = wire.A;
                hasPartner[idxB] = true;
            }

            // Collapse trivial DUP(p, a0, a1) where one aux port connects directly to an ERA node:
            // removes both the DUP and ERA and wires p <-> surviving aux partner directly.
            Queue<int>? worklist = null;
            for (var i = 0; i < nodeCount; i++)
            {
                if (_nodes[i].Kind == NodeKind.Comb && _nodes[i].SubOpOrLabel != 0)
                {
                    worklist ??= new Queue<int>(4);
                    worklist.Enqueue(i);
                }
            }

            while (worklist is not null && worklist.Count > 0)
            {
                var dupIdx = worklist.Dequeue();
                if (removed[dupIdx])
                {
                    continue;
                }

                var pSlot = dupIdx * 3;
                var a0Slot = pSlot + 1;
                var a1Slot = pSlot + 2;
                if (!hasPartner[pSlot] || !hasPartner[a0Slot] || !hasPartner[a1Slot])
                {
                    continue;
                }

                var pPartner = partner[pSlot];
                var a0Partner = partner[a0Slot];
                var a1Partner = partner[a1Slot];

                int eraIdx = -1;
                PortRef survivingPartner = default;

                if (!a1Partner.IsRoot && a1Partner.Slot == PortSlot.Principal
                    && !removed[a1Partner.Index] && _nodes[(int)a1Partner.Index].Kind == NodeKind.Era)
                {
                    eraIdx = (int)a1Partner.Index;
                    survivingPartner = a0Partner;
                }
                else if (!a0Partner.IsRoot && a0Partner.Slot == PortSlot.Principal
                    && !removed[a0Partner.Index] && _nodes[(int)a0Partner.Index].Kind == NodeKind.Era)
                {
                    eraIdx = (int)a0Partner.Index;
                    survivingPartner = a1Partner;
                }

                if (eraIdx < 0 || pPartner == survivingPartner)
                {
                    continue;
                }

                removed[dupIdx] = true;
                removed[eraIdx] = true;

                var pPartnerSlot = GetSlotIndex(pPartner, nodeCount);
                var survSlot = GetSlotIndex(survivingPartner, nodeCount);
                partner[pPartnerSlot] = survivingPartner;
                partner[survSlot] = pPartner;

                if (!pPartner.IsRoot && !removed[pPartner.Index]
                    && _nodes[(int)pPartner.Index].Kind == NodeKind.Comb
                    && _nodes[(int)pPartner.Index].SubOpOrLabel != 0)
                {
                    worklist.Enqueue((int)pPartner.Index);
                }
            }

            // Compact surviving nodes and rebuild wire list deterministically.
            var compactedNodes = ImmutableArray.CreateBuilder<NodeDescriptor>(nodeCount);
            for (var i = 0; i < nodeCount; i++)
            {
                if (removed[i])
                {
                    remap[i] = -1;
                    continue;
                }

                remap[i] = compactedNodes.Count;
                compactedNodes.Add(_nodes[i]);
            }

            var compactedWires = ImmutableArray.CreateBuilder<Wire>(_wires.Count);
            var activePairs = ImmutableArray.CreateBuilder<ActivePair>();

            for (var s = 0; s < totalSlots; s++)
            {
                if (emittedSlot[s] || !hasPartner[s])
                {
                    continue;
                }

                var portA = SlotToPort(s, nodeCount);
                if (!portA.IsRoot && removed[portA.Index])
                {
                    continue;
                }

                var portB = partner[s];
                if (!portB.IsRoot && removed[portB.Index])
                {
                    continue;
                }

                var slotB = GetSlotIndex(portB, nodeCount);
                emittedSlot[s] = true;
                emittedSlot[slotB] = true;

                var remappedA = RemapPort(portA, remap);
                var remappedB = RemapPort(portB, remap);
                compactedWires.Add(new Wire(remappedA, remappedB));

                if (!remappedA.IsRoot && !remappedB.IsRoot
                    && remappedA.Slot == PortSlot.Principal && remappedB.Slot == PortSlot.Principal)
                {
                    var na = Math.Min(remappedA.Index, remappedB.Index);
                    var nb = Math.Max(remappedA.Index, remappedB.Index);
                    activePairs.Add(new ActivePair(na, nb));
                }
            }

            return new LinearTemplate(
                Name,
                Role,
                RootPortCount,
                PlacementHint,
                ParentTemplateIndex,
                compactedNodes.ToImmutable(),
                compactedWires.ToImmutable(),
                activePairs.ToImmutable());
        }
        finally
        {
            ArrayPool<PortRef>.Shared.Return(partner);
            ArrayPool<bool>.Shared.Return(hasPartner);
            ArrayPool<bool>.Shared.Return(removed);
            ArrayPool<int>.Shared.Return(remap);
            ArrayPool<bool>.Shared.Return(emittedSlot);
        }
    }

    private static int GetSlotIndex(PortRef port, int nodeCount) =>
        port.IsRoot ? (nodeCount * 3) + (int)port.Index : ((int)port.Index * 3) + (int)port.Slot;

    private static PortRef SlotToPort(int slot, int nodeCount)
    {
        var nodeSlots = nodeCount * 3;
        if (slot >= nodeSlots)
        {
            return PortRef.Root((uint)(slot - nodeSlots));
        }

        return PortRef.Node((uint)(slot / 3), (PortSlot)(slot % 3));
    }

    private static PortRef RemapPort(PortRef port, int[] remap) =>
        port.IsRoot ? port : PortRef.Node((uint)remap[port.Index], port.Slot);
}
