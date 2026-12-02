using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;

namespace Laeradr.Isa.Asm;

/// <summary>
/// Lossless human-readable .lasm textual assembler producing a canonical <see cref="LaeradrContainer"/>.
/// </summary>
public static class LasmAssembler
{
    public static IsaResult<LaeradrContainer> Assemble(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var diagnostics = ImmutableArray.CreateBuilder<IsaDiagnostic>();
        var imports = ImmutableArray.CreateBuilder<ImportEntry>();
        var importIndexByAlias = new Dictionary<string, uint>(StringComparer.Ordinal);
        var chunks = ImmutableArray.CreateBuilder<ConstantChunk>();
        var chunkIndexByName = new Dictionary<string, uint>(StringComparer.Ordinal);
        var rawTemplates = new List<ParsedTemplateBlock>();
        var templateIndexByName = new Dictionary<string, uint>(StringComparer.Ordinal);

        string? entryName = null;
        uint? entryNumericIndex = null;
        int entryLine = 0;

        ParsedTemplateBlock? currentTemplate = null;

        var lineNumber = 0;
        var pos = 0;
        while (pos <= source.Length)
        {
            var relEnd = source.AsSpan(pos).IndexOf('\n');
            var lineEnd = relEnd >= 0 ? pos + relEnd : -1;
            var rawLine = lineEnd >= 0 ? source.AsSpan(pos, lineEnd - pos) : source.AsSpan(pos);
            pos = lineEnd >= 0 ? lineEnd + 1 : source.Length + 1;
            lineNumber++;

            var line = StripComment(rawLine).Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            if (currentTemplate is null)
            {
                if (StartsWithKeyword(line, "import"))
                {
                    ParseImport(line, lineNumber, imports, importIndexByAlias, diagnostics);
                }
                else if (StartsWithKeyword(line, "chunk"))
                {
                    ParseChunk(line, lineNumber, chunks, chunkIndexByName, diagnostics);
                }
                else if (StartsWithKeyword(line, "entry"))
                {
                    var rest = line["entry".Length..].Trim();
                    if (entryName is not null || entryNumericIndex is not null)
                    {
                        AddError(diagnostics, "ASM002", "Duplicate 'entry' directive.", lineNumber);
                    }
                    else if (rest.StartsWith("@#", StringComparison.Ordinal))
                    {
                        if (!uint.TryParse(rest[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
                        {
                            AddError(diagnostics, "ASM001", $"Invalid numeric entry template index '{rest}'.", lineNumber);
                        }
                        else
                        {
                            entryNumericIndex = idx;
                            entryLine = lineNumber;
                        }
                    }
                    else if (rest.Length < 2 || rest[0] != '@')
                    {
                        AddError(diagnostics, "ASM001", "Expected 'entry @template_name' or 'entry @#<index>'.", lineNumber);
                    }
                    else
                    {
                        entryName = rest[1..].ToString();
                        entryLine = lineNumber;
                    }
                }
                else if (StartsWithKeyword(line, "template"))
                {
                    var rest = line["template".Length..].Trim();
                    if (!TryParseTemplateHeader(rest, lineNumber, out var name, out var explicitRoots, diagnostics))
                    {
                        continue;
                    }

                    if (name.Length > 0)
                    {
                        if (templateIndexByName.ContainsKey(name))
                        {
                            AddError(diagnostics, "ASM003", $"Duplicate template '@{name}'.", lineNumber);
                            continue;
                        }

                        templateIndexByName[name] = (uint)rawTemplates.Count;
                    }

                    currentTemplate = new ParsedTemplateBlock(name, lineNumber, explicitRoots);
                    rawTemplates.Add(currentTemplate);
                }
                else
                {
                    AddError(diagnostics, "ASM004", $"Unexpected top-level statement '{line}'.", lineNumber);
                }
            }
            else
            {
                if (line.Equals("end", StringComparison.Ordinal))
                {
                    currentTemplate = null;
                }
                else
                {
                    currentTemplate.BodyLines.Add((lineNumber, line.ToString()));
                }
            }
        }

        if (currentTemplate is not null)
        {
            AddError(diagnostics, "ASM005", $"Unterminated template '@{currentTemplate.Name}'; expected 'end'.", currentTemplate.HeaderLine);
        }

        // Resolve entrypoint.
        uint? entryTemplateIndex = null;
        if (entryNumericIndex is uint numEntry)
        {
            if (numEntry < (uint)rawTemplates.Count)
            {
                entryTemplateIndex = numEntry;
            }
            else
            {
                AddError(diagnostics, "ASM006", $"Entrypoint '@#{numEntry}' is out of range for {rawTemplates.Count} template(s).", entryLine);
            }
        }
        else if (entryName is not null)
        {
            if (templateIndexByName.TryGetValue(entryName, out var eIdx))
            {
                entryTemplateIndex = eIdx;
            }
            else
            {
                AddError(diagnostics, "ASM006", $"Entrypoint '@{entryName}' does not match any declared template.", entryLine);
            }
        }

        // Pass 2: Assemble each template body now that all template/import/chunk names are registered.
        var templates = ImmutableArray.CreateBuilder<NetTemplate>(rawTemplates.Count);
        for (var t = 0; t < rawTemplates.Count; t++)
        {
            var built = AssembleTemplate(
                rawTemplates[t],
                t,
                (uint)rawTemplates.Count,
                (uint)chunks.Count,
                templateIndexByName,
                importIndexByAlias,
                chunkIndexByName,
                diagnostics);
            templates.Add(built);
        }

        if (diagnostics.Count > 0)
        {
            return IsaResult.Fail<LaeradrContainer>(diagnostics.ToImmutable());
        }

        return IsaResult.Ok(new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            imports.ToImmutable(),
            templates.MoveToImmutable(),
            chunks.ToImmutable(),
            entryTemplateIndex));
    }

    private static NetTemplate AssembleTemplate(
        ParsedTemplateBlock block,
        int templateIndex,
        uint templateCount,
        uint chunkCount,
        Dictionary<string, uint> templateIndexByName,
        Dictionary<string, uint> importIndexByAlias,
        Dictionary<string, uint> chunkIndexByName,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var seam = SeamMetadata.Default;
        var explicitRoots = block.ExplicitRoots;
        uint maxSeenRootPlusOne = 0;

        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>();
        var nodeIndexByName = new Dictionary<string, uint>(StringComparer.Ordinal);
        var wires = ImmutableArray.CreateBuilder<Wire>();
        var activePairs = ImmutableArray.CreateBuilder<ActivePair>();

        foreach (var (lineNumber, lineStr) in block.BodyLines)
        {
            var line = lineStr.AsSpan();
            if (StartsWithKeyword(line, "roots"))
            {
                var rest = line["roots".Length..].Trim();
                if (!uint.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var rootCount))
                {
                    AddError(diagnostics, "ASM010", $"Invalid root port count '{rest}'.", lineNumber, templateIndex);
                }
                else
                {
                    explicitRoots = rootCount;
                }
            }
            else if (StartsWithKeyword(line, "seam"))
            {
                ParseSeam(line["seam".Length..].Trim(), lineNumber, templateIndex, ref seam, diagnostics);
            }
            else if (StartsWithKeyword(line, "node"))
            {
                ParseNode(
                    line["node".Length..].Trim(),
                    lineNumber,
                    templateIndex,
                    templateCount,
                    chunkCount,
                    nodes,
                    nodeIndexByName,
                    templateIndexByName,
                    importIndexByAlias,
                    chunkIndexByName,
                    diagnostics);
            }
            else if (StartsWithKeyword(line, "wire"))
            {
                ParseWire(
                    line["wire".Length..].Trim(),
                    lineNumber,
                    templateIndex,
                    nodeIndexByName,
                    wires,
                    ref maxSeenRootPlusOne,
                    diagnostics);
            }
            else if (StartsWithKeyword(line, "active"))
            {
                ParseActivePair(
                    line["active".Length..].Trim(),
                    lineNumber,
                    templateIndex,
                    nodeIndexByName,
                    activePairs,
                    diagnostics);
            }
            else
            {
                AddError(diagnostics, "ASM011", $"Unexpected directive '{line}' inside template '@{block.Name}'.", lineNumber, templateIndex);
            }
        }

        var rootPortCount = explicitRoots ?? maxSeenRootPlusOne;
        var templateWithoutHash = new NetTemplate(
            block.Name,
            ContentHash.Zero,
            rootPortCount,
            seam,
            nodes.ToImmutable(),
            wires.ToImmutable(),
            activePairs.ToImmutable());

        var hash = LbcCodec.ComputeTemplateHash(templateWithoutHash);
        return templateWithoutHash with { ContentHash = hash };
    }

    private static void ParseImport(
        ReadOnlySpan<char> line,
        int lineNumber,
        ImmutableArray<ImportEntry>.Builder imports,
        Dictionary<string, uint> importIndexByAlias,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        // Format: import [@alias] #<64-hex> [: <member_index>]
        var rest = line["import".Length..].Trim();
        string? alias = null;

        if (!rest.IsEmpty && rest[0] == '@')
        {
            var ws = IndexOfWhitespace(rest);
            if (ws < 0)
            {
                AddError(diagnostics, "ASM020", "Expected SHA-256 hash after import alias.", lineNumber);
                return;
            }

            alias = rest[1..ws].ToString();
            if (alias.Length == 0 || importIndexByAlias.ContainsKey(alias))
            {
                AddError(diagnostics, "ASM021", $"Invalid or duplicate import alias '@{alias}'.", lineNumber);
                return;
            }

            rest = rest[ws..].Trim();
        }

        if (rest.IsEmpty || rest[0] != '#')
        {
            AddError(diagnostics, "ASM022", "Expected '#<64-hex>' SHA-256 hash in import directive.", lineNumber);
            return;
        }

        rest = rest[1..];
        var colonIdx = rest.IndexOf(':');
        ReadOnlySpan<char> hexPart;
        uint memberIndex = 0;

        if (colonIdx >= 0)
        {
            hexPart = rest[..colonIdx].Trim();
            var memberPart = rest[(colonIdx + 1)..].Trim();
            if (!uint.TryParse(memberPart, NumberStyles.None, CultureInfo.InvariantCulture, out memberIndex))
            {
                AddError(diagnostics, "ASM023", $"Invalid import member index '{memberPart}'.", lineNumber);
                return;
            }
        }
        else
        {
            hexPart = rest.Trim();
        }

        if (!ContentHash.TryParseHex(hexPart, out var hash))
        {
            AddError(diagnostics, "ASM024", $"Invalid 64-character hex SHA-256 hash '{hexPart}'.", lineNumber);
            return;
        }

        var idx = (uint)imports.Count;
        imports.Add(new ImportEntry(hash, memberIndex, alias));
        if (alias is not null)
        {
            importIndexByAlias[alias] = idx;
        }
    }

    private static void ParseChunk(
        ReadOnlySpan<char> line,
        int lineNumber,
        ImmutableArray<ConstantChunk>.Builder chunks,
        Dictionary<string, uint> chunkIndexByName,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        // Format: chunk [@name] hex "<hex>" | chunk [@name] str "<text>"
        var rest = line["chunk".Length..].Trim();
        string? name = null;

        if (!rest.IsEmpty && rest[0] == '@')
        {
            var ws = IndexOfWhitespace(rest);
            if (ws < 0)
            {
                AddError(diagnostics, "ASM030", "Incomplete chunk directive.", lineNumber);
                return;
            }

            name = rest[1..ws].ToString();
            if (name.Length == 0 || chunkIndexByName.ContainsKey(name))
            {
                AddError(diagnostics, "ASM031", $"Invalid or duplicate chunk name '@{name}'.", lineNumber);
                return;
            }

            rest = rest[ws..].Trim();
        }
        else if (!StartsWithKeyword(rest, "hex") && !StartsWithKeyword(rest, "str"))
        {
            AddError(diagnostics, "ASM030", "Expected 'chunk [@name] hex \"...\"' or 'chunk [@name] str \"...\"'.", lineNumber);
            return;
        }

        byte[] bytes;
        if (StartsWithKeyword(rest, "hex"))
        {
            var quoted = rest["hex".Length..].Trim();
            if (!TryUnquote(quoted, out var hexStr))
            {
                AddError(diagnostics, "ASM032", "Expected quoted hex string for chunk.", lineNumber);
                return;
            }

            if (hexStr.Length == 0 || (hexStr.Length & 1) != 0)
            {
                AddError(diagnostics, "ASM033", "Chunk hex payload must have a positive even number of hex digits.", lineNumber);
                return;
            }

            try
            {
                bytes = Convert.FromHexString(hexStr);
            }
            catch (FormatException)
            {
                AddError(diagnostics, "ASM034", "Chunk hex payload contains invalid hex characters.", lineNumber);
                return;
            }

            if ((bytes.Length % ConstantChunk.AlignmentBytes) != 0)
            {
                AddError(diagnostics, "ASM035", $"Chunk hex payload length {bytes.Length} must be a multiple of {ConstantChunk.AlignmentBytes} bytes.", lineNumber);
                return;
            }
        }
        else if (StartsWithKeyword(rest, "str"))
        {
            var quoted = rest["str".Length..].Trim();
            if (!TryUnquote(quoted, out var text))
            {
                AddError(diagnostics, "ASM036", "Expected quoted string for chunk.", lineNumber);
                return;
            }

            var rawUtf8 = Encoding.UTF8.GetBytes(text);
            var paddedLen = Math.Max(ConstantChunk.AlignmentBytes, LbcFormat.AlignUpInt(rawUtf8.Length, ConstantChunk.AlignmentBytes));
            bytes = new byte[paddedLen];
            rawUtf8.CopyTo(bytes, 0);
        }
        else
        {
            AddError(diagnostics, "ASM037", "Expected 'hex' or 'str' in chunk directive.", lineNumber);
            return;
        }

        if (name is not null)
        {
            chunkIndexByName[name] = (uint)chunks.Count;
        }

        chunks.Add(ConstantChunk.Create(bytes, name));
    }

    private static bool TryParseTemplateHeader(
        ReadOnlySpan<char> rest,
        int lineNumber,
        out string name,
        out uint? explicitRoots,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        name = string.Empty;
        explicitRoots = null;

        if (rest.IsEmpty)
        {
            return true;
        }

        ReadOnlySpan<char> tail;
        if (rest[0] == '@')
        {
            var ws = IndexOfWhitespace(rest);
            if (ws < 0)
            {
                name = rest[1..].ToString();
                if (name.Length == 0 || name[0] == '#')
                {
                    AddError(diagnostics, "ASM040", "Template name cannot be empty or start with '#'.", lineNumber);
                    return false;
                }

                return true;
            }

            name = rest[1..ws].ToString();
            if (name.Length == 0 || name[0] == '#')
            {
                AddError(diagnostics, "ASM040", "Template name cannot be empty or start with '#'.", lineNumber);
                return false;
            }

            tail = rest[ws..].Trim();
        }
        else if (StartsWithKeyword(rest, "roots"))
        {
            tail = rest;
        }
        else
        {
            AddError(diagnostics, "ASM040", "Expected 'template [@name] [roots <count>]'.", lineNumber);
            return false;
        }

        if (StartsWithKeyword(tail, "roots"))
        {
            var countSpan = tail["roots".Length..].Trim();
            if (!uint.TryParse(countSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedRoots))
            {
                AddError(diagnostics, "ASM041", $"Invalid root port count '{countSpan}'.", lineNumber);
                return false;
            }

            explicitRoots = parsedRoots;
            return true;
        }

        AddError(diagnostics, "ASM042", $"Unexpected tokens '{tail}' in template header.", lineNumber);
        return false;
    }

    private static void ParseSeam(
        ReadOnlySpan<char> rest,
        int lineNumber,
        int templateIndex,
        ref SeamMetadata seam,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var width = seam.BoundaryWidth;
        var work = seam.EstimatedWork;
        var slots = seam.EstimatedSlots;
        var hint = seam.PlacementHint;

        var parts = rest.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || eq == part.Length - 1)
            {
                AddError(diagnostics, "ASM050", $"Invalid seam property '{part}'; expected key=value.", lineNumber, templateIndex);
                continue;
            }

            var key = part[..eq];
            var val = part[(eq + 1)..];
            switch (key)
            {
                case "width":
                    if (!ushort.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out width))
                    {
                        AddError(diagnostics, "ASM051", $"Invalid seam width '{val}'.", lineNumber, templateIndex);
                    }

                    break;

                case "work":
                    if (!uint.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out work))
                    {
                        AddError(diagnostics, "ASM052", $"Invalid seam work '{val}'.", lineNumber, templateIndex);
                    }

