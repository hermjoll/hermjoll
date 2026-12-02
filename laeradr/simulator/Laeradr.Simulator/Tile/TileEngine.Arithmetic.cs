using System.Numerics;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;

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

                    var pair = AllocateSlot(NodeKind.Comb, 0, regionId);
                    var dataNode = AllocateNum64U64(loaded, regionId);
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Principal), outPort);
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux0), PortValue.FromSlot(dataNode, PortSlot.Principal));
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux1), PortValue.FromSlot(nextToken, PortSlot.Principal));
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

                    var pair = AllocateSlot(NodeKind.Comb, 0, regionId);
                    var chunkNode = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
                    _slots[chunkNode].PayloadLoRaw = (uint)handle;
                    _slots[chunkNode].PayloadHiRaw = ChunkPool.ChunkSizeBytes;
                    var nextToken = AllocateImmSingleton(0, regionId);
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Principal), outPort);
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux0), PortValue.FromSlot(chunkNode, PortSlot.Principal));
                    LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux1), PortValue.FromSlot(nextToken, PortSlot.Principal));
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
        var payloadSlot = _slots[valSlot];

        if (payloadSlot.Kind == NodeKind.Tag)
        {
            cmdOrTag = payloadSlot.PayloadHiRaw;
            if (payloadSlot.Aux0Raw.IsLocalNode && TryExtractUInt64(_slots[payloadSlot.Aux0Raw.SlotIndex], out var innerArg))
            {
                arg = innerArg;
                FreeSlot(payloadSlot.Aux0Raw.SlotIndex);
            }
            else
            {
                AttachEra(payloadSlot.Aux0Raw, regionId);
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
        };

        _counters.CrossTileMessages++;
        GetOrCreateRegion(regionId).CrossTileTraffic++;
        _router.Enqueue(msg);
    }

    private int EvalBinaryIntOp(IntOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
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

    private int EvalUnaryBitOp(BitOp op, in NodeSlot val, byte regionId)
    {
        if (!TryExtractUInt64(val, out var u))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var is64 = val.Kind == NodeKind.Num64;
        var res = op switch
        {
            BitOp.Clz => is64 ? (uint)BitOperations.LeadingZeroCount(u) : (uint)BitOperations.LeadingZeroCount((uint)u),
            BitOp.Popcnt => is64 ? (uint)BitOperations.PopCount(u) : (uint)BitOperations.PopCount((uint)u),
            _ => 0u,
        };

        return AllocateImmU32(res, regionId);
    }

    private int EvalBinaryBitOp(BitOp op, in NodeSlot a, in NodeSlot b, byte regionId)
    {
        if (!TryExtractUInt64(a, out var ua) || !TryExtractUInt64(b, out var ub))
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var is64 = a.Kind == NodeKind.Num64 || b.Kind == NodeKind.Num64;
        if (is64)
        {
            var res = op switch
            {
                BitOp.And => ua & ub,
                BitOp.Or => ua | ub,
                BitOp.Xor => ua ^ ub,
                BitOp.Shl => ua << (int)(ub & 63),
                BitOp.Shr => ua >> (int)(ub & 63),
                BitOp.Sar => unchecked((ulong)((long)ua >> (int)(ub & 63))),
                _ => 0UL,
            };
            return AllocateNum64U64(res, regionId);
        }

        var a32 = (uint)ua;
        var b32 = (uint)ub;
        var res32 = op switch
        {
            BitOp.And => a32 & b32,
            BitOp.Or => a32 | b32,
            BitOp.Xor => a32 ^ b32,
            BitOp.Shl => a32 << (int)(b32 & 31),
            BitOp.Shr => a32 >> (int)(b32 & 31),
            BitOp.Sar => unchecked((uint)((int)a32 >> (int)(b32 & 31))),
            _ => 0u,
        };
        if (a.Kind == NodeKind.ImmBool && b.Kind == NodeKind.ImmBool && op is BitOp.And or BitOp.Or or BitOp.Xor)
        {
            return AllocateImmBool(res32 != 0, regionId);
        }

        return AllocateImmU32(res32, regionId);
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
                    ? AllocateNum64I64((long)td, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.FromUInt:
                return TryExtractUInt64(val, out var ui)
                    ? AllocateNum64F64(ui, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.ToUInt:
                return TryExtractDouble(val, out var ud)
                    ? AllocateNum64U64((ulong)ud, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.F32ToF64:
                return TryExtractDouble(val, out var f2d)
                    ? AllocateNum64F64(f2d, regionId)
                    : AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);

            case FltOp.F64ToF32:
                return TryExtractDouble(val, out var d2f)
                    ? AllocateImmF32((float)d2f, regionId)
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
            _ => double.NaN,
        };
        return AllocateNum64F64(r64, regionId);
    }

    private static bool IsUnaryDataOp(NodeKind kind, ushort subOp) =>
        (kind == NodeKind.OpBit && (BitOp)subOp is BitOp.Clz or BitOp.Popcnt)
        || (kind == NodeKind.OpFlt && (FltOp)subOp is FltOp.Sqrt or FltOp.FromInt or FltOp.ToInt or FltOp.FromUInt or FltOp.ToUInt or FltOp.F32ToF64 or FltOp.F64ToF32);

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
