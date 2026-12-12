using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.NetPersist.Tests;

/// <summary>
/// Thin silicon-loading helper for executing compiled native Verdandi <c>.lbc</c> templates
/// on <see cref="ChipSimulator"/> with live hardware-tagged <see cref="DeviceCap"/> and <see cref="BufferCap"/> arguments.
/// Contains ZERO OS, persistence, or networking logic.
/// </summary>
internal static class NativeChipHarness
{
    public static uint FindTemplate(LaeradrContainer container, string name)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, name, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"Template '{name}' not found in container.");
    }

    public static uint FindStructTagId(LaeradrContainer container, string methodTemplateName)
    {
        var idx = FindTemplate(container, methodTemplateName);
        var tpl = container.Templates[(int)idx];
        foreach (var node in tpl.Nodes)
        {
            if (node.Kind == NodeKind.Tag)
            {
                return (uint)node.Payload;
            }
        }

        throw new InvalidOperationException($"Struct TAG node not found in template '{methodTemplateName}'.");
    }

    public static int PackTuple(TileEngine tile, ReadOnlySpan<int> slots)
    {
        var current = slots[^1];
        for (var i = slots.Length - 2; i >= 0; i--)
        {
            var con = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux0), PortValue.FromSlot(slots[i], PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = con;
        }

        return current;
    }

    public static int WrapTaggedStruct(TileEngine tile, uint tagId, ReadOnlySpan<int> fieldSlots)
    {
        var payload = PackTuple(tile, fieldSlots);
        var tag = tile.AllocateTagNode(tagId);
        tile.LinkPorts(PortValue.FromSlot(tag, PortSlot.Aux0), PortValue.FromSlot(payload, PortSlot.Principal));
        return tag;
    }

    public static int BuildDeviceCapArg(
        ChipSimulator sim,
        uint deviceCapTag,
        uint actorId,
        ushort deviceKind,
        CapPermissions perms,
        ushort tileId = 0)
    {
        var tile = sim.GetTile(tileId);
        var rawCap = sim.CreateBootCapability(tileId, actorId, perms);
        return WrapTaggedStruct(tile, deviceCapTag, [rawCap, tile.AllocateImmU32Node(deviceKind)]);
    }

    public static int BuildBufferCapArg(
        ChipSimulator sim,
        uint bufferCapTag,
        BufferCap cap,
        CapPermissions? overridePerms = null,
        ushort tileId = 0)
    {
        var tile = sim.GetTile(tileId);
        var rawCap = sim.CreateBufferCapability(tileId, cap.BufferId, cap.Generation, overridePerms ?? cap.Permissions);
        return WrapTaggedStruct(tile, bufferCapTag, [rawCap, tile.AllocateImmU32Node((uint)cap.ByteLength)]);
    }

    public static SimValue RunTemplateOnTile0(
        ChipSimulator sim,
        uint templateIdx,
        ReadOnlySpan<int> argSlots,
        long maxSteps = 2_000_000,
        int epochBatchSize = 64)
    {
        var tile0 = sim.GetTile(0);
        if (argSlots.Length == 0)
        {
            var dummy = tile0.AllocateImmU32Node(0u);
            tile0.LoadTemplateWithRoots(templateIdx, [PortValue.FromSlot(dummy, PortSlot.Principal), PortValue.FromRoot(0)]);
        }
        else
        {
            var args = argSlots.Length == 1 ? argSlots[0] : PackTuple(tile0, argSlots);
            tile0.LoadTemplateWithRoots(templateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);
        }

        var res = sim.RunParallel(maxSteps: maxSteps, epochBatchSize: epochBatchSize);
        if (!res.ReachedNormalForm)
        {
            throw new InvalidOperationException($"Template #{templateIdx} did not reach normal form (interactions={res.TotalInteractions}).");
        }

        return sim.ReadRootValue(0, tileId: 0);
    }
}
