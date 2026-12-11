using System.Buffers.Binary;
using System.Numerics;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Scaled;

namespace Laeradr.Simulator.Tile;

public sealed partial class TileEngine
{
    private void ExecuteDataOp(int opSlot, int valSlot, byte regionId)
    {
        ref var op = ref _slots[opSlot];

        // Unary BitOp / FltOp complete in 1 cycle without currying!
        if (!op.IsCurried && IsUnaryDataOp(op.Kind, op.SubOpOrLabelRaw))
        {
            _counters.DataOps++;
            var aux0 = op.Aux0Raw;
            var outPort = op.Aux1Raw;
            var opKind = op.Kind;
            var subOp = op.SubOpOrLabelRaw;
            var val = _slots[valSlot];

            FreeSlot(opSlot);
            FreeSlot(valSlot);
            AttachEra(aux0, regionId);

            var resultSlot = opKind == NodeKind.OpBit
                ? EvalUnaryBitOp((BitOp)subOp, val, regionId)
                : EvalUnaryFltOp((FltOp)subOp, val, regionId);
            LinkPorts(PortValue.FromSlot(resultSlot, PortSlot.Principal), outPort);
            return;
        }

        // Stage 1: capture operand A slot in Aux0, set CurriedBit, and link Principal to operand B.
        if (!op.IsCurried)
        {
            var operandB = op.Aux0Raw;
            op.FlagsRaw |= NodeSlot.CurriedBit;
            op.Aux0Raw = PortValue.FromSlot(valSlot, PortSlot.Principal);
            _slots[valSlot].PrincipalRaw = PortValue.Unwired;
            LinkPorts(PortValue.FromSlot(opSlot, PortSlot.Principal), operandB);
            return;
        }

        // Stage 2: evaluate binary op(slotA, valSlot) -> outPort.
        _counters.DataOps++;
        var slotAIdx = op.Aux0Raw.SlotIndex;
        var outContinuation = op.Aux1Raw;
        var kind = op.Kind;
        var sub = op.SubOpOrLabelRaw;
        var valA = _slots[slotAIdx];
        var valB = _slots[valSlot];

        FreeSlot(slotAIdx);
        FreeSlot(valSlot);
        FreeSlot(opSlot);

        // Fast path for common i32 AddChecked / SubChecked / AddWrap / SubWrap
        if (kind == NodeKind.OpInt && valA.Kind == NodeKind.ImmI32 && valB.Kind == NodeKind.ImmI32)
        {
            var ia = unchecked((int)valA.PayloadLoRaw);
            var ib = unchecked((int)valB.PayloadLoRaw);
            int fastRes;
            switch ((IntOp)sub)
            {
                case IntOp.AddChecked:
                    {
                        var sum = (long)ia + ib;
                        fastRes = sum is < int.MinValue or > int.MaxValue
                            ? AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId)
                            : AllocateImmI32((int)sum, regionId);
                        LinkPorts(PortValue.FromSlot(fastRes, PortSlot.Principal), outContinuation);
                        return;
                    }
                case IntOp.SubChecked:
                    {
                        var diff = (long)ia - ib;
                        fastRes = diff is < int.MinValue or > int.MaxValue
                            ? AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId)
                            : AllocateImmI32((int)diff, regionId);
                        LinkPorts(PortValue.FromSlot(fastRes, PortSlot.Principal), outContinuation);
                        return;
                    }
                case IntOp.AddWrap:
                    fastRes = AllocateImmI32(unchecked(ia + ib), regionId);
                    LinkPorts(PortValue.FromSlot(fastRes, PortSlot.Principal), outContinuation);
                    return;
                case IntOp.SubWrap:
                    fastRes = AllocateImmI32(unchecked(ia - ib), regionId);
                    LinkPorts(PortValue.FromSlot(fastRes, PortSlot.Principal), outContinuation);
                    return;
            }
        }

        var resSlot = kind switch
        {
            NodeKind.OpInt => EvalBinaryIntOp((IntOp)sub, valA, valB, regionId),
            NodeKind.OpBit => EvalBinaryBitOp((BitOp)sub, valA, valB, regionId),
            NodeKind.OpCmp => EvalBinaryCmpOp((CmpOp)sub, valA, valB, regionId),
            NodeKind.OpFlt => EvalBinaryFltOp((FltOp)sub, valA, valB, regionId),
            _ => AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId),
        };

        LinkPorts(PortValue.FromSlot(resSlot, PortSlot.Principal), outContinuation);
    }

    private void ExecuteChunkOp(int opSlot, int valSlot, byte regionId)
    {
        ref var op = ref _slots[opSlot];
        if (!op.IsCurried)
        {
            var operandB = op.Aux0Raw;
            op.FlagsRaw |= NodeSlot.CurriedBit;
            op.Aux0Raw = PortValue.FromSlot(valSlot, PortSlot.Principal);
            _slots[valSlot].PrincipalRaw = PortValue.Unwired;
            LinkPorts(PortValue.FromSlot(opSlot, PortSlot.Principal), operandB);
            return;
        }

        _counters.DataOps++;
        var slotAIdx = op.Aux0Raw.SlotIndex;
        var outPort = op.Aux1Raw;
        var chunkOp = (ChunkOp)op.SubOpOrLabelRaw;
        var valA = _slots[slotAIdx];
        var valB = _slots[valSlot];

        if (valA.Kind != NodeKind.Chunk || valA.SubOpOrLabelRaw != (ushort)ChunkOp.Const)
        {
            FreeSlot(slotAIdx);
            FreeSlot(valSlot);
            FreeSlot(opSlot);
            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
            return;
        }

        var handleA = (int)valA.PayloadLoRaw;
        var lenA = (int)valA.PayloadHiRaw;

        switch (chunkOp)
        {
            case ChunkOp.LoadElem:
                {
                    var okIdx = TryExtractUInt64(valB, out var idx) && idx < (ulong)lenA;
                    var result = okIdx
                        ? AllocateImmU8(_chunkPool.GetReadOnlySpan(handleA)[(int)idx], regionId)
                        : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                    FreeSlot(slotAIdx);
                    FreeSlot(valSlot);
                    FreeSlot(opSlot);
                    LinkPorts(PortValue.FromSlot(result, PortSlot.Principal), outPort);
                    return;
                }

            case ChunkOp.StoreElem:
                {
                    // Linear in-place update! valB encodes (index << 8) | byteValue.
                    if (TryExtractUInt64(valB, out var packed))
                    {
                        var idx = (int)(packed >> 8);
                        var byteVal = (byte)(packed & 0xFF);
                        if ((uint)idx < (uint)ChunkPool.ChunkSizeBytes)
                        {
                            _chunkPool.GetSpan(handleA)[idx] = byteVal;
                            // Transfer ownership of handleA directly to the output slot (zero copy!).
                            _slots[slotAIdx].KindRaw = NodeSlot.FreeKind;
                            _freeStack[_freeTop++] = slotAIdx;
                            _liveSlotCount--;
                            GetOrCreateRegion(_slots[slotAIdx].RegionId).RecordSlotFreed();

                            FreeSlot(valSlot);
                            FreeSlot(opSlot);

                            var updated = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                            _slots[updated].PayloadLoRaw = (uint)handleA;
                            _slots[updated].PayloadHiRaw = (uint)Math.Max(lenA, idx + 1);
                            LinkPorts(PortValue.FromSlot(updated, PortSlot.Principal), outPort);
                            return;
                        }
                    }

                    FreeSlot(slotAIdx);
                    FreeSlot(valSlot);
                    FreeSlot(opSlot);
                    var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                    LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                    return;
                }

            case ChunkOp.Slice:
                {
                    // valB encodes (start << 8) | length.
                    if (TryExtractUInt64(valB, out var packed))
                    {
                        var start = (int)(packed >> 8);
                        var length = (int)(packed & 0xFF);
                        if (start >= 0 && length >= 0 && start + length <= lenA)
                        {
                            var newHandle = _chunkPool.Allocate(_chunkPool.GetReadOnlySpan(handleA).Slice(start, length));
                            FreeSlot(slotAIdx);
                            FreeSlot(valSlot);
                            FreeSlot(opSlot);

                            var sliced = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                            _slots[sliced].PayloadLoRaw = (uint)newHandle;
                            _slots[sliced].PayloadHiRaw = (uint)length;
                            LinkPorts(PortValue.FromSlot(sliced, PortSlot.Principal), outPort);
                            return;
                        }
                    }

                    FreeSlot(slotAIdx);
                    FreeSlot(valSlot);
                    FreeSlot(opSlot);
                    var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                    LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                    return;
                }

            case ChunkOp.Concat:
                {
                    if (valB.Kind == NodeKind.Chunk && valB.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
                    {
                        var handleB = (int)valB.PayloadLoRaw;
                        var lenB = (int)valB.PayloadHiRaw;
                        var total = Math.Min(ChunkPool.ChunkSizeBytes, lenA + lenB);
                        var newHandle = _chunkPool.AllocateEmpty();
                        var dest = _chunkPool.GetSpan(newHandle);
                        dest.Clear();
                        var copyA = Math.Min(lenA, ChunkPool.ChunkSizeBytes);
                        _chunkPool.GetReadOnlySpan(handleA)[..copyA].CopyTo(dest);
                        var copyB = Math.Min(lenB, ChunkPool.ChunkSizeBytes - copyA);
                        if (copyB > 0)
                        {
                            _chunkPool.GetReadOnlySpan(handleB)[..copyB].CopyTo(dest[copyA..]);
                        }

                        FreeSlot(slotAIdx);
                        FreeSlot(valSlot);
                        FreeSlot(opSlot);

                        var combined = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                        _slots[combined].PayloadLoRaw = (uint)newHandle;
                        _slots[combined].PayloadHiRaw = (uint)total;
                        LinkPorts(PortValue.FromSlot(combined, PortSlot.Principal), outPort);
                        return;
                    }

                    FreeSlot(slotAIdx);
                    FreeSlot(valSlot);
                    FreeSlot(opSlot);
                    var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                    LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                    return;
                }

            default:
                FreeSlot(slotAIdx);
                FreeSlot(valSlot);
                FreeSlot(opSlot);
                var defErr = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                LinkPorts(PortValue.FromSlot(defErr, PortSlot.Principal), outPort);
                return;
        }
    }

    private void ExecuteExtMem(int extSlot, int valSlot, byte regionId)
    {
        ref var op = ref _slots[extSlot];
        if (!op.IsCurried)
        {
            var operandB = op.Aux0Raw;
            op.FlagsRaw |= NodeSlot.CurriedBit;
            op.Aux0Raw = PortValue.FromSlot(valSlot, PortSlot.Principal);
            _slots[valSlot].PrincipalRaw = PortValue.Unwired;
            LinkPorts(PortValue.FromSlot(extSlot, PortSlot.Principal), operandB);
            return;
        }

        _counters.DataOps++;
        var addrSlotIdx = op.Aux0Raw.SlotIndex;
        var outPort = op.Aux1Raw;
        var memOp = (ExtMemOp)op.SubOpOrLabelRaw;

        if (_bufferBackend is not null)
        {
            ExecuteBufferCapExtMem(extSlot, addrSlotIdx, valSlot, memOp, outPort, regionId);
            return;
        }

        ExecuteLegacyExtMem(extSlot, addrSlotIdx, valSlot, memOp, outPort, regionId);
    }

    private void ExecuteBufferCapExtMem(
        int extSlot,
        int addrSlotIdx,
        int valSlot,
        ExtMemOp memOp,
        PortValue outPort,
        byte regionId)
    {
        var secondVal = _slots[valSlot];
        if (!TryExtractBufferDescriptor(addrSlotIdx, out var bufId, out var bufGen, out var bufPerms, out var byteOffset, out var descErr, regionId))
        {
            EraseOrFreeSlot(valSlot, regionId);
            FreeSlot(extSlot);
            var err = AllocateSlot(NodeKind.Err, descErr, regionId);
            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
            return;
        }

        var backend = _bufferBackend!;
        switch (memOp)
        {
            case ExtMemOp.Load:
                {
                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: false, byteOffset, 8, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var loaded = BinaryPrimitives.ReadUInt64LittleEndian(slice);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateNum64U64(loaded, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.Store:
                {
                    if (!TryExtractUInt64(secondVal, out var wordToStore))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, 8, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    BinaryPrimitives.WriteUInt64LittleEndian(slice, wordToStore);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadU8:
                {
                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: false, byteOffset, 1, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var b = slice[0];
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateImmU8(b, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreU8:
                {
                    if (!TryExtractUInt64(secondVal, out var v))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, 1, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    slice[0] = unchecked((byte)v);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadU32:
                {
                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: false, byteOffset, 4, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var u32 = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateImmU32(u32, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreU32:
                {
                    if (!TryExtractUInt64(secondVal, out var v))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, 4, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    BinaryPrimitives.WriteUInt32LittleEndian(slice, unchecked((uint)v));
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadChunk:
                {
                    var loadLen = ChunkPool.ChunkSizeBytes;
                    if (secondVal.Kind != NodeKind.ImmSingleton && TryExtractUInt64(secondVal, out var reqLen) && reqLen > 0)
                    {
                        if (reqLen > ChunkPool.ChunkSizeBytes)
                        {
                            FreeSlot(valSlot);
                            FreeSlot(extSlot);
                            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                            return;
                        }

                        loadLen = (int)reqLen;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: false, byteOffset, loadLen, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var handle = _chunkPool.Allocate(slice);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var chunkNode = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                    _slots[chunkNode].PayloadLoRaw = (uint)handle;
                    _slots[chunkNode].PayloadHiRaw = (uint)loadLen;
                    EmitExtMemValueAndToken(chunkNode, outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreChunk:
                {
                    if (secondVal.Kind != NodeKind.Chunk || secondVal.SubOpOrLabelRaw != (ushort)ChunkOp.Const)
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var storeLen = (int)Math.Min(secondVal.PayloadHiRaw, ChunkPool.ChunkSizeBytes);
                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, storeLen, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _chunkPool.GetReadOnlySpan((int)secondVal.PayloadLoRaw)[..storeLen].CopyTo(slice);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.FillZero:
                {
                    if (!TryExtractUInt64(secondVal, out var fillLen) || fillLen > int.MaxValue)
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, (int)fillLen, out var slice, out var errCode))
                    {
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, errCode, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    slice.Clear();
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.CopyRange:
                {
                    uint srcBufId;
                    uint srcBufGen;
                    CapPermissions srcPerms;
                    int srcOffset;
                    int copyLen;

                    if (secondVal.Kind == NodeKind.Comb && secondVal.SubOpOrLabelRaw == 0
                        && secondVal.Aux0Raw.IsLocalNode && secondVal.Aux1Raw.IsLocalNode)
                    {
                        var srcDescSlot = secondVal.Aux0Raw.SlotIndex;
                        var lenSlot = secondVal.Aux1Raw.SlotIndex;
                        var okLen = TryExtractUInt64(_slots[lenSlot], out var rawCopyLen) && rawCopyLen <= int.MaxValue;
                        EraseOrFreeSlot(lenSlot, regionId);
                        FreeSlot(valSlot);
                        if (!okLen)
                        {
                            EraseOrFreeSlot(srcDescSlot, regionId);
                            FreeSlot(extSlot);
                            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                            return;
                        }

                        if (!TryExtractBufferDescriptor(srcDescSlot, out srcBufId, out srcBufGen, out srcPerms, out srcOffset, out var srcErr, regionId))
                        {
                            FreeSlot(extSlot);
                            var err = AllocateSlot(NodeKind.Err, srcErr, regionId);
                            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                            return;
                        }

                        copyLen = (int)rawCopyLen;
                    }
                    else if (TryExtractUInt64(secondVal, out var packed))
                    {
                        // Intra-buffer copy: packed = ((ulong)srcOffset << 32) | copyLen.
                        srcBufId = bufId;
                        srcBufGen = bufGen;
                        srcPerms = bufPerms;
                        var rawSrcOffset = packed >> 32;
                        var rawCopyLen = packed & 0xFFFF_FFFFUL;
                        FreeSlot(valSlot);
                        if (rawSrcOffset > int.MaxValue || rawCopyLen > int.MaxValue)
                        {
                            FreeSlot(extSlot);
                            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                            return;
                        }

                        srcOffset = (int)rawSrcOffset;
                        copyLen = (int)rawCopyLen;
                    }
                    else
                    {
                        EraseOrFreeSlot(valSlot, regionId);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(srcBufId, srcBufGen, srcPerms, requireWrite: false, srcOffset, copyLen, out var srcSlice, out var srcAccessErr))
                    {
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, srcAccessErr, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    if (!backend.TryAccessComputeBuffer(bufId, bufGen, bufPerms, requireWrite: true, byteOffset, copyLen, out var dstSlice, out var dstAccessErr))
                    {
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, dstAccessErr, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    srcSlice.CopyTo(dstSlice);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            default:
                EraseOrFreeSlot(valSlot, regionId);
                FreeSlot(extSlot);
                var defErr = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                LinkPorts(PortValue.FromSlot(defErr, PortSlot.Principal), outPort);
                return;
        }
    }

    private void EraseOrFreeSlot(int slotIdx, byte regionId)
    {
        var slot = _slots[slotIdx];
        var auxCount = GetDynamicAuxCount(slot);
        var aux0 = auxCount >= 1 ? slot.Aux0Raw : default;
        var aux1 = auxCount >= 2 ? slot.Aux1Raw : default;
        FreeSlot(slotIdx);
        if (auxCount >= 1)
        {
            AttachEra(aux0, regionId);
        }

        if (auxCount >= 2)
        {
            AttachEra(aux1, regionId);
        }
    }

    private bool TryExtractBufferDescriptor(
        int descSlotIdx,
        out uint bufferId,
        out uint generation,
        out CapPermissions permissions,
        out int byteOffset,
        out ushort errorCode,
        byte regionId)
    {
        bufferId = 0;
        generation = 0;
        permissions = CapPermissions.None;
        byteOffset = 0;
        errorCode = ErrCodes.ContractViolation;

        var desc = _slots[descSlotIdx];
        if (desc.Kind == NodeKind.Cap)
        {
            FreeSlot(descSlotIdx);
            if (!desc.IsCapabilityTagged)
            {
                return false;
            }

            (bufferId, generation) = NodeDescriptor.UnpackCap(desc.Payload64Raw);
            permissions = (CapPermissions)desc.SubOpOrLabelRaw;
            byteOffset = 0;
            errorCode = 0;
            return true;
        }

        if (desc.Kind == NodeKind.Comb && desc.SubOpOrLabelRaw == 0)
        {
            var capPort = desc.Aux0Raw;
            var offPort = desc.Aux1Raw;
            FreeSlot(descSlotIdx);
            if (!capPort.IsLocalNode || !offPort.IsLocalNode)
            {
                AttachEra(capPort, regionId);
                AttachEra(offPort, regionId);
                return false;
            }

            var capSlot = _slots[capPort.SlotIndex];
            var offSlot = _slots[offPort.SlotIndex];
            EraseOrFreeSlot(capPort.SlotIndex, regionId);
            EraseOrFreeSlot(offPort.SlotIndex, regionId);

            if (!TryExtractUInt64(offSlot, out var rawOff) || rawOff > int.MaxValue)
            {
                return false;
            }

            if (capSlot.Kind == NodeKind.Cap && capSlot.IsCapabilityTagged)
            {
                (bufferId, generation) = NodeDescriptor.UnpackCap(capSlot.Payload64Raw);
                permissions = (CapPermissions)capSlot.SubOpOrLabelRaw;
                byteOffset = (int)rawOff;
                errorCode = 0;
                return true;
            }

            return false;
        }

        // Only hardware-tagged CAP nodes (or CON(tagged CAP, offset)) are accepted for EXT_MEM.
        // Plain Chunk payloads must never be treated as buffer capabilities.
        EraseOrFreeSlot(descSlotIdx, regionId);
        return false;
    }

    private void EmitExtMemValueAndToken(int dataNode, PortValue outPort, byte regionId)
    {
        var pair = AllocateSlot(NodeKind.Comb, 0, regionId);
        var nextToken = AllocateImmSingleton(0, regionId);
        LinkPorts(PortValue.FromSlot(pair, PortSlot.Principal), outPort);
        LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux0), PortValue.FromSlot(dataNode, PortSlot.Principal));
        LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux1), PortValue.FromSlot(nextToken, PortSlot.Principal));
    }

    private void ExecuteLegacyExtMem(
        int extSlot,
        int addrSlotIdx,
        int valSlot,
        ExtMemOp memOp,
        PortValue outPort,
        byte regionId)
    {
        var addrVal = _slots[addrSlotIdx];
        var secondVal = _slots[valSlot];

        if (!TryExtractUInt64(addrVal, out var address))
        {
            FreeSlot(addrSlotIdx);
            FreeSlot(valSlot);
            FreeSlot(extSlot);
            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
            return;
        }

        switch (memOp)
        {
            case ExtMemOp.Load:
                {
                    var loaded = _memory.ExtLoadWord(address);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateNum64U64(loaded, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.Store:
                {
                    if (!TryExtractUInt64(secondVal, out var wordToStore))
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtStoreWord(address, wordToStore);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);

                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadChunk:
                {
                    var handle = _chunkPool.AllocateEmpty();
                    _memory.ExtLoadChunk(address, _chunkPool.GetSpan(handle));
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);

                    var chunkNode = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                    _slots[chunkNode].PayloadLoRaw = (uint)handle;
                    _slots[chunkNode].PayloadHiRaw = ChunkPool.ChunkSizeBytes;
                    EmitExtMemValueAndToken(chunkNode, outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreChunk:
                {
                    if (secondVal.Kind != NodeKind.Chunk || secondVal.SubOpOrLabelRaw != (ushort)ChunkOp.Const)
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtStoreChunk(address, _chunkPool.GetReadOnlySpan((int)secondVal.PayloadLoRaw));
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);

                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadU8:
                {
                    var b = _memory.ExtLoadByte(address);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateImmU8(b, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreU8:
                {
                    if (!TryExtractUInt64(secondVal, out var v))
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtStoreByte(address, unchecked((byte)v));
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.LoadU32:
                {
                    var u32 = _memory.ExtLoadUInt32(address);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    EmitExtMemValueAndToken(AllocateImmU32(u32, regionId), outPort, regionId);
                    return;
                }

            case ExtMemOp.StoreU32:
                {
                    if (!TryExtractUInt64(secondVal, out var v))
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtStoreUInt32(address, unchecked((uint)v));
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.FillZero:
                {
                    if (!TryExtractUInt64(secondVal, out var len) || len > 16 * 1024 * 1024)
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtFillZeroBytes(address, (int)len);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }

            case ExtMemOp.CopyRange:
                {
                    if (!TryExtractUInt64(secondVal, out var packed))
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    var srcAddr = packed >> 32;
                    var len = packed & 0xFFFF_FFFFUL;
                    if (len > 16 * 1024 * 1024)
                    {
                        FreeSlot(addrSlotIdx);
                        FreeSlot(valSlot);
                        FreeSlot(extSlot);
                        var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                        LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), outPort);
                        return;
                    }

                    _memory.ExtCopyByteRange(address, srcAddr, (int)len);
                    FreeSlot(addrSlotIdx);
                    FreeSlot(valSlot);
                    FreeSlot(extSlot);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(nextToken, PortSlot.Principal), outPort);
                    return;
                }
        }
    }

    private void ExecuteSend(int sendSlot, int valSlot, byte regionId)
    {
        ref var send = ref _slots[sendSlot];

        // Stage 1: SEND meets CAP on Principal! Enforce hardware CapTagBit + permissions + generation!
        if (!send.IsCurried)
        {
            var cap = _slots[valSlot];
            if (cap.Kind != NodeKind.Cap || !cap.IsCapabilityTagged)
            {
                // Hardware unforgeability check: forged/untagged CAP fails immediately!
                var msgPort = send.Aux0Raw;
                var replyPort = send.Aux1Raw;
                FreeSlot(sendSlot);
                FreeSlot(valSlot);
                AttachEra(msgPort, regionId);
                var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), replyPort);
                return;
            }

            var perms = (CapPermissions)cap.SubOpOrLabelRaw;
            if ((perms & CapPermissions.Send) == 0)
            {
                var msgPort = send.Aux0Raw;
                var replyPort = send.Aux1Raw;
                FreeSlot(sendSlot);
                FreeSlot(valSlot);
                AttachEra(msgPort, regionId);
                var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
                LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), replyPort);
                return;
            }

            var (targetActorId, generation) = NodeDescriptor.UnpackCap(cap.Payload64Raw);
            if (!_actors.IsCapabilityValid(targetActorId, generation))
            {
                // O(1) hardware generation/epoch revocation check!
                var msgPort = send.Aux0Raw;
                var replyPort = send.Aux1Raw;
                FreeSlot(sendSlot);
                FreeSlot(valSlot);
                AttachEra(msgPort, regionId);
                var err = AllocateSlot(NodeKind.Err, ErrCodes.Revoked, regionId);
                LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), replyPort);
                return;
            }

            // Capture validated tagged CAP in Aux0 and curry onto message payload.
            var payloadPort = send.Aux0Raw;
            send.FlagsRaw |= NodeSlot.CurriedBit;
            send.Aux0Raw = PortValue.FromSlot(valSlot, PortSlot.Principal);
            _slots[valSlot].PrincipalRaw = PortValue.Unwired;
            LinkPorts(PortValue.FromSlot(sendSlot, PortSlot.Principal), payloadPort);
            return;
        }

        // Stage 2: SEND has validated CAP in Aux0 and message payload in valSlot; Aux1 is reply Later[T] wire.
        _counters.ActorSends++;
        var capSlotIdx = send.Aux0Raw.SlotIndex;
        var replyWire = send.Aux1Raw;
        var capSlot = _slots[capSlotIdx];
        var (actorId, gen) = NodeDescriptor.UnpackCap(capSlot.Payload64Raw);
        var capPerms = (CapPermissions)capSlot.SubOpOrLabelRaw;

        ulong cmdOrTag = 0;
        ulong arg = 0;
        byte[]? payloadBytes = null;
        var structuredReply = false;
        var payloadSlot = _slots[valSlot];

        if (payloadSlot.Kind == NodeKind.Tag)
        {
            cmdOrTag = payloadSlot.PayloadHiRaw;
            if (payloadSlot.Aux0Raw.IsLocalNode)
            {
                var innerIdx = payloadSlot.Aux0Raw.SlotIndex;
                var inner = _slots[innerIdx];
                if (inner.Kind == NodeKind.Comb && inner.SubOpOrLabelRaw == 0)
                {
                    // Structured Tag(cmd, CON(arg, payload))
                    structuredReply = true;
                    ExtractArgAndPayloadFromPair(innerIdx, out arg, out payloadBytes, regionId);
                }
                else if (inner.Kind == NodeKind.Chunk && inner.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
                {
                    structuredReply = true;
                    payloadBytes = _chunkPool.GetReadOnlySpan((int)inner.PayloadLoRaw)[..(int)inner.PayloadHiRaw].ToArray();
                    FreeSlot(innerIdx);
                }
                else if (inner.Kind == NodeKind.Cap)
                {
                    structuredReply = true;
                    payloadBytes = SerializeCapSlotBytes(inner);
                    FreeSlot(innerIdx);
                }
                else if (TryExtractUInt64(inner, out var innerArg))
                {
                    arg = innerArg;
                    FreeSlot(innerIdx);
                }
                else
                {
                    AttachEra(payloadSlot.Aux0Raw, regionId);
                }
            }
            else
            {
                AttachEra(payloadSlot.Aux0Raw, regionId);
            }
        }
        else if (payloadSlot.Kind == NodeKind.Comb && payloadSlot.SubOpOrLabelRaw == 0)
        {
            // Structured 3-tuple: CON(CommandOrTag, CON(Argument, Payload))
            structuredReply = true;
            if (payloadSlot.Aux0Raw.IsLocalNode && TryExtractUInt64(_slots[payloadSlot.Aux0Raw.SlotIndex], out var cmdVal))
            {
                cmdOrTag = cmdVal;
                FreeSlot(payloadSlot.Aux0Raw.SlotIndex);
            }
            else
            {
                AttachEra(payloadSlot.Aux0Raw, regionId);
            }

            if (payloadSlot.Aux1Raw.IsLocalNode)
            {
                var secondIdx = payloadSlot.Aux1Raw.SlotIndex;
                var second = _slots[secondIdx];
                if (second.Kind == NodeKind.Comb && second.SubOpOrLabelRaw == 0)
                {
                    ExtractArgAndPayloadFromPair(secondIdx, out arg, out payloadBytes, regionId);
                }
                else if (TryExtractUInt64(second, out var directArg))
                {
                    arg = directArg;
                    FreeSlot(secondIdx);
                }
                else
                {
                    payloadBytes = ExtractPayloadBytesAndFree(secondIdx, regionId);
                }
            }
            else
            {
                AttachEra(payloadSlot.Aux1Raw, regionId);
            }
        }
        else if (payloadSlot.Kind == NodeKind.Chunk && payloadSlot.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
        {
            payloadBytes = _chunkPool.GetReadOnlySpan((int)payloadSlot.PayloadLoRaw)[..(int)payloadSlot.PayloadHiRaw].ToArray();
        }
        else if (TryExtractUInt64(payloadSlot, out var scalarArg))
        {
            arg = scalarArg;
        }

        FreeSlot(capSlotIdx);
        FreeSlot(valSlot);
        FreeSlot(sendSlot);

        // Create a local proxy stub for the reply Later[T] wire if wired.
        var hasReply = !replyWire.IsUnwired;
        ProxyAddress replyTarget = default;
        if (hasReply)
        {
            var replyStub = AllocateSlot(NodeKind.Proxy, TileId, regionId);
            LinkPorts(PortValue.FromSlot(replyStub, PortSlot.Aux0), replyWire);
            replyTarget = new ProxyAddress(TileId, (uint)replyStub, PortSlot.Aux0);
        }

        // Resolve target actor's current tile transparently through the forwarding table!
        var hintedTile = _actors.TryGetActor(actorId, out var entry) && entry is not null
            ? entry.HostTileId
            : TileId;
        var resolvedTile = _actors.ResolveActorTile(actorId, hintedTile, out _);

        _counters.CrossTileMessages++;
        GetOrCreateRegion(regionId).CrossTileTraffic++;

        if (_bspMode)
        {
            var frame = new OutboxFrame
            {
                Kind = InterconnectMessageKind.SendMsg,
                SourceTileId = TileId,
                TargetTileId = resolvedTile,
                LocalSeq = _outbox.NextLocalSeq(),
                TargetActorId = actorId,
                SenderActorId = TileId,
                CapabilityGeneration = gen,
                CapabilityPermissions = capPerms,
                CommandOrTag = cmdOrTag,
                Argument = arg,
                MessagePayloadBytes = payloadBytes,
                ReplyTarget = replyTarget,
                HasReplyTarget = hasReply,
                StructuredReply = structuredReply,
            };
            _outbox.Add(in frame);
            return;
        }

        var msg = new InterconnectMessage(
            InterconnectMessageKind.SendMsg,
            TileId,
            resolvedTile,
            _router.AllocateSequence())
        {
            TargetActorId = actorId,
            SenderActorId = TileId,
            CapabilityGeneration = gen,
            CapabilityPermissions = capPerms,
            CommandOrTag = cmdOrTag,
            Argument = arg,
            MessagePayloadBytes = payloadBytes,
            ReplyTarget = replyTarget,
            HasReplyTarget = hasReply,
            StructuredReply = structuredReply,
        };

        _router.Enqueue(msg);
    }

    private void ExtractArgAndPayloadFromPair(int pairSlotIdx, out ulong arg, out byte[]? payloadBytes, byte regionId)
    {
        var pair = _slots[pairSlotIdx];
        arg = 0;
        payloadBytes = null;

        if (pair.Aux0Raw.IsLocalNode && TryExtractUInt64(_slots[pair.Aux0Raw.SlotIndex], out var argVal))
        {
            arg = argVal;
            FreeSlot(pair.Aux0Raw.SlotIndex);
        }
        else
        {
            AttachEra(pair.Aux0Raw, regionId);
        }

        if (pair.Aux1Raw.IsLocalNode)
        {
            payloadBytes = ExtractPayloadBytesAndFree(pair.Aux1Raw.SlotIndex, regionId);
        }
        else
        {
            AttachEra(pair.Aux1Raw, regionId);
        }

        FreeSlot(pairSlotIdx);
    }

    private byte[]? ExtractPayloadBytesAndFree(int slotIdx, byte regionId)
    {
        var node = _slots[slotIdx];
        if (node.Kind == NodeKind.Chunk && node.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
        {
            var bytes = _chunkPool.GetReadOnlySpan((int)node.PayloadLoRaw)[..(int)node.PayloadHiRaw].ToArray();
            FreeSlot(slotIdx);
            return bytes;
        }

        if (node.Kind == NodeKind.Cap)
        {
            var bytes = SerializeCapSlotBytes(node);
            FreeSlot(slotIdx);
            return bytes;
        }

        if (node.Kind == NodeKind.Comb && node.SubOpOrLabelRaw == 0)
        {
            // Flatten right-nested CON chain of Chunk(Const) nodes (for payloads > 64 B).
            var chunks = new List<byte[]>();
            var totalLen = 0;
            var cur = slotIdx;
            while (cur >= 0)
            {
                var c = _slots[cur];
                if (c.Kind == NodeKind.Comb && c.SubOpOrLabelRaw == 0)
                {
                    var headPort = c.Aux0Raw;
                    var tailPort = c.Aux1Raw;
                    FreeSlot(cur);
                    if (headPort.IsLocalNode)
                    {
                        var headPart = ExtractPayloadBytesAndFree(headPort.SlotIndex, regionId);
                        if (headPart is { Length: > 0 })
                        {
                            chunks.Add(headPart);
                            totalLen += headPart.Length;
                        }
                    }
                    else
                    {
                        AttachEra(headPort, regionId);
                    }

                    cur = tailPort.IsLocalNode ? tailPort.SlotIndex : -1;
                    if (!tailPort.IsLocalNode)
                    {
                        AttachEra(tailPort, regionId);
                    }
                }
                else
                {
                    var tailPart = ExtractPayloadBytesAndFree(cur, regionId);
                    if (tailPart is { Length: > 0 })
                    {
                        chunks.Add(tailPart);
                        totalLen += tailPart.Length;
                    }

                    break;
                }
            }

            if (totalLen == 0)
            {
                return null;
            }

            var combined = new byte[totalLen];
            var off = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                chunks[i].CopyTo(combined, off);
                off += chunks[i].Length;
            }

            return combined;
        }

        if (node.Kind is NodeKind.Era or NodeKind.ImmSingleton)
        {
            FreeSlot(slotIdx);
            return null;
        }

        FreeSlot(slotIdx);
        return null;
    }

    private static byte[] SerializeCapSlotBytes(in NodeSlot capSlot)
    {
        var (targetId, generation) = NodeDescriptor.UnpackCap(capSlot.Payload64Raw);
        var bytes = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), targetId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), generation);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), capSlot.SubOpOrLabelRaw);
        bytes[10] = capSlot.IsCapabilityTagged ? NodeSlot.CapTagBit : (byte)0;
        return bytes;
    }

    private int EvalBinaryIntOp(IntOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (op is IntOp.SignExtend or IntOp.ZeroExtend or IntOp.Truncate)
        {
            return EvalIntConversionOp(op, a, b, regionId);
        }

        if (op is IntOp.AddWrap or IntOp.SubWrap or IntOp.MulWrap)
        {
            return EvalWrapIntOp(op, a, b, regionId);
        }

        var isUnsignedOp = op is IntOp.UAddChecked or IntOp.USubChecked or IntOp.UMulChecked
            or IntOp.UDivChecked or IntOp.URemChecked or IntOp.UAddSat or IntOp.USubSat or IntOp.UMulSat;
        var is64 = a.Kind == NodeKind.Num64 || b.Kind == NodeKind.Num64;

        if (isUnsignedOp)
        {
            if (!TryExtractUInt64(a, out var ua) || !TryExtractUInt64(b, out var ub))
            {
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            if (is64)
            {
                return EvalUInt64Op(op, ua, ub, regionId);
            }

            return EvalUInt32Op(op, (uint)ua, (uint)ub, a.Kind, regionId);
        }

        if (!TryExtractInt64(a, out var sa) || !TryExtractInt64(b, out var sb))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        if (is64)
        {
            return EvalInt64Op(op, sa, sb, regionId);
        }

        return EvalInt32Op(op, (int)sa, (int)sb, a.Kind, regionId);
    }

    private int EvalWrapIntOp(IntOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (!TryExtractUInt64(a, out var ua) || !TryExtractUInt64(b, out var ub))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var raw = op switch
        {
            IntOp.AddWrap => unchecked(ua + ub),
            IntOp.SubWrap => unchecked(ua - ub),
            IntOp.MulWrap => unchecked(ua * ub),
            _ => 0UL,
        };

        return a.Kind switch
        {
            NodeKind.ImmI8 => AllocateImmI8(unchecked((sbyte)raw), regionId),
            NodeKind.ImmI16 => AllocateImmI16(unchecked((short)raw), regionId),
            NodeKind.ImmI32 => AllocateImmI32(unchecked((int)raw), regionId),
            NodeKind.ImmU8 => AllocateImmU8(unchecked((byte)raw), regionId),
            NodeKind.ImmU16 => AllocateImmU16(unchecked((ushort)raw), regionId),
            NodeKind.ImmU32 => AllocateImmU32(unchecked((uint)raw), regionId),
            NodeKind.Num64 when (Num64SubKind)a.SubOpOrLabelRaw == Num64SubKind.I64 => AllocateNum64I64(unchecked((long)raw), regionId),
            NodeKind.Num64 when (Num64SubKind)a.SubOpOrLabelRaw == Num64SubKind.U64 => AllocateNum64U64(raw, regionId),
            _ => AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId),
        };
    }

    private int EvalInt32Op(IntOp op, int a, int b, NodeKind preferredKind, byte regionId)
    {
        var (minVal, maxVal) = preferredKind switch
        {
            NodeKind.ImmI8 => ((long)sbyte.MinValue, (long)sbyte.MaxValue),
            NodeKind.ImmI16 => ((long)short.MinValue, (long)short.MaxValue),
            _ => ((long)int.MinValue, (long)int.MaxValue),
        };

        long la = a;
        long lb = b;
        long result;

        switch (op)
        {
            case IntOp.AddChecked:
                result = la + lb;
                if (result < minVal || result > maxVal)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                break;

            case IntOp.SubChecked:
                result = la - lb;
                if (result < minVal || result > maxVal)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                break;

            case IntOp.MulChecked:
                result = la * lb;
                if (result < minVal || result > maxVal)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                break;

            case IntOp.DivChecked:
                if (lb == 0)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                }

                if (la == minVal && lb == -1)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                result = la / lb;
                break;

            case IntOp.RemChecked:
                if (lb == 0)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                }

                if (la == minVal && lb == -1)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                result = la % lb;
                break;

            case IntOp.AddWrap:
                result = unchecked(la + lb);
                break;

            case IntOp.SubWrap:
                result = unchecked(la - lb);
                break;

            case IntOp.MulWrap:
                result = unchecked(la * lb);
                break;

            case IntOp.AddSat:
                result = Math.Clamp(la + lb, minVal, maxVal);
                break;

            case IntOp.SubSat:
                result = Math.Clamp(la - lb, minVal, maxVal);
                break;

            case IntOp.MulSat:
                result = Math.Clamp(la * lb, minVal, maxVal);
                break;

            default:
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        return preferredKind switch
        {
            NodeKind.ImmI8 => AllocateImmI8(unchecked((sbyte)result), regionId),
            NodeKind.ImmI16 => AllocateImmI16(unchecked((short)result), regionId),
            _ => AllocateImmI32(unchecked((int)result), regionId),
        };
    }

    private int EvalInt64Op(IntOp op, long a, long b, byte regionId)
    {
        try
        {
            long result;
            switch (op)
            {
                case IntOp.AddChecked:
                    result = checked(a + b);
                    break;
                case IntOp.SubChecked:
                    result = checked(a - b);
                    break;
                case IntOp.MulChecked:
                    result = checked(a * b);
                    break;
                case IntOp.DivChecked:
                    if (b == 0)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                    }

                    if (a == long.MinValue && b == -1)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                    }

                    result = a / b;
                    break;
                case IntOp.RemChecked:
                    if (b == 0)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                    }

                    if (a == long.MinValue && b == -1)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                    }

                    result = a % b;
                    break;
                case IntOp.AddWrap:
                    result = unchecked(a + b);
                    break;
                case IntOp.SubWrap:
                    result = unchecked(a - b);
                    break;
                case IntOp.MulWrap:
                    result = unchecked(a * b);
                    break;
                case IntOp.AddSat:
                    {
                        var big = (Int128)a + b;
                        result = big > long.MaxValue ? long.MaxValue : big < long.MinValue ? long.MinValue : (long)big;
                        break;
                    }
                case IntOp.SubSat:
                    {
                        var big = (Int128)a - b;
                        result = big > long.MaxValue ? long.MaxValue : big < long.MinValue ? long.MinValue : (long)big;
                        break;
                    }
                case IntOp.MulSat:
                    {
                        var big = (Int128)a * b;
                        result = big > long.MaxValue ? long.MaxValue : big < long.MinValue ? long.MinValue : (long)big;
                        break;
                    }
                default:
                    return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            return AllocateNum64I64(result, regionId);
        }
        catch (OverflowException)
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
        }
    }

    private int EvalUInt32Op(IntOp op, uint a, uint b, NodeKind preferredKind, byte regionId)
    {
        var maxVal = preferredKind switch
        {
            NodeKind.ImmU8 => (ulong)byte.MaxValue,
            NodeKind.ImmU16 => (ulong)ushort.MaxValue,
            _ => (ulong)uint.MaxValue,
        };

        ulong ua = a;
        ulong ub = b;
        ulong result;

        switch (op)
        {
            case IntOp.UAddChecked:
                result = ua + ub;
                if (result > maxVal)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                break;

            case IntOp.USubChecked:
                if (ua < ub)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                result = ua - ub;
                break;

            case IntOp.UMulChecked:
                result = ua * ub;
                if (result > maxVal)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
                }

                break;

            case IntOp.UDivChecked:
                if (ub == 0)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                }

                result = ua / ub;
                break;

            case IntOp.URemChecked:
                if (ub == 0)
                {
                    return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                }

                result = ua % ub;
                break;

            case IntOp.UAddSat:
                result = Math.Min(ua + ub, maxVal);
                break;

            case IntOp.USubSat:
                result = ua >= ub ? ua - ub : 0UL;
                break;

            case IntOp.UMulSat:
                result = Math.Min(ua * ub, maxVal);
                break;

            default:
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        return preferredKind switch
        {
            NodeKind.ImmU8 => AllocateImmU8((byte)result, regionId),
            NodeKind.ImmU16 => AllocateImmU16((ushort)result, regionId),
            _ => AllocateImmU32((uint)result, regionId),
        };
    }

    private int EvalUInt64Op(IntOp op, ulong a, ulong b, byte regionId)
    {
        try
        {
            ulong result;
            switch (op)
            {
                case IntOp.UAddChecked:
                    result = checked(a + b);
                    break;
                case IntOp.USubChecked:
                    result = checked(a - b);
                    break;
                case IntOp.UMulChecked:
                    result = checked(a * b);
                    break;
                case IntOp.UDivChecked:
                    if (b == 0)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                    }

                    result = a / b;
                    break;
                case IntOp.URemChecked:
                    if (b == 0)
                    {
                        return AllocateSlot(NodeKind.Err, ErrCodes.DivByZero, regionId);
                    }

                    result = a % b;
                    break;
                case IntOp.UAddSat:
                    {
                        var big = (UInt128)a + b;
                        result = big > ulong.MaxValue ? ulong.MaxValue : (ulong)big;
                        break;
                    }
                case IntOp.USubSat:
                    result = a >= b ? a - b : 0UL;
                    break;
                case IntOp.UMulSat:
                    {
                        var big = (UInt128)a * b;
                        result = big > ulong.MaxValue ? ulong.MaxValue : (ulong)big;
                        break;
                    }
                default:
                    return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            return AllocateNum64U64(result, regionId);
        }
        catch (OverflowException)
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.Overflow, regionId);
        }
    }

    private int EvalIntConversionOp(IntOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (!TryExtractUInt64(b, out var rawTarget))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        ulong targetBits;
        bool? explicitSignedTarget;
        if (rawTarget is 8UL or 16UL or 32UL or 64UL)
        {
            targetBits = rawTarget;
            explicitSignedTarget = null;
        }
        else if ((rawTarget & ~0xFFUL) == 0 && (rawTarget & 0x80UL) != 0 && (rawTarget & 0x7FUL) is 8UL or 16UL or 32UL or 64UL)
        {
            targetBits = rawTarget & 0x7FUL;
            explicitSignedTarget = false;
        }
        else if ((rawTarget & ~0x1FFUL) == 0 && (rawTarget & 0x100UL) != 0 && (rawTarget & 0xFFUL) is 8UL or 16UL or 32UL or 64UL)
        {
            targetBits = rawTarget & 0xFFUL;
            explicitSignedTarget = true;
        }
        else
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        if (op == IntOp.SignExtend)
        {
            long signedVal;
            switch (a.Kind)
            {
                case NodeKind.ImmI8:
                case NodeKind.ImmU8:
                    signedVal = unchecked((sbyte)a.PayloadLoRaw);
                    break;
                case NodeKind.ImmI16:
                case NodeKind.ImmU16:
                    signedVal = unchecked((short)a.PayloadLoRaw);
                    break;
                case NodeKind.ImmI32:
                case NodeKind.ImmU32:
                    signedVal = unchecked((int)a.PayloadLoRaw);
                    break;
                case NodeKind.ImmBool:
                case NodeKind.ImmSingleton:
                    signedVal = a.PayloadLoRaw != 0 ? -1L : 0L;
                    break;
                case NodeKind.Num64 when (Num64SubKind)a.SubOpOrLabelRaw is Num64SubKind.I64 or Num64SubKind.U64:
                    signedVal = unchecked((long)a.Payload64Raw);
                    break;
                default:
                    return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            return EmitConvertedInteger(targetBits, explicitSignedTarget ?? true, unchecked((ulong)signedVal), regionId);
        }

        if (op == IntOp.ZeroExtend)
        {
            ulong unsignedVal;
            switch (a.Kind)
            {
                case NodeKind.ImmI8:
                case NodeKind.ImmU8:
                    unsignedVal = (byte)a.PayloadLoRaw;
                    break;
                case NodeKind.ImmI16:
                case NodeKind.ImmU16:
                    unsignedVal = (ushort)a.PayloadLoRaw;
                    break;
                case NodeKind.ImmI32:
                case NodeKind.ImmU32:
                    unsignedVal = a.PayloadLoRaw;
                    break;
                case NodeKind.ImmBool:
                case NodeKind.ImmSingleton:
                    unsignedVal = a.PayloadLoRaw != 0 ? 1UL : 0UL;
                    break;
                case NodeKind.Num64 when (Num64SubKind)a.SubOpOrLabelRaw is Num64SubKind.I64 or Num64SubKind.U64:
                    unsignedVal = a.Payload64Raw;
                    break;
                default:
                    return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            return EmitConvertedInteger(targetBits, explicitSignedTarget ?? false, unsignedVal, regionId);
        }

        // IntOp.Truncate
        if (!TryExtractUInt64(a, out var rawBits))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var isSignedSource = a.Kind is NodeKind.ImmI8 or NodeKind.ImmI16 or NodeKind.ImmI32
            || (a.Kind == NodeKind.Num64 && (Num64SubKind)a.SubOpOrLabelRaw == Num64SubKind.I64);
        return EmitConvertedInteger(targetBits, explicitSignedTarget ?? isSignedSource, rawBits, regionId);
    }

    private int EmitConvertedInteger(ulong targetBits, bool isSigned, ulong rawBits, byte regionId)
    {
        if (isSigned)
        {
            return targetBits switch
            {
                8 => AllocateImmI8(unchecked((sbyte)rawBits), regionId),
                16 => AllocateImmI16(unchecked((short)rawBits), regionId),
                32 => AllocateImmI32(unchecked((int)rawBits), regionId),
                64 => AllocateNum64I64(unchecked((long)rawBits), regionId),
                _ => AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId),
            };
        }

        return targetBits switch
        {
            8 => AllocateImmU8(unchecked((byte)rawBits), regionId),
            16 => AllocateImmU16(unchecked((ushort)rawBits), regionId),
            32 => AllocateImmU32(unchecked((uint)rawBits), regionId),
            64 => AllocateNum64U64(rawBits, regionId),
            _ => AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId),
        };
    }

    private int EvalUnaryBitOp(BitOp op, in NodeSlot val, byte regionId)
    {
        if (!TryExtractUInt64(val, out var u))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        switch (op)
        {
            case BitOp.Clz:
                return AllocateImmU32(
                    val.Kind switch
                    {
                        NodeKind.ImmI8 or NodeKind.ImmU8 => unchecked((byte)u) == 0 ? 8u : (uint)(BitOperations.LeadingZeroCount((uint)unchecked((byte)u)) - 24),
                        NodeKind.ImmI16 or NodeKind.ImmU16 => unchecked((ushort)u) == 0 ? 16u : (uint)(BitOperations.LeadingZeroCount((uint)unchecked((ushort)u)) - 16),
                        NodeKind.Num64 => (uint)BitOperations.LeadingZeroCount(u),
                        _ => (uint)BitOperations.LeadingZeroCount(unchecked((uint)u)),
                    },
                    regionId);

            case BitOp.Ctz:
                return AllocateImmU32(
                    val.Kind switch
                    {
                        NodeKind.ImmI8 or NodeKind.ImmU8 => unchecked((byte)u) == 0 ? 8u : (uint)BitOperations.TrailingZeroCount((uint)unchecked((byte)u)),
                        NodeKind.ImmI16 or NodeKind.ImmU16 => unchecked((ushort)u) == 0 ? 16u : (uint)BitOperations.TrailingZeroCount((uint)unchecked((ushort)u)),
                        NodeKind.Num64 => (uint)BitOperations.TrailingZeroCount(u),
                        _ => (uint)BitOperations.TrailingZeroCount(unchecked((uint)u)),
                    },
                    regionId);

            case BitOp.Popcnt:
                return AllocateImmU32(
                    val.Kind switch
                    {
                        NodeKind.ImmI8 or NodeKind.ImmU8 => (uint)BitOperations.PopCount((uint)unchecked((byte)u)),
                        NodeKind.ImmI16 or NodeKind.ImmU16 => (uint)BitOperations.PopCount((uint)unchecked((ushort)u)),
                        NodeKind.Num64 => (uint)BitOperations.PopCount(u),
                        _ => (uint)BitOperations.PopCount(unchecked((uint)u)),
                    },
                    regionId);

            case BitOp.Not:
                return val.Kind switch
                {
                    NodeKind.Num64 when (Num64SubKind)val.SubOpOrLabelRaw == Num64SubKind.I64 => AllocateNum64I64(~unchecked((long)u), regionId),
                    NodeKind.Num64 => AllocateNum64U64(~u, regionId),
                    NodeKind.ImmI8 => AllocateImmI8(unchecked((sbyte)~u), regionId),
                    NodeKind.ImmI16 => AllocateImmI16(unchecked((short)~u), regionId),
                    NodeKind.ImmI32 => AllocateImmI32(~unchecked((int)u), regionId),
                    NodeKind.ImmU8 => AllocateImmU8(unchecked((byte)~u), regionId),
                    NodeKind.ImmU16 => AllocateImmU16(unchecked((ushort)~u), regionId),
                    NodeKind.ImmBool => AllocateImmBool(u == 0, regionId),
                    _ => AllocateImmU32(~unchecked((uint)u), regionId),
                };

            case BitOp.Bswap:
                return val.Kind switch
                {
                    NodeKind.Num64 when (Num64SubKind)val.SubOpOrLabelRaw == Num64SubKind.I64 => AllocateNum64I64(BinaryPrimitives.ReverseEndianness(unchecked((long)u)), regionId),
                    NodeKind.Num64 => AllocateNum64U64(BinaryPrimitives.ReverseEndianness(u), regionId),
                    NodeKind.ImmI16 => AllocateImmI16(BinaryPrimitives.ReverseEndianness(unchecked((short)u)), regionId),
                    NodeKind.ImmU16 => AllocateImmU16(BinaryPrimitives.ReverseEndianness(unchecked((ushort)u)), regionId),
                    NodeKind.ImmI8 => AllocateImmI8(unchecked((sbyte)u), regionId),
                    NodeKind.ImmU8 => AllocateImmU8(unchecked((byte)u), regionId),
                    NodeKind.ImmI32 => AllocateImmI32(BinaryPrimitives.ReverseEndianness(unchecked((int)u)), regionId),
                    _ => AllocateImmU32(BinaryPrimitives.ReverseEndianness(unchecked((uint)u)), regionId),
                };

            default:
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }
    }

    private int EvalBinaryBitOp(BitOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        // Hardware CAP_ATTENUATE: OP_BIT.AND on a hardware-tagged CAP monotonically narrows its permissions.
        if (op == BitOp.And && a.Kind == NodeKind.Cap)
        {
            if (!a.IsCapabilityTagged || !TryExtractUInt64(b, out var permMask))
            {
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            var currentPerms = (CapPermissions)a.SubOpOrLabelRaw;
            if ((currentPerms & CapPermissions.Attenuate) == 0)
            {
                return AllocateSlot(NodeKind.Err, ErrCodes.Revoked, regionId);
            }

            var narrowed = currentPerms & (CapPermissions)(permMask & 0x3Fu);
            var capSlot = AllocateSlot(NodeKind.Cap, (ushort)narrowed, regionId, capTag: true);
            _slots[capSlot].Payload64Raw = a.Payload64Raw;
            return capSlot;
        }

        if (!TryExtractUInt64(a, out var ua) || !TryExtractUInt64(b, out var ub))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        // Width and return NodeKind always follow operand a (never promoted to 64-bit by b).
        switch (a.Kind)
        {
            case NodeKind.ImmI8:
            case NodeKind.ImmU8:
                {
                    var a8 = unchecked((byte)ua);
                    var b8 = unchecked((byte)ub);
                    var k = (int)(ub & 7);
                    var r8 = op switch
                    {
                        BitOp.And => (byte)(a8 & b8),
                        BitOp.Or => (byte)(a8 | b8),
                        BitOp.Xor => (byte)(a8 ^ b8),
                        BitOp.Shl => (byte)(a8 << k),
                        BitOp.Shr => (byte)(a8 >> k),
                        BitOp.Sar => unchecked((byte)((sbyte)a8 >> k)),
                        BitOp.Rotl => (byte)(k == 0 ? a8 : ((a8 << k) | (a8 >> (8 - k)))),
                        BitOp.Rotr => (byte)(k == 0 ? a8 : ((a8 >> k) | (a8 << (8 - k)))),
                        _ => (byte)0,
                    };
                    return a.Kind == NodeKind.ImmI8
                        ? AllocateImmI8(unchecked((sbyte)r8), regionId)
                        : AllocateImmU8(r8, regionId);
                }

            case NodeKind.ImmI16:
            case NodeKind.ImmU16:
                {
                    var a16 = unchecked((ushort)ua);
                    var b16 = unchecked((ushort)ub);
                    var k = (int)(ub & 15);
                    var r16 = op switch
                    {
                        BitOp.And => (ushort)(a16 & b16),
                        BitOp.Or => (ushort)(a16 | b16),
                        BitOp.Xor => (ushort)(a16 ^ b16),
                        BitOp.Shl => (ushort)(a16 << k),
                        BitOp.Shr => (ushort)(a16 >> k),
                        BitOp.Sar => unchecked((ushort)((short)a16 >> k)),
                        BitOp.Rotl => (ushort)(k == 0 ? a16 : ((a16 << k) | (a16 >> (16 - k)))),
                        BitOp.Rotr => (ushort)(k == 0 ? a16 : ((a16 >> k) | (a16 << (16 - k)))),
                        _ => (ushort)0,
                    };
                    return a.Kind == NodeKind.ImmI16
                        ? AllocateImmI16(unchecked((short)r16), regionId)
                        : AllocateImmU16(r16, regionId);
                }

            case NodeKind.Num64:
                {
                    var k = (int)(ub & 63);
                    var res = op switch
                    {
                        BitOp.And => ua & ub,
                        BitOp.Or => ua | ub,
                        BitOp.Xor => ua ^ ub,
                        BitOp.Shl => ua << k,
                        BitOp.Shr => ua >> k,
                        BitOp.Sar => unchecked((ulong)((long)ua >> k)),
                        BitOp.Rotl => BitOperations.RotateLeft(ua, k),
                        BitOp.Rotr => BitOperations.RotateRight(ua, k),
                        _ => 0UL,
                    };
                    return (Num64SubKind)a.SubOpOrLabelRaw == Num64SubKind.I64
                        ? AllocateNum64I64(unchecked((long)res), regionId)
                        : AllocateNum64U64(res, regionId);
                }

            default:
                {
                    var a32 = unchecked((uint)ua);
                    var b32 = unchecked((uint)ub);
                    var k = (int)(ub & 31);
                    var res32 = op switch
                    {
                        BitOp.And => a32 & b32,
                        BitOp.Or => a32 | b32,
                        BitOp.Xor => a32 ^ b32,
                        BitOp.Shl => a32 << k,
                        BitOp.Shr => a32 >> k,
                        BitOp.Sar => unchecked((uint)((int)a32 >> k)),
                        BitOp.Rotl => BitOperations.RotateLeft(a32, k),
                        BitOp.Rotr => BitOperations.RotateRight(a32, k),
                        _ => 0u,
                    };
                    if (a.Kind == NodeKind.ImmBool && b.Kind == NodeKind.ImmBool && op is BitOp.And or BitOp.Or or BitOp.Xor)
                    {
                        return AllocateImmBool(res32 != 0, regionId);
                    }

                    return a.Kind == NodeKind.ImmI32
                        ? AllocateImmI32(unchecked((int)res32), regionId)
                        : AllocateImmU32(res32, regionId);
                }
        }
    }

    private int EvalBinaryCmpOp(CmpOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (op is CmpOp.EqFloat or CmpOp.NeFloat or CmpOp.LtFloat or CmpOp.LeFloat or CmpOp.GtFloat or CmpOp.GeFloat)
        {
            if (!TryExtractDouble(a, out var fa) || !TryExtractDouble(b, out var fb))
            {
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            var cmp = op switch
            {
                CmpOp.EqFloat => fa == fb,
                CmpOp.NeFloat => fa != fb,
                CmpOp.LtFloat => fa < fb,
                CmpOp.LeFloat => fa <= fb,
                CmpOp.GtFloat => fa > fb,
                CmpOp.GeFloat => fa >= fb,
                _ => false,
            };
            return AllocateImmBool(cmp, regionId);
        }

        if (op is CmpOp.LtUnsigned or CmpOp.LeUnsigned or CmpOp.GtUnsigned or CmpOp.GeUnsigned)
        {
            if (!TryExtractUInt64(a, out var ua) || !TryExtractUInt64(b, out var ub))
            {
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            }

            var cmp = op switch
            {
                CmpOp.LtUnsigned => ua < ub,
                CmpOp.LeUnsigned => ua <= ub,
                CmpOp.GtUnsigned => ua > ub,
                CmpOp.GeUnsigned => ua >= ub,
                _ => false,
            };
            return AllocateImmBool(cmp, regionId);
        }

        if (!TryExtractInt64(a, out var sa) || !TryExtractInt64(b, out var sb))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var result = op switch
        {
            CmpOp.Eq => sa == sb,
            CmpOp.Ne => sa != sb,
            CmpOp.LtSigned => sa < sb,
            CmpOp.LeSigned => sa <= sb,
            CmpOp.GtSigned => sa > sb,
            CmpOp.GeSigned => sa >= sb,
            _ => false,
        };
        return AllocateImmBool(result, regionId);
    }

    private int EvalUnaryFltOp(FltOp op, in NodeSlot val, byte regionId)
    {
        switch (op)
        {
            case FltOp.Sqrt:
                if (val.Kind == NodeKind.ImmF32)
                {
                    var f = BitConverter.UInt32BitsToSingle(val.PayloadLoRaw);
                    return AllocateImmF32(MathF.Sqrt(f), regionId);
                }

                if (TryExtractDouble(val, out var d))
                {
                    return AllocateNum64F64(Math.Sqrt(d), regionId);
                }

                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.FromInt:
                return TryExtractInt64(val, out var si)
                    ? AllocateNum64F64(si, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.ToInt:
                return TryExtractDouble(val, out var td)
                    ? AllocateNum64I64(SaturateDoubleToInt64(td), regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.FromUInt:
                return TryExtractUInt64(val, out var ui)
                    ? AllocateNum64F64(ui, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.ToUInt:
                return TryExtractDouble(val, out var ud)
                    ? AllocateNum64U64(SaturateDoubleToUInt64(ud), regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.F32ToF64:
                return TryExtractDouble(val, out var f2d)
                    ? AllocateNum64F64(f2d, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.F64ToF32:
                return TryExtractDouble(val, out var d2f)
                    ? AllocateImmF32((float)d2f, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.Abs:
                if (val.Kind == NodeKind.ImmF32)
                {
                    return AllocateImmF32(MathF.Abs(BitConverter.UInt32BitsToSingle(val.PayloadLoRaw)), regionId);
                }

                return TryExtractDouble(val, out var absD)
                    ? AllocateNum64F64(Math.Abs(absD), regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.Floor:
                if (val.Kind == NodeKind.ImmF32)
                {
                    return AllocateImmF32(MathF.Floor(BitConverter.UInt32BitsToSingle(val.PayloadLoRaw)), regionId);
                }

                return TryExtractDouble(val, out var flrD)
                    ? AllocateNum64F64(Math.Floor(flrD), regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.Ceil:
                if (val.Kind == NodeKind.ImmF32)
                {
                    return AllocateImmF32(MathF.Ceiling(BitConverter.UInt32BitsToSingle(val.PayloadLoRaw)), regionId);
                }

                return TryExtractDouble(val, out var ceilD)
                    ? AllocateNum64F64(Math.Ceiling(ceilD), regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            default:
                return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }
    }

    private int EvalBinaryFltOp(FltOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (!TryExtractDouble(a, out var fa) || !TryExtractDouble(b, out var fb))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var isF32 = a.Kind == NodeKind.ImmF32 && b.Kind == NodeKind.ImmF32;
        if (isF32)
        {
            var a32 = (float)fa;
            var b32 = (float)fb;
            var r32 = op switch
            {
                FltOp.Add => a32 + b32,
                FltOp.Sub => a32 - b32,
                FltOp.Mul => a32 * b32,
                FltOp.Div => a32 / b32,
                FltOp.Fma => MathF.FusedMultiplyAdd(a32, b32, 0.0f),
                FltOp.Min => MathF.Min(a32, b32),
                FltOp.Max => MathF.Max(a32, b32),
                _ => float.NaN,
            };
            return AllocateImmF32(r32, regionId);
        }

        var r64 = op switch
        {
            FltOp.Add => fa + fb,
            FltOp.Sub => fa - fb,
            FltOp.Mul => fa * fb,
            FltOp.Div => fa / fb,
            FltOp.Fma => Math.FusedMultiplyAdd(fa, fb, 0.0),
            FltOp.Min => Math.Min(fa, fb),
            FltOp.Max => Math.Max(fa, fb),
            _ => double.NaN,
        };
        return AllocateNum64F64(r64, regionId);
    }

    private static long SaturateDoubleToInt64(double value)
    {
        if (double.IsNaN(value))
        {
            return 0L;
        }

        if (value <= -9223372036854775808.0)
        {
            return long.MinValue;
        }

        if (value >= 9223372036854775808.0)
        {
            return long.MaxValue;
        }

        return (long)value;
    }

    private static ulong SaturateDoubleToUInt64(double value)
    {
        if (double.IsNaN(value) || value <= 0.0)
        {
            return 0UL;
        }

        if (value >= 18446744073709551616.0)
        {
            return ulong.MaxValue;
        }

        return (ulong)value;
    }

    private static bool IsUnaryDataOp(NodeKind kind, ushort subOp) =>
        (kind == NodeKind.OpBit && (BitOp)subOp is BitOp.Clz or BitOp.Popcnt or BitOp.Not or BitOp.Ctz or BitOp.Bswap)
        || (kind == NodeKind.OpFlt && (FltOp)subOp is FltOp.Sqrt or FltOp.FromInt or FltOp.ToInt or FltOp.FromUInt or FltOp.ToUInt or FltOp.F32ToF64 or FltOp.F64ToF32 or FltOp.Abs or FltOp.Floor or FltOp.Ceil);

    private static bool TryExtractInt64(in NodeSlot slot, out long value)
    {
        switch (slot.Kind)
        {
            case NodeKind.ImmI8:
                value = unchecked((sbyte)slot.PayloadLoRaw);
                return true;
            case NodeKind.ImmI16:
                value = unchecked((short)slot.PayloadLoRaw);
                return true;
            case NodeKind.ImmI32:
                value = unchecked((int)slot.PayloadLoRaw);
                return true;
            case NodeKind.ImmU8:
                value = (byte)slot.PayloadLoRaw;
                return true;
            case NodeKind.ImmU16:
                value = (ushort)slot.PayloadLoRaw;
                return true;
            case NodeKind.ImmU32:
                value = slot.PayloadLoRaw;
                return true;
            case NodeKind.ImmBool:
            case NodeKind.ImmSingleton:
                value = slot.PayloadLoRaw;
                return true;
            case NodeKind.Num64 when (Num64SubKind)slot.SubOpOrLabelRaw is Num64SubKind.I64 or Num64SubKind.U64:
                value = unchecked((long)slot.Payload64Raw);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryExtractUInt64(in NodeSlot slot, out ulong value)
    {
        switch (slot.Kind)
        {
            case NodeKind.ImmI8:
            case NodeKind.ImmI16:
            case NodeKind.ImmI32:
            case NodeKind.ImmU8:
            case NodeKind.ImmU16:
            case NodeKind.ImmU32:
            case NodeKind.ImmBool:
            case NodeKind.ImmSingleton:
                value = slot.PayloadLoRaw;
                return true;
            case NodeKind.Num64 when (Num64SubKind)slot.SubOpOrLabelRaw is Num64SubKind.I64 or Num64SubKind.U64:
                value = slot.Payload64Raw;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryExtractDouble(in NodeSlot slot, out double value)
    {
        switch (slot.Kind)
        {
            case NodeKind.ImmF32:
                value = BitConverter.UInt32BitsToSingle(slot.PayloadLoRaw);
                return true;
            case NodeKind.Num64 when (Num64SubKind)slot.SubOpOrLabelRaw == Num64SubKind.F64:
                value = BitConverter.UInt64BitsToDouble(slot.Payload64Raw);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private int AllocateImmI8(sbyte v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmI8, 0, regionId);
        _slots[s].PayloadLoRaw = unchecked((byte)v);
        return s;
    }

    private int AllocateImmI16(short v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmI16, 0, regionId);
        _slots[s].PayloadLoRaw = unchecked((ushort)v);
        return s;
    }

    private int AllocateImmI32(int v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmI32, 0, regionId);
        _slots[s].PayloadLoRaw = unchecked((uint)v);
        return s;
    }

    private int AllocateImmU8(byte v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmU8, 0, regionId);
        _slots[s].PayloadLoRaw = v;
        return s;
    }

    private int AllocateImmU16(ushort v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmU16, 0, regionId);
        _slots[s].PayloadLoRaw = v;
        return s;
    }

    private int AllocateImmU32(uint v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmU32, 0, regionId);
        _slots[s].PayloadLoRaw = v;
        return s;
    }

    private int AllocateImmF32(float v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmF32, 0, regionId);
        _slots[s].PayloadLoRaw = BitConverter.SingleToUInt32Bits(v);
        return s;
    }

    private int AllocateImmBool(bool v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmBool, 0, regionId);
        _slots[s].PayloadLoRaw = v ? 1u : 0u;
        return s;
    }

    private int AllocateImmSingleton(uint tagId, byte regionId)
    {
        var s = AllocateSlot(NodeKind.ImmSingleton, 0, regionId);
        _slots[s].PayloadLoRaw = tagId;
        return s;
    }

    private int AllocateNum64I64(long v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.Num64, (ushort)Num64SubKind.I64, regionId);
        _slots[s].Payload64Raw = unchecked((ulong)v);
        return s;
    }

    private int AllocateNum64U64(ulong v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.Num64, (ushort)Num64SubKind.U64, regionId);
        _slots[s].Payload64Raw = v;
        return s;
    }

    private int AllocateNum64F64(double v, byte regionId)
    {
        var s = AllocateSlot(NodeKind.Num64, (ushort)Num64SubKind.F64, regionId);
        _slots[s].Payload64Raw = BitConverter.DoubleToUInt64Bits(v);
        return s;
    }
}