                    break;

                case "slots":
                    if (!uint.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out slots))
                    {
                        AddError(diagnostics, "ASM053", $"Invalid seam slots '{val}'.", lineNumber, templateIndex);
                    }

                    break;

                case "hint":
                    if (!LasmFormatTable.NameToHint.TryGetValue(val, out hint))
                    {
                        AddError(diagnostics, "ASM054", $"Unknown seam placement hint '{val}'.", lineNumber, templateIndex);
                    }

                    break;

                default:
                    AddError(diagnostics, "ASM055", $"Unknown seam key '{key}'.", lineNumber, templateIndex);
                    break;
            }
        }

        seam = new SeamMetadata(width, work, slots, hint);
    }

    private static void ParseNode(
        ReadOnlySpan<char> rest,
        int lineNumber,
        int templateIndex,
        uint templateCount,
        uint chunkCount,
        ImmutableArray<NodeDescriptor>.Builder nodes,
        Dictionary<string, uint> nodeIndexByName,
        Dictionary<string, uint> templateIndexByName,
        Dictionary<string, uint> importIndexByAlias,
        Dictionary<string, uint> chunkIndexByName,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var colon = rest.IndexOf(':');
        if (colon <= 0)
        {
            AddError(diagnostics, "ASM060", "Expected 'node <id> : <SPEC>'.", lineNumber, templateIndex);
            return;
        }

        var nodeName = rest[..colon].Trim().ToString();
        if (nodeName.Length == 0 || nodeIndexByName.ContainsKey(nodeName))
        {
            AddError(diagnostics, "ASM061", $"Invalid or duplicate node identifier '{nodeName}'.", lineNumber, templateIndex);
            return;
        }

        var spec = rest[(colon + 1)..].Trim();
        if (!TryParseNodeSpec(spec, lineNumber, templateIndex, templateCount, chunkCount, templateIndexByName, importIndexByAlias, chunkIndexByName, out var descriptor, diagnostics))
        {
            return;
        }

        nodeIndexByName[nodeName] = (uint)nodes.Count;
        nodes.Add(descriptor);
    }

    private static bool TryParseNodeSpec(
        ReadOnlySpan<char> spec,
        int lineNumber,
        int templateIndex,
        uint templateCount,
        uint chunkCount,
        Dictionary<string, uint> templateIndexByName,
        Dictionary<string, uint> importIndexByAlias,
        Dictionary<string, uint> chunkIndexByName,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;

        if (spec.Equals("ERA", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Era();
            return true;
        }

        if (spec.Equals("CON", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Con();
            return true;
        }

        if (spec.Equals("SWI", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Swi();
            return true;
        }

        if (spec.Equals("SEND", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Send();
            return true;
        }

        if (spec.Equals("MERGE", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Merge();
            return true;
        }

        if (spec.Equals("IMM_NONE", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.ImmSingleton(0);
            return true;
        }

        if (TryExtractCall(spec, "DUP", out var dupArg))
        {
            if (!ushort.TryParse(dupArg, NumberStyles.None, CultureInfo.InvariantCulture, out var label) || label == 0)
            {
                AddError(diagnostics, "ASM062", $"DUP label '{dupArg}' must be in 1..65535.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Dup(label);
            return true;
        }

        if (TryExtractCall(spec, "REF", out var refArgs))
        {
            return TryParseRef(refArgs, lineNumber, templateIndex, templateCount, templateIndexByName, importIndexByAlias, out descriptor, diagnostics);
        }

        if (TryExtractCall(spec, "TAG", out var tagArg))
        {
            if (!uint.TryParse(tagArg, NumberStyles.None, CultureInfo.InvariantCulture, out var tagId))
            {
                AddError(diagnostics, "ASM063", $"Invalid TAG id '{tagArg}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Tag(tagId);
            return true;
        }

        if (spec.StartsWith("NUM64.", StringComparison.Ordinal))
        {
            return TryParseNum64(spec["NUM64.".Length..], lineNumber, templateIndex, out descriptor, diagnostics);
        }

        if (spec.StartsWith("ERR.", StringComparison.Ordinal))
        {
            return TryParseErr(spec["ERR.".Length..], lineNumber, templateIndex, out descriptor, diagnostics);
        }

        if (spec.StartsWith("OP_INT.", StringComparison.Ordinal))
        {
            var opName = spec["OP_INT.".Length..].ToString();
            if (!LasmFormatTable.NameToIntOp.TryGetValue(opName, out var op))
            {
                AddError(diagnostics, "ASM064", $"Unknown OP_INT sub-op '{opName}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.OpInt(op);
            return true;
        }

        if (spec.StartsWith("OP_BIT.", StringComparison.Ordinal))
        {
            var opName = spec["OP_BIT.".Length..].ToString();
            if (!LasmFormatTable.NameToBitOp.TryGetValue(opName, out var op))
            {
                AddError(diagnostics, "ASM064", $"Unknown OP_BIT sub-op '{opName}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.OpBit(op);
            return true;
        }

        if (spec.StartsWith("OP_CMP.", StringComparison.Ordinal))
        {
            var opName = spec["OP_CMP.".Length..].ToString();
            if (!LasmFormatTable.NameToCmpOp.TryGetValue(opName, out var op))
            {
                AddError(diagnostics, "ASM064", $"Unknown OP_CMP sub-op '{opName}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.OpCmp(op);
            return true;
        }

        if (spec.StartsWith("OP_FLT.", StringComparison.Ordinal))
        {
            var opName = spec["OP_FLT.".Length..].ToString();
            if (!LasmFormatTable.NameToFltOp.TryGetValue(opName, out var op))
            {
                AddError(diagnostics, "ASM064", $"Unknown OP_FLT sub-op '{opName}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.OpFlt(op);
            return true;
        }

        if (spec.StartsWith("CHUNK.", StringComparison.Ordinal))
        {
            return TryParseChunkNode(spec["CHUNK.".Length..], lineNumber, templateIndex, chunkCount, chunkIndexByName, out descriptor, diagnostics);
        }

        if (TryExtractCall(spec, "PROXY", out var proxyArgs))
        {
            return TryParseProxy(proxyArgs, lineNumber, templateIndex, out descriptor, diagnostics);
        }

        if (spec.StartsWith("EXT_MEM.", StringComparison.Ordinal))
        {
            var opName = spec["EXT_MEM.".Length..].ToString();
            if (!LasmFormatTable.NameToExtMemOp.TryGetValue(opName, out var op))
            {
                AddError(diagnostics, "ASM064", $"Unknown EXT_MEM sub-op '{opName}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.ExtMem(op);
            return true;
        }

        if (TryExtractCall(spec, "CAP", out var capArgs))
        {
            return TryParseCap(capArgs, lineNumber, templateIndex, out descriptor, diagnostics);
        }

        if (spec.StartsWith("IMM_", StringComparison.Ordinal))
        {
            return TryParseImmediate(spec, lineNumber, templateIndex, out descriptor, diagnostics);
        }

        AddError(diagnostics, "ASM065", $"Unknown node specification '{spec}'.", lineNumber, templateIndex);
        return false;
    }

    private static bool TryParseRef(
        ReadOnlySpan<char> args,
        int lineNumber,
        int templateIndex,
        uint templateCount,
        Dictionary<string, uint> templateIndexByName,
        Dictionary<string, uint> importIndexByAlias,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        var comma = args.IndexOf(',');
        var targetSpan = (comma >= 0 ? args[..comma] : args).Trim();
        byte auxCount = 1;

        if (comma >= 0)
        {
            var auxPart = args[(comma + 1)..].Trim();
            if (!auxPart.StartsWith("aux=", StringComparison.Ordinal)
                || !byte.TryParse(auxPart["aux=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out auxCount)
                || auxCount is not (1 or 2))
            {
                AddError(diagnostics, "ASM066", $"Invalid REF aux specification '{auxPart}'; expected aux=1 or aux=2.", lineNumber, templateIndex);
                return false;
            }
        }

        if (targetSpan.Length < 2)
        {
            AddError(diagnostics, "ASM067", $"Invalid REF target '{targetSpan}'.", lineNumber, templateIndex);
            return false;
        }

        if (targetSpan.StartsWith("@#", StringComparison.Ordinal))
        {
            if (!uint.TryParse(targetSpan[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var numericLocalIdx)
                || (numericLocalIdx & RefTarget.ExternalBit) != 0
                || numericLocalIdx >= templateCount)
            {
                AddError(diagnostics, "ASM068", $"REF references out-of-range local template '{targetSpan}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Ref(RefTarget.LocalTemplate(numericLocalIdx), auxCount);
            return true;
        }

        if (targetSpan[0] == '@')
        {
            var name = targetSpan[1..].ToString();
            if (!templateIndexByName.TryGetValue(name, out var localIdx))
            {
                AddError(diagnostics, "ASM068", $"REF references unknown local template '@{name}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Ref(RefTarget.LocalTemplate(localIdx), auxCount);
            return true;
        }

        if (targetSpan[0] == '#')
        {
            var impKey = targetSpan[1..].ToString();
            if (importIndexByAlias.TryGetValue(impKey, out var impIdx))
            {
                descriptor = NodeDescriptor.Ref(RefTarget.ExternalImport(impIdx), auxCount);
                return true;
            }

            if (uint.TryParse(impKey, NumberStyles.None, CultureInfo.InvariantCulture, out var numericImpIdx))
            {
                if ((numericImpIdx & RefTarget.ExternalBit) != 0)
                {
                    AddError(diagnostics, "ASM069", $"REF external import index '#{impKey}' exceeds maximum 31-bit index.", lineNumber, templateIndex);
                    return false;
                }

                descriptor = NodeDescriptor.Ref(RefTarget.ExternalImport(numericImpIdx), auxCount);
                return true;
            }

            AddError(diagnostics, "ASM069", $"REF references unknown external import '#{impKey}'.", lineNumber, templateIndex);
            return false;
        }

        AddError(diagnostics, "ASM067", $"REF target '{targetSpan}' must start with '@' (local template) or '#' (external import).", lineNumber, templateIndex);
        return false;
    }

    private static bool TryParseNum64(
        ReadOnlySpan<char> tail,
        int lineNumber,
        int templateIndex,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        if (TryExtractCall(tail, "I64", out var i64Arg))
        {
            if (!long.TryParse(i64Arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            {
                AddError(diagnostics, "ASM070", $"Invalid I64 literal '{i64Arg}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Num64I64(v);
            return true;
        }

        if (TryExtractCall(tail, "U64", out var u64Arg))
        {
            if (!ulong.TryParse(u64Arg, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                AddError(diagnostics, "ASM070", $"Invalid U64 literal '{u64Arg}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Num64U64(v);
            return true;
        }

        if (TryExtractCall(tail, "F64", out var f64Arg))
        {
            if (f64Arg.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!ulong.TryParse(f64Arg[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
                {
                    AddError(diagnostics, "ASM070", $"Invalid F64 hex bits '{f64Arg}'.", lineNumber, templateIndex);
                    return false;
                }

                descriptor = new NodeDescriptor(NodeKind.Num64, 0, (ushort)Num64SubKind.F64, bits);
                return true;
            }

            if (!double.TryParse(f64Arg, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
            {
                AddError(diagnostics, "ASM070", $"Invalid F64 literal '{f64Arg}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Num64F64(v);
            return true;
        }

        AddError(diagnostics, "ASM070", $"Unknown NUM64 form 'NUM64.{tail}'.", lineNumber, templateIndex);
        return false;
    }

    private static bool TryParseErr(
        ReadOnlySpan<char> tail,
        int lineNumber,
        int templateIndex,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        if (tail.Equals("OVERFLOW", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Err(ErrCodes.Overflow);
            return true;
        }

        if (tail.Equals("DIV_BY_ZERO", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Err(ErrCodes.DivByZero);
            return true;
        }

        if (tail.Equals("CONTRACT_VIOLATION", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Err(ErrCodes.ContractViolation);
            return true;
        }

        if (tail.Equals("REVOKED", StringComparison.Ordinal))
        {
            descriptor = NodeDescriptor.Err(ErrCodes.Revoked);
            return true;
        }

        if (TryExtractCall(tail, "USER", out var codeArg))
        {
            if (!ushort.TryParse(codeArg, NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code < ErrCodes.UserBase)
            {
                AddError(diagnostics, "ASM071", $"ERR.USER code '{codeArg}' must be in {ErrCodes.UserBase}..65535.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.Err(code);
            return true;
        }

        AddError(diagnostics, "ASM071", $"Unknown ERR form 'ERR.{tail}'.", lineNumber, templateIndex);
        return false;
    }

    private static bool TryParseChunkNode(
        ReadOnlySpan<char> tail,
        int lineNumber,
        int templateIndex,
        uint chunkCount,
        Dictionary<string, uint> chunkIndexByName,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        if (TryExtractCall(tail, "CONST", out var constArg))
        {
            if (constArg.Length >= 2 && constArg[0] == '#')
            {
                if (!uint.TryParse(constArg[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var numericChunkIdx)
                    || numericChunkIdx >= chunkCount)
                {
                    AddError(diagnostics, "ASM073", $"CHUNK.CONST references out-of-range chunk '{constArg}'.", lineNumber, templateIndex);
                    return false;
                }

                descriptor = NodeDescriptor.ChunkConst(numericChunkIdx);
                return true;
            }

            if (constArg.Length < 2 || constArg[0] != '@')
            {
                AddError(diagnostics, "ASM072", $"Expected '@chunk_name' or '#<index>' in CHUNK.CONST({constArg}).", lineNumber, templateIndex);
                return false;
            }

            var name = constArg[1..].ToString();
            if (!chunkIndexByName.TryGetValue(name, out var chunkIdx))
            {
                AddError(diagnostics, "ASM073", $"CHUNK.CONST references unknown chunk '@{name}'.", lineNumber, templateIndex);
                return false;
            }

            descriptor = NodeDescriptor.ChunkConst(chunkIdx);
            return true;
        }

        var paren = tail.IndexOf('(');
        var opName = (paren >= 0 ? tail[..paren] : tail).ToString();
        if (!LasmFormatTable.NameToChunkOp.TryGetValue(opName, out var op) || op == ChunkOp.Const)
        {
            AddError(diagnostics, "ASM074", $"Unknown CHUNK sub-op '{tail}'.", lineNumber, templateIndex);
            return false;
        }

        byte auxCount = 2;
        if (paren >= 0)
        {
            if (!tail.EndsWith(")", StringComparison.Ordinal))
            {
                AddError(diagnostics, "ASM074", $"Malformed CHUNK arguments '{tail}'.", lineNumber, templateIndex);
                return false;
            }

            var auxArg = tail[(paren + 1)..^1].Trim();
            if (!auxArg.StartsWith("aux=", StringComparison.Ordinal)
                || !byte.TryParse(auxArg["aux=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out auxCount)
                || auxCount is not (1 or 2))
            {
                AddError(diagnostics, "ASM074", $"Invalid CHUNK aux argument '{auxArg}'.", lineNumber, templateIndex);
                return false;
            }
        }

        descriptor = new NodeDescriptor(NodeKind.Chunk, auxCount, (ushort)op, 0);
        return true;
    }

    private static bool TryParseProxy(
        ReadOnlySpan<char> args,
        int lineNumber,
        int templateIndex,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        ushort tile = 0;
        uint slot = 0;
        ushort port = 0;
        bool hasTile = false, hasSlot = false, hasPort = false;

        foreach (var rawPart in args.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || eq == part.Length - 1)
            {
                AddError(diagnostics, "ASM075", $"Invalid PROXY argument '{part}'.", lineNumber, templateIndex);
                return false;
            }

            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            switch (key)
            {
                case "tile":
                    if (!ushort.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out tile))
                    {
                        AddError(diagnostics, "ASM075", $"Invalid PROXY tile '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasTile = true;
                    break;

                case "slot":
                    if (!uint.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out slot))
                    {
                        AddError(diagnostics, "ASM075", $"Invalid PROXY slot '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasSlot = true;
                    break;

                case "port":
                    if (!ushort.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out port))
                    {
                        AddError(diagnostics, "ASM075", $"Invalid PROXY port '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasPort = true;
                    break;

                default:
                    AddError(diagnostics, "ASM075", $"Unknown PROXY field '{key}'.", lineNumber, templateIndex);
                    return false;
            }
        }

        if (!hasTile || !hasSlot || !hasPort)
        {
            AddError(diagnostics, "ASM075", "PROXY requires tile=, slot=, and port= arguments.", lineNumber, templateIndex);
            return false;
        }

        descriptor = NodeDescriptor.Proxy(tile, slot, port);
        return true;
    }

    private static bool TryParseCap(
        ReadOnlySpan<char> args,
        int lineNumber,
        int templateIndex,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;
        uint target = 0;
        uint gen = 0;
        ushort perms = 0;
        bool hasTarget = false, hasGen = false, hasPerms = false;

        foreach (var rawPart in args.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || eq == part.Length - 1)
            {
                AddError(diagnostics, "ASM076", $"Invalid CAP argument '{part}'.", lineNumber, templateIndex);
                return false;
            }

            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            switch (key)
            {
                case "target":
                    if (!uint.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out target))
                    {
                        AddError(diagnostics, "ASM076", $"Invalid CAP target '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasTarget = true;
                    break;

                case "gen":
                    if (!uint.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out gen))
                    {
                        AddError(diagnostics, "ASM076", $"Invalid CAP gen '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasGen = true;
                    break;

                case "perms":
                    if (!ushort.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out perms))
                    {
                        AddError(diagnostics, "ASM076", $"Invalid CAP perms '{val}'.", lineNumber, templateIndex);
                        return false;
                    }

                    hasPerms = true;
                    break;

                default:
                    AddError(diagnostics, "ASM076", $"Unknown CAP field '{key}'.", lineNumber, templateIndex);
                    return false;
            }
        }

        if (!hasTarget || !hasGen || !hasPerms)
        {
            AddError(diagnostics, "ASM076", "CAP requires target=, gen=, and perms= arguments.", lineNumber, templateIndex);
            return false;
        }

        descriptor = NodeDescriptor.Cap(target, gen, perms);
        return true;
    }

    private static bool TryParseImmediate(
        ReadOnlySpan<char> spec,
        int lineNumber,
        int templateIndex,
        out NodeDescriptor descriptor,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        descriptor = default;

        if (TryExtractCall(spec, "IMM_I8", out var arg))
        {
            if (sbyte.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmI8(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_I16", out arg))
        {
            if (short.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmI16(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_I32", out arg))
        {
            if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmI32(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_U8", out arg))
        {
            if (byte.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmU8(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_U16", out arg))
        {
            if (ushort.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmU16(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_U32", out arg))
        {
            if (uint.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmU32(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_F32", out arg))
        {
            if (arg.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (uint.TryParse(arg[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
                {
                    descriptor = new NodeDescriptor(NodeKind.ImmF32, 0, 0, bits);
                    return true;
                }
            }
            else if (float.TryParse(arg, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmF32(v);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_BOOL", out arg))
        {
            if (arg.Equals("true", StringComparison.Ordinal))
            {
                descriptor = NodeDescriptor.ImmBool(true);
                return true;
            }

            if (arg.Equals("false", StringComparison.Ordinal))
            {
                descriptor = NodeDescriptor.ImmBool(false);
                return true;
            }
        }
        else if (TryExtractCall(spec, "IMM_SINGLETON", out arg))
        {
            if (uint.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                descriptor = NodeDescriptor.ImmSingleton(v);
                return true;
            }
        }

        AddError(diagnostics, "ASM077", $"Invalid immediate node specification '{spec}'.", lineNumber, templateIndex);
        return false;
    }

    private static void ParseWire(
        ReadOnlySpan<char> rest,
        int lineNumber,
        int templateIndex,
        Dictionary<string, uint> nodeIndexByName,
        ImmutableArray<Wire>.Builder wires,
        ref uint maxSeenRootPlusOne,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var arrow = rest.IndexOf("<->", StringComparison.Ordinal);
        if (arrow < 0)
        {
            AddError(diagnostics, "ASM080", "Expected 'wire <port_a> <-> <port_b>'.", lineNumber, templateIndex);
            return;
        }

        var leftSpan = rest[..arrow].Trim();
        var rightSpan = rest[(arrow + 3)..].Trim();

        if (!TryParsePortRef(leftSpan, lineNumber, templateIndex, nodeIndexByName, out var portA, ref maxSeenRootPlusOne, diagnostics))
        {
            return;
        }

        if (!TryParsePortRef(rightSpan, lineNumber, templateIndex, nodeIndexByName, out var portB, ref maxSeenRootPlusOne, diagnostics))
        {
            return;
        }

        wires.Add(new Wire(portA, portB));
    }

    private static bool TryParsePortRef(
        ReadOnlySpan<char> token,
        int lineNumber,
        int templateIndex,
        Dictionary<string, uint> nodeIndexByName,
        out PortRef port,
        ref uint maxSeenRootPlusOne,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        port = default;
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1)
        {
            AddError(diagnostics, "ASM081", $"Invalid port reference '{token}'; expected 'root.<idx>' or '<node>.p|a0|a1'.", lineNumber, templateIndex);
            return false;
        }

        var head = token[..dot];
        var tail = token[(dot + 1)..];

        if (head.Equals("root", StringComparison.Ordinal))
        {
            if (!uint.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var rootIdx)
                || rootIdx == uint.MaxValue)
            {
                AddError(diagnostics, "ASM082", $"Invalid or out-of-range root port index '{tail}'.", lineNumber, templateIndex);
                return false;
            }

            if (rootIdx + 1 > maxSeenRootPlusOne)
            {
                maxSeenRootPlusOne = rootIdx + 1;
            }

            port = PortRef.Root(rootIdx);
            return true;
        }

        var nodeName = head.ToString();
        if (!nodeIndexByName.TryGetValue(nodeName, out var nodeIdx))
        {
            AddError(diagnostics, "ASM083", $"Wire references unknown node '{nodeName}'.", lineNumber, templateIndex);
            return false;
        }

        PortSlot slot;
        if (tail.Equals("p", StringComparison.Ordinal))
        {
            slot = PortSlot.Principal;
        }
        else if (tail.Equals("a0", StringComparison.Ordinal))
        {
            slot = PortSlot.Aux0;
        }
        else if (tail.Equals("a1", StringComparison.Ordinal))
        {
            slot = PortSlot.Aux1;
        }
        else
        {
            AddError(diagnostics, "ASM084", $"Invalid port slot '{tail}'; expected 'p', 'a0', or 'a1'.", lineNumber, templateIndex);
            return false;
        }

        port = PortRef.Node(nodeIdx, slot);
        return true;
    }

    private static void ParseActivePair(
        ReadOnlySpan<char> rest,
        int lineNumber,
        int templateIndex,
        Dictionary<string, uint> nodeIndexByName,
        ImmutableArray<ActivePair>.Builder activePairs,
        ImmutableArray<IsaDiagnostic>.Builder diagnostics)
    {
        var arrow = rest.IndexOf("<->", StringComparison.Ordinal);
        if (arrow < 0)
        {
            AddError(diagnostics, "ASM085", "Expected 'active <node_a> <-> <node_b>'.", lineNumber, templateIndex);
            return;
        }

        var leftName = rest[..arrow].Trim().ToString();
        var rightName = rest[(arrow + 3)..].Trim().ToString();

        if (!nodeIndexByName.TryGetValue(leftName, out var nodeA))
        {
            AddError(diagnostics, "ASM086", $"Active pair references unknown node '{leftName}'.", lineNumber, templateIndex);
            return;
        }

        if (!nodeIndexByName.TryGetValue(rightName, out var nodeB))
        {
            AddError(diagnostics, "ASM086", $"Active pair references unknown node '{rightName}'.", lineNumber, templateIndex);
            return;
        }

        activePairs.Add(new ActivePair(nodeA, nodeB));
    }

    private static ReadOnlySpan<char> StripComment(ReadOnlySpan<char> line)
    {
        var inQuotes = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ';')
            {
                return line[..i];
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                return line[..i];
            }
        }

        return line;
    }

    private static bool StartsWithKeyword(ReadOnlySpan<char> line, ReadOnlySpan<char> keyword) =>
        line.StartsWith(keyword, StringComparison.Ordinal)
        && (line.Length == keyword.Length || char.IsWhiteSpace(line[keyword.Length]));

    private static int IndexOfWhitespace(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (char.IsWhiteSpace(span[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryExtractCall(ReadOnlySpan<char> spec, ReadOnlySpan<char> prefix, out ReadOnlySpan<char> inner)
    {
        if (spec.Length >= prefix.Length + 2
            && spec.StartsWith(prefix, StringComparison.Ordinal)
            && spec[prefix.Length] == '('
            && spec[^1] == ')')
        {
            inner = spec[(prefix.Length + 1)..^1].Trim();
            return true;
        }

        inner = default;
        return false;
    }

    private static bool TryUnquote(ReadOnlySpan<char> quoted, out string value)
    {
        value = string.Empty;
        if (quoted.Length < 2 || quoted[0] != '"')
        {
            return false;
        }

        var sb = new StringBuilder(quoted.Length - 2);
        var escaped = false;
        for (var i = 1; i < quoted.Length; i++)
        {
            var c = quoted[i];
            if (escaped)
            {
                switch (c)
                {
                    case '"':
                        sb.Append('"');
                        break;
                    case '\\':
                        sb.Append('\\');
                        break;
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 'r':
                        sb.Append('\r');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case '0':
                        sb.Append('\0');
                        break;
                    default:
                        return false;
                }

                escaped = false;
            }
            else if (c == '\\')
            {
                escaped = true;
            }
            else if (c == '"')
            {
                // Closing quote must be the final character (no trailing junk or extra quotes).
                if (i != quoted.Length - 1)
                {
                    return false;
                }

                value = sb.ToString();
                return true;
            }
            else
            {
                sb.Append(c);
            }
        }

        return false;
    }

    private static void AddError(
        ImmutableArray<IsaDiagnostic>.Builder diagnostics,
        string code,
        string message,
        int line,
        int? templateIndex = null) =>
        diagnostics.Add(new IsaDiagnostic(
            code,
            DiagnosticSeverity.Error,
            message,
            TemplateIndex: templateIndex,
            Line: line));

    private sealed class ParsedTemplateBlock(string name, int headerLine, uint? explicitRoots)
    {
        public string Name { get; } = name;
        public int HeaderLine { get; } = headerLine;
        public uint? ExplicitRoots { get; } = explicitRoots;
        public List<(int LineNumber, string Text)> BodyLines { get; } = [];
    }
}
