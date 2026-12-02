using System.Globalization;
using System.Text;
using Laeradr.Isa.Model;

namespace Laeradr.Isa.Asm;

/// <summary>
/// Canonical lossless disassembler emitting human-readable .lasm text from a <see cref="LaeradrContainer"/>.
/// </summary>
public static class LasmDisassembler
{
    public static string Disassemble(LaeradrContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        var imports = container.Imports.IsDefault ? [] : container.Imports;
        var templates = container.Templates.IsDefault ? [] : container.Templates;
        var chunks = container.ConstantChunks.IsDefault ? [] : container.ConstantChunks;

        var sb = new StringBuilder(256);

        // 1. Imports
        for (var i = 0; i < imports.Length; i++)
        {
            var imp = imports[i];
            if (string.IsNullOrEmpty(imp.Alias))
            {
                sb.Append(CultureInfo.InvariantCulture, $"import #{imp.Hash.ToHexString()} : {imp.MemberIndex}\n");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"import @{imp.Alias} #{imp.Hash.ToHexString()} : {imp.MemberIndex}\n");
            }
        }

        if (imports.Length > 0 && (chunks.Length > 0 || templates.Length > 0))
        {
            sb.Append('\n');
        }

        // 2. Constant Chunks
        for (var i = 0; i < chunks.Length; i++)
        {
            var chunk = chunks[i];
            if (string.IsNullOrEmpty(chunk.Name))
            {
                sb.Append("chunk hex \"");
            }
            else
            {
                sb.Append("chunk @");
                sb.Append(chunk.Name);
                sb.Append(" hex \"");
            }

            sb.Append(Convert.ToHexStringLower(chunk.Data.Span));
            sb.Append("\"\n");
        }

        if (chunks.Length > 0 && templates.Length > 0)
        {
            sb.Append('\n');
        }

        // 3. Entrypoint
        if (container.EntryTemplateIndex is uint entryIdx && entryIdx < (uint)templates.Length)
        {
            var entryTemplateName = templates[(int)entryIdx].Name;
            if (string.IsNullOrEmpty(entryTemplateName))
            {
                sb.Append(CultureInfo.InvariantCulture, $"entry @#{entryIdx}\n\n");
            }
            else
            {
                sb.Append("entry @");
                sb.Append(entryTemplateName);
                sb.Append("\n\n");
            }
        }

        // 4. Templates
        for (var t = 0; t < templates.Length; t++)
        {
            if (t > 0)
            {
                sb.Append('\n');
            }

            var tpl = templates[t];
            if (string.IsNullOrEmpty(tpl.Name))
            {
                sb.Append(CultureInfo.InvariantCulture, $"template roots {tpl.RootPortCount}\n");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"template @{tpl.Name} roots {tpl.RootPortCount}\n");
            }

            if (tpl.Seam != SeamMetadata.Default)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  seam width={tpl.Seam.BoundaryWidth} work={tpl.Seam.EstimatedWork} slots={tpl.Seam.EstimatedSlots}");
                if (LasmFormatTable.HintToName.TryGetValue(tpl.Seam.PlacementHint, out var hintName))
                {
                    sb.Append(" hint=");
                    sb.Append(hintName);
                }

