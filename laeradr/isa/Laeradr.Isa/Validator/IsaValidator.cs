using System.Collections.Immutable;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;

namespace Laeradr.Isa.Validator;

/// <summary>
/// Strict O(n) structural, linearity, arity, reference, and capability-unforgeability validator for Laeradr containers.
/// </summary>
public static class IsaValidator
{
    public static IsaResult<LaeradrContainer> Validate(
        LaeradrContainer container,
        ValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        options ??= ValidationOptions.Default;

        var diagnostics = ImmutableArray.CreateBuilder<IsaDiagnostic>();

        if (container.FormatVersion != LbcFormat.CurrentVersion)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL001",
                DiagnosticSeverity.Error,
                $"Unsupported format version {container.FormatVersion}; expected {LbcFormat.CurrentVersion}."));
        }

        if (options.RequireZeroFeatureFlags && container.FeatureFlags != 0)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL002",
                DiagnosticSeverity.Error,
                $"Non-zero reserved feature flags 0x{container.FeatureFlags:X8} are not permitted in v1."));
        }

        var imports = container.Imports.IsDefault ? [] : container.Imports;
        var templates = container.Templates.IsDefault ? [] : container.Templates;
        var chunks = container.ConstantChunks.IsDefault ? [] : container.ConstantChunks;

        if (container.EntryTemplateIndex is uint entryIdx && entryIdx >= (uint)templates.Length)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL003",
                DiagnosticSeverity.Error,
                $"Entry template index {entryIdx} is out of range for {templates.Length} template(s)."));
        }

        // Validate constant chunks (64-byte alignment/multiple + optional SHA-256 verification).
        for (var i = 0; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            if (chunk.Data.Length == 0 || (chunk.Data.Length % ConstantChunk.AlignmentBytes) != 0)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "VAL004",
                    DiagnosticSeverity.Error,
                    $"Constant chunk {i} length {chunk.Data.Length} must be a positive multiple of {ConstantChunk.AlignmentBytes} bytes."));
                continue;
            }

            if (options.VerifyContentHashes && chunk.ContentHash != ContentHash.Zero)
            {
                var computed = ContentHash.ComputeSha256(chunk.Data.Span);
                if (computed != chunk.ContentHash)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL005",
                        DiagnosticSeverity.Error,
                        $"Constant chunk {i} content hash does not match SHA-256 of its payload."));
                }
            }
        }

        // Validate every template in O(N + W + R + A).
        for (var t = 0; t < templates.Length; t++)
        {
            ValidateTemplate(
                templates[t],
                t,
                (uint)templates.Length,
                (uint)imports.Length,
                (uint)chunks.Length,
                options,
                diagnostics);
        }

        return diagnostics.Count == 0
            ? IsaResult.Ok(container)
            : IsaResult.Fail<LaeradrContainer>(diagnostics.ToImmutable());
    }

    private static void ValidateTemplate(
        NetTemplate template,
        int templateIndex,
        uint templateCount,
        uint importCount,
        uint chunkCount,
        ValidationOptions options,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var nodes = template.Nodes.IsDefault ? [] : template.Nodes;
        var wires = template.Wires.IsDefault ? [] : template.Wires;
        var activePairs = template.ActivePairs.IsDefault ? [] : template.ActivePairs;

        // 1. Seam metadata sanity.
        if (template.Seam.PlacementHint < PlacementHint.None || template.Seam.PlacementHint > PlacementHint.Frozen)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL006",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} has invalid placement hint value {(int)template.Seam.PlacementHint}.",
                TemplateIndex: templateIndex));
        }

        if (template.Seam.BoundaryWidth > 0 && template.Seam.BoundaryWidth > template.RootPortCount)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL007",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} seam boundary width {template.Seam.BoundaryWidth} exceeds root port count {template.RootPortCount}.",
                TemplateIndex: templateIndex));
        }

        if (template.Seam.EstimatedSlots > 0 && template.Seam.EstimatedSlots < (uint)nodes.Length)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL008",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} seam estimated slots {template.Seam.EstimatedSlots} is less than local node count {nodes.Length}.",
                TemplateIndex: templateIndex));
        }

        // 2. Template content hash integrity (when non-zero).
        if (options.VerifyContentHashes && template.ContentHash != ContentHash.Zero)
        {
            var computed = LbcCodec.ComputeTemplateHash(template);
            if (computed != template.ContentHash)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "VAL009",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} content hash does not match canonical SHA-256 hash.",
                    TemplateIndex: templateIndex));
            }
        }

        // 3. Validate all nodes: kind, arity <= 2, sub-op, REF/CHUNK indices, capability unforgeability.
        for (var i = 0; i < nodes.Length; i++)
        {
            ValidateNode(nodes[i], i, templateIndex, templateCount, importCount, chunkCount, options, diagnostics);
        }

        // 4. Exact-once port wiring verification in O(R + N + W).
        var maxWireEndpoints = (ulong)wires.Length * 2;
        byte[]? rootCounts;
        if ((ulong)template.RootPortCount > maxWireEndpoints)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL026",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} declares {template.RootPortCount} root port(s), exceeding maximum wireable endpoints ({maxWireEndpoints}); at least one root port is dangling.",
                TemplateIndex: templateIndex));
            rootCounts = null;
        }
        else
        {
            rootCounts = new byte[template.RootPortCount];
        }

        var nodePortCounts = new byte[nodes.Length * 3];
        var principalPartner = new int[nodes.Length];
        Array.Fill(principalPartner, -1);

        for (var w = 0; w < wires.Length; w++)
        {
            var wire = wires[w];
            if (wire.A == wire.B)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "VAL025",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} wire {w} connects a port to itself.",
                    TemplateIndex: templateIndex));
                continue;
            }

            var validA = RecordEndpoint(wire.A, w, templateIndex, template.RootPortCount, nodes, rootCounts, nodePortCounts, diagnostics);
            var validB = RecordEndpoint(wire.B, w, templateIndex, template.RootPortCount, nodes, rootCounts, nodePortCounts, diagnostics);

            if (validA && validB
                && !wire.A.IsRoot && !wire.B.IsRoot
                && wire.A.Slot == PortSlot.Principal && wire.B.Slot == PortSlot.Principal)
            {
                principalPartner[wire.A.Index] = (int)wire.B.Index;
                principalPartner[wire.B.Index] = (int)wire.A.Index;
            }
        }

        if (rootCounts is not null)
        {
            for (var r = 0; r < rootCounts.Length; r++)
            {
                if (rootCounts[r] == 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL026",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} root port {r} is dangling (wired 0 times).",
                        TemplateIndex: templateIndex));
                }
                else if (rootCounts[r] > 1)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL027",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} root port {r} is multiply wired.",
                        TemplateIndex: templateIndex));
                }
            }
        }

        for (var n = 0; n < nodes.Length; n++)
        {
            var maxSlot = Math.Min((int)nodes[n].AuxCount, 2);
            var baseOffset = n * 3;
            for (var s = 0; s <= maxSlot; s++)
            {
                var count = nodePortCounts[baseOffset + s];
                if (count == 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL028",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {n} port {(PortSlot)s} is dangling (wired 0 times).",
                        TemplateIndex: templateIndex));
                }
                else if (count > 1)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL029",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {n} port {(PortSlot)s} is multiply wired.",
                        TemplateIndex: templateIndex));
                }
            }
        }

        // 5. Initial active pairs consistency in O(A).
        if (activePairs.Length > 0)
        {
            var seenActiveNode = new bool[nodes.Length];
            for (var a = 0; a < activePairs.Length; a++)
            {
                var pair = activePairs[a];
                if (pair.NodeA >= (uint)nodes.Length || pair.NodeB >= (uint)nodes.Length || pair.NodeA == pair.NodeB)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL030",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} active pair {a} ({pair.NodeA}, {pair.NodeB}) references invalid or identical node indices.",
                        TemplateIndex: templateIndex));
                    continue;
                }

                if (principalPartner[pair.NodeA] != (int)pair.NodeB)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL031",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} active pair {a} ({pair.NodeA}, {pair.NodeB}) is not wired principal-to-principal.",
                        TemplateIndex: templateIndex));
                    continue;
                }

                if (seenActiveNode[pair.NodeA] || seenActiveNode[pair.NodeB])
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL032",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} active pair {a} ({pair.NodeA}, {pair.NodeB}) duplicates an already listed active pair.",
                        TemplateIndex: templateIndex));
                    continue;
                }

                seenActiveNode[pair.NodeA] = true;
                seenActiveNode[pair.NodeB] = true;
            }
        }
    }

    private static bool RecordEndpoint(
        PortRef port,
        int wireIndex,
        int templateIndex,
        uint rootPortCount,
        ImmutableArray<NodeDescriptor> nodes,
        byte[]? rootCounts,
        byte[] nodePortCounts,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        if (port.IsRoot)
        {
            if (port.Index >= rootPortCount)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "VAL021",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} wire {wireIndex} references out-of-range root port {port.Index} (root count {rootPortCount}).",
                    TemplateIndex: templateIndex));
                return false;
            }

            if (port.Slot != PortSlot.Principal)
            {
                diagnostics.Add(new IsaDiagnostic(
                    "VAL022",
                    DiagnosticSeverity.Error,
                    $"Template {templateIndex} wire {wireIndex} root port {port.Index} must use Principal slot.",
                    TemplateIndex: templateIndex));
                return false;
            }

            if (rootCounts is not null && rootCounts[port.Index] < 2)
            {
                rootCounts[port.Index]++;
            }

            return true;
        }

        if (port.Index >= (uint)nodes.Length)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL023",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} wire {wireIndex} references out-of-range node {port.Index} (node count {nodes.Length}).",
                TemplateIndex: templateIndex));
            return false;
        }

        var auxCount = nodes[(int)port.Index].AuxCount;
        if ((int)port.Slot > auxCount || port.Slot > PortSlot.Aux1)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL024",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} wire {wireIndex} references port {port.Slot} on node {port.Index} with aux arity {auxCount}.",
                TemplateIndex: templateIndex));
            return false;
        }

        var idx = ((int)port.Index * 3) + (int)port.Slot;
        if (nodePortCounts[idx] < 2)
        {
            nodePortCounts[idx]++;
        }

        return true;
    }

    private static void ValidateNode(
        NodeDescriptor node,
        int nodeIndex,
        int templateIndex,
        uint templateCount,
        uint importCount,
        uint chunkCount,
        ValidationOptions options,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        if (node.Kind < NodeKind.Era || node.Kind > NodeKind.ImmSingleton)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL010",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} node {nodeIndex} has unknown node kind {(int)node.Kind}.",
                TemplateIndex: templateIndex));
            return;
        }

        if (node.AuxCount > 2)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL011",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} node {nodeIndex} ({node.Kind}) has aux arity {node.AuxCount}; maximum allowed is 2.",
                TemplateIndex: templateIndex));
        }

        switch (node.Kind)
        {
            case NodeKind.Era:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                ExpectZeroSubOpAndPayload(node, nodeIndex, templateIndex, diagnostics);
                break;

            case NodeKind.Comb:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL012",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Comb) must have zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.Ref:
                if (node.AuxCount is not (1 or 2))
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL011",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Ref) must have aux arity 1 or 2, got {node.AuxCount}.",
                        TemplateIndex: templateIndex));
                }

                if (node.SubOpOrLabel != 0 || node.Payload > uint.MaxValue)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL013",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Ref) has invalid sub-op or out-of-range 32-bit target.",
                        TemplateIndex: templateIndex));
                }
                else
                {
                    var rawTarget = (uint)node.Payload;
                    var idx = RefTarget.GetIndex(rawTarget);
                    if (RefTarget.IsExternal(rawTarget))
                    {
                        if (idx >= importCount)
                        {
                            diagnostics.Add(new IsaDiagnostic(
                                "VAL013",
                                DiagnosticSeverity.Error,
                                $"Template {templateIndex} node {nodeIndex} (Ref) references out-of-range external import {idx} (import count {importCount}).",
                                TemplateIndex: templateIndex));
                        }
                    }
                    else if (idx >= templateCount)
                    {
                        diagnostics.Add(new IsaDiagnostic(
                            "VAL013",
                            DiagnosticSeverity.Error,
                            $"Template {templateIndex} node {nodeIndex} (Ref) references out-of-range local template {idx} (template count {templateCount}).",
                            TemplateIndex: templateIndex));
                    }
                }

                break;

            case NodeKind.Swi:
            case NodeKind.Send:
            case NodeKind.Merge:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                ExpectZeroSubOpAndPayload(node, nodeIndex, templateIndex, diagnostics);
                break;

            case NodeKind.Tag:
                ExpectArity(node, 1, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel != 0 || node.Payload > uint.MaxValue)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Tag) must have zero sub-op and 32-bit tag ID.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.Num64:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)Num64SubKind.F64)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Num64) has invalid scalar subtype {node.SubOpOrLabel}.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.Err:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                if (!ErrCodes.IsValid(node.SubOpOrLabel) || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Err) has invalid error code 0x{node.SubOpOrLabel:X4} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.OpInt:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)IntOp.UMulSat || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (OpInt) has invalid sub-op {node.SubOpOrLabel} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.OpBit:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)BitOp.Popcnt || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (OpBit) has invalid sub-op {node.SubOpOrLabel} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.OpCmp:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)CmpOp.GeFloat || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (OpCmp) has invalid sub-op {node.SubOpOrLabel} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.OpFlt:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)FltOp.F64ToF32 || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (OpFlt) has invalid sub-op {node.SubOpOrLabel} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.Chunk:
                if (node.SubOpOrLabel > (ushort)ChunkOp.Concat)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Chunk) has invalid sub-op {node.SubOpOrLabel}.",
                        TemplateIndex: templateIndex));
                }
                else if (node.SubOpOrLabel == (ushort)ChunkOp.Const)
                {
                    ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                    if (node.Payload >= chunkCount)
                    {
                        diagnostics.Add(new IsaDiagnostic(
                            "VAL015",
                            DiagnosticSeverity.Error,
                            $"Template {templateIndex} node {nodeIndex} (Chunk.Const) references out-of-range chunk {node.Payload} (chunk count {chunkCount}).",
                            TemplateIndex: templateIndex));
                    }
                }
                else
                {
                    if (node.AuxCount is not (1 or 2))
                    {
                        diagnostics.Add(new IsaDiagnostic(
                            "VAL011",
                            DiagnosticSeverity.Error,
                            $"Template {templateIndex} node {nodeIndex} (Chunk.{(ChunkOp)node.SubOpOrLabel}) must have aux arity 1 or 2, got {node.AuxCount}.",
                            TemplateIndex: templateIndex));
                    }

                    if (node.Payload != 0)
                    {
                        diagnostics.Add(new IsaDiagnostic(
                            "VAL014",
                            DiagnosticSeverity.Error,
                            $"Template {templateIndex} node {nodeIndex} (Chunk.{(ChunkOp)node.SubOpOrLabel}) must have zero payload.",
                            TemplateIndex: templateIndex));
                    }
                }

                break;

            case NodeKind.Proxy:
                ExpectArity(node, 1, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (Proxy) must have zero sub-op.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.ExtMem:
                ExpectArity(node, 2, nodeIndex, templateIndex, diagnostics);
                if (node.SubOpOrLabel > (ushort)ExtMemOp.StoreChunk || node.Payload != 0)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL014",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} (ExtMem) has invalid sub-op {node.SubOpOrLabel} or non-zero payload.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.Cap:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                if (!options.AllowPrivilegedCapConstruction)
                {
                    diagnostics.Add(new IsaDiagnostic(
                        "VAL020",
                        DiagnosticSeverity.Error,
                        $"Template {templateIndex} node {nodeIndex} attempts raw CAP construction, which is forbidden in unprivileged templates.",
                        TemplateIndex: templateIndex));
                }

                break;

            case NodeKind.ImmI8:
            case NodeKind.ImmU8:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                ExpectImmediateRange(node, byte.MaxValue, nodeIndex, templateIndex, diagnostics);
                break;

            case NodeKind.ImmI16:
            case NodeKind.ImmU16:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                ExpectImmediateRange(node, ushort.MaxValue, nodeIndex, templateIndex, diagnostics);
                break;

            case NodeKind.ImmI32:
            case NodeKind.ImmU32:
            case NodeKind.ImmF32:
            case NodeKind.ImmSingleton:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                ExpectImmediateRange(node, uint.MaxValue, nodeIndex, templateIndex, diagnostics);
                break;

            case NodeKind.ImmBool:
                ExpectArity(node, 0, nodeIndex, templateIndex, diagnostics);
                ExpectImmediateRange(node, 1UL, nodeIndex, templateIndex, diagnostics);
                break;
        }
    }

    private static void ExpectArity(
        NodeDescriptor node,
        byte expected,
        int nodeIndex,
        int templateIndex,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        if (node.AuxCount != expected)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL011",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} node {nodeIndex} ({node.Kind}) expects aux arity {expected}, got {node.AuxCount}.",
                TemplateIndex: templateIndex));
        }
    }

    private static void ExpectZeroSubOpAndPayload(
        NodeDescriptor node,
        int nodeIndex,
        int templateIndex,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        if (node.SubOpOrLabel != 0 || node.Payload != 0)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL014",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} node {nodeIndex} ({node.Kind}) must have zero sub-op and payload.",
                TemplateIndex: templateIndex));
        }
    }

    private static void ExpectImmediateRange(
        NodeDescriptor node,
        ulong maxPayload,
        int nodeIndex,
        int templateIndex,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        if (node.SubOpOrLabel != 0 || node.Payload > maxPayload)
        {
            diagnostics.Add(new IsaDiagnostic(
                "VAL016",
                DiagnosticSeverity.Error,
                $"Template {templateIndex} node {nodeIndex} ({node.Kind}) has invalid sub-op or out-of-range immediate payload.",
                TemplateIndex: templateIndex));
        }
    }
}