                sb.Append('\n');
            }

            var nodes = tpl.Nodes.IsDefault ? [] : tpl.Nodes;
            for (var n = 0; n < nodes.Length; n++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  node n{n} : ");
                AppendNodeSpec(sb, nodes[n], templates, imports, chunks);
                sb.Append('\n');
            }

            var wires = tpl.Wires.IsDefault ? [] : tpl.Wires;
            for (var w = 0; w < wires.Length; w++)
            {
                sb.Append("  wire ");
                AppendPortRef(sb, wires[w].A);
                sb.Append(" <-> ");
                AppendPortRef(sb, wires[w].B);
                sb.Append('\n');
            }

            var activePairs = tpl.ActivePairs.IsDefault ? [] : tpl.ActivePairs;
            for (var a = 0; a < activePairs.Length; a++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  active n{activePairs[a].NodeA} <-> n{activePairs[a].NodeB}\n");
            }

            sb.Append("end\n");
        }

        return sb.ToString();
    }

    private static void AppendPortRef(StringBuilder sb, PortRef port)
    {
        if (port.IsRoot)
        {
            sb.Append(CultureInfo.InvariantCulture, $"root.{port.Index}");
            return;
        }

        sb.Append(CultureInfo.InvariantCulture, $"n{port.Index}");
        sb.Append(port.Slot switch
        {
            PortSlot.Principal => ".p",
            PortSlot.Aux0 => ".a0",
            PortSlot.Aux1 => ".a1",
            _ => string.Create(CultureInfo.InvariantCulture, $".{(int)port.Slot}"),
        });
    }

    private static void AppendNodeSpec(
        StringBuilder sb,
        NodeDescriptor node,
        System.Collections.Immutable.ImmutableArray<NetTemplate> templates,
        System.Collections.Immutable.ImmutableArray<ImportEntry> imports,
        System.Collections.Immutable.ImmutableArray<ConstantChunk> chunks)
    {
        switch (node.Kind)
        {
            case NodeKind.Era:
                sb.Append("ERA");
                break;

            case NodeKind.Comb:
                if (node.SubOpOrLabel == 0)
                {
                    sb.Append("CON");
                }
                else
                {
                    sb.Append("DUP(");
                    sb.Append(node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                    sb.Append(')');
                }

                break;

            case NodeKind.Ref:
                sb.Append("REF(");
                var rawTarget = (uint)node.Payload;
                var idx = RefTarget.GetIndex(rawTarget);
                if (RefTarget.IsExternal(rawTarget))
                {
                    sb.Append('#');
                    if (idx < (uint)imports.Length && !string.IsNullOrEmpty(imports[(int)idx].Alias))
                    {
                        sb.Append(imports[(int)idx].Alias);
                    }
                    else
                    {
                        sb.Append(idx.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else
                {
                    if (idx < (uint)templates.Length && !string.IsNullOrEmpty(templates[(int)idx].Name))
                    {
                        sb.Append('@');
                        sb.Append(templates[(int)idx].Name);
                    }
                    else
                    {
                        sb.Append("@#");
                        sb.Append(idx.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (node.AuxCount != 1)
                {
                    sb.Append(", aux=");
                    sb.Append(node.AuxCount.ToString(CultureInfo.InvariantCulture));
                }

                sb.Append(')');
                break;

            case NodeKind.Swi:
                sb.Append("SWI");
                break;

            case NodeKind.Tag:
                sb.Append("TAG(");
                sb.Append(node.Payload.ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.Num64:
                switch ((Num64SubKind)node.SubOpOrLabel)
                {
                    case Num64SubKind.I64:
                        sb.Append("NUM64.I64(");
                        sb.Append(unchecked((long)node.Payload).ToString(CultureInfo.InvariantCulture));
                        sb.Append(')');
                        break;

                    case Num64SubKind.U64:
                        sb.Append("NUM64.U64(");
                        sb.Append(node.Payload.ToString(CultureInfo.InvariantCulture));
                        sb.Append(')');
                        break;

                    case Num64SubKind.F64:
                        sb.Append("NUM64.F64(");
                        var dval = BitConverter.UInt64BitsToDouble(node.Payload);
                        if (double.IsNaN(dval))
                        {
                            sb.Append("0x");
                            sb.Append(node.Payload.ToString("X16", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(dval.ToString("G17", CultureInfo.InvariantCulture));
                        }

                        sb.Append(')');
                        break;

                    default:
                        sb.Append("NUM64.RAW(");
                        sb.Append(node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                        sb.Append(", 0x");
                        sb.Append(node.Payload.ToString("X16", CultureInfo.InvariantCulture));
                        sb.Append(')');
                        break;
                }

                break;

            case NodeKind.Err:
                sb.Append(node.SubOpOrLabel switch
                {
                    ErrCodes.Overflow => "ERR.OVERFLOW",
                    ErrCodes.DivByZero => "ERR.DIV_BY_ZERO",
                    ErrCodes.ContractViolation => "ERR.CONTRACT_VIOLATION",
                    ErrCodes.Revoked => "ERR.REVOKED",
                    _ => string.Create(CultureInfo.InvariantCulture, $"ERR.USER({node.SubOpOrLabel})"),
                });
                break;

            case NodeKind.OpInt:
                sb.Append("OP_INT.");
                sb.Append(LasmFormatTable.IntOpToName.TryGetValue((IntOp)node.SubOpOrLabel, out var intName)
                    ? intName
                    : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                break;

            case NodeKind.OpBit:
                sb.Append("OP_BIT.");
                sb.Append(LasmFormatTable.BitOpToName.TryGetValue((BitOp)node.SubOpOrLabel, out var bitName)
                    ? bitName
                    : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                break;

            case NodeKind.OpCmp:
                sb.Append("OP_CMP.");
                sb.Append(LasmFormatTable.CmpOpToName.TryGetValue((CmpOp)node.SubOpOrLabel, out var cmpName)
                    ? cmpName
                    : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                break;

            case NodeKind.OpFlt:
                sb.Append("OP_FLT.");
                sb.Append(LasmFormatTable.FltOpToName.TryGetValue((FltOp)node.SubOpOrLabel, out var fltName)
                    ? fltName
                    : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                break;

            case NodeKind.Chunk:
                var chunkOp = (ChunkOp)node.SubOpOrLabel;
                if (chunkOp == ChunkOp.Const)
                {
                    sb.Append("CHUNK.CONST(");
                    if (node.Payload < (ulong)chunks.Length && !string.IsNullOrEmpty(chunks[(int)node.Payload].Name))
                    {
                        sb.Append('@');
                        sb.Append(chunks[(int)node.Payload].Name);
                    }
                    else
                    {
                        sb.Append('#');
                        sb.Append(node.Payload.ToString(CultureInfo.InvariantCulture));
                    }

                    sb.Append(')');
                }
                else
                {
                    sb.Append("CHUNK.");
                    sb.Append(LasmFormatTable.ChunkOpToName.TryGetValue(chunkOp, out var chunkOpName)
                        ? chunkOpName
                        : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                    if (node.AuxCount != 2)
                    {
                        sb.Append("(aux=");
                        sb.Append(node.AuxCount.ToString(CultureInfo.InvariantCulture));
                        sb.Append(')');
                    }
                }

                break;

            case NodeKind.Proxy:
                var (tileId, remoteSlot, remotePort) = NodeDescriptor.UnpackProxy(node.Payload);
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "PROXY(tile={0}, slot={1}, port={2})",
                    tileId,
                    remoteSlot,
                    remotePort);
                break;

            case NodeKind.ExtMem:
                sb.Append("EXT_MEM.");
                sb.Append(LasmFormatTable.ExtMemOpToName.TryGetValue((ExtMemOp)node.SubOpOrLabel, out var extName)
                    ? extName
                    : node.SubOpOrLabel.ToString(CultureInfo.InvariantCulture));
                break;

            case NodeKind.Send:
                sb.Append("SEND");
                break;

            case NodeKind.Merge:
                sb.Append("MERGE");
                break;

            case NodeKind.Cap:
                var (targetId, generation) = NodeDescriptor.UnpackCap(node.Payload);
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "CAP(target={0}, gen={1}, perms={2})",
                    targetId,
                    generation,
                    node.SubOpOrLabel);
                break;

            case NodeKind.ImmI8:
                sb.Append("IMM_I8(");
                sb.Append(unchecked((sbyte)(byte)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmI16:
                sb.Append("IMM_I16(");
                sb.Append(unchecked((short)(ushort)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmI32:
                sb.Append("IMM_I32(");
                sb.Append(unchecked((int)(uint)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmU8:
                sb.Append("IMM_U8(");
                sb.Append(((byte)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmU16:
                sb.Append("IMM_U16(");
                sb.Append(((ushort)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmU32:
                sb.Append("IMM_U32(");
                sb.Append(((uint)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            case NodeKind.ImmF32:
                sb.Append("IMM_F32(");
                var fval = BitConverter.UInt32BitsToSingle((uint)node.Payload);
                if (float.IsNaN(fval))
                {
                    sb.Append("0x");
                    sb.Append(((uint)node.Payload).ToString("X8", CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append(fval.ToString("G9", CultureInfo.InvariantCulture));
                }

                sb.Append(')');
                break;

            case NodeKind.ImmBool:
                sb.Append(node.Payload != 0 ? "IMM_BOOL(true)" : "IMM_BOOL(false)");
                break;

            case NodeKind.ImmSingleton:
                sb.Append("IMM_SINGLETON(");
                sb.Append(((uint)node.Payload).ToString(CultureInfo.InvariantCulture));
                sb.Append(')');
                break;

            default:
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "UNKNOWN({0}, {1}, {2}, {3})",
                    (int)node.Kind,
                    node.AuxCount,
                    node.SubOpOrLabel,
                    node.Payload);
                break;
        }
    }
}
