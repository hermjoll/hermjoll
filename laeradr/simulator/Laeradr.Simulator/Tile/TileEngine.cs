using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;

namespace Laeradr.Simulator.Tile;

/// <summary>
/// Single-tile Laeradr interaction-net rewrite engine with 16-byte fixed NodeSlot SRAM,
/// flat int[] free-slot stack, FIFO active-pair ring, 64-byte ChunkPool, and all v1 hardwired rules.
/// </summary>
public sealed partial class TileEngine
{
    private const ushort ExtendedRefSentinel = 0xFFFF;

    private readonly NodeSlot[] _slots;
    private readonly int[] _freeStack;
    private int _freeTop;
    private int _highWaterSlot;
    private int _liveSlotCount;

    private readonly ActivePairRing _activePairs;
    private readonly ChunkPool _chunkPool;
    private readonly PortValue[] _rootPorts;
    private readonly Dictionary<int, (ushort BundleId, uint RawTarget)> _extendedRefTargets = [];
    private readonly RegionHeader?[] _regions = new RegionHeader?[64];
    private readonly List<byte> _activeRegionIds = new(8);
    private readonly Dictionary<uint, List<InterconnectMessage>> _replayMergeBuffer = [];
    private readonly TileOutbox _outbox = new();
    private int[] _expandSlotMap = new int[64];

    private LaeradrContainer _container;
    private readonly CodeBundleRegistry _bundles;
    private readonly MemoryHierarchy _memory;
    private IBufferCapMemoryBackend? _bufferBackend;
    private readonly MeshRouter _router;
    private readonly ActorDirectory _actors;
    private readonly ReplayRecorder _replayRecorder;
    private readonly ReplayPlayer? _replayPlayer;
    private readonly FullTraceRecorder? _fullTrace;
    private List<FullTraceEntry>? _localTrace;
    private readonly BreakpointSet _breakpoints;
    private readonly bool _allowPrivilegedBootCaps;
    private byte _entryRegionId;
    private bool _bspMode;

    private MutableTileCounters _counters;

    public TileEngine(
        ushort tileId,
        LaeradrContainer container,
        MemoryHierarchy memory,
        MeshRouter router,
        ActorDirectory actors,
        ReplayRecorder replayRecorder,
        ReplayPlayer? replayPlayer,
        FullTraceRecorder? fullTrace,
        BreakpointSet breakpoints,
        int slotCapacity = 32768,
        int activeQueueCapacity = 4096,
        int rootPortCount = 16,
        bool allowPrivilegedBootCaps = false,
        CodeBundleRegistry? bundles = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(actors);
        ArgumentNullException.ThrowIfNull(replayRecorder);
        ArgumentNullException.ThrowIfNull(breakpoints);
        ArgumentOutOfRangeException.ThrowIfLessThan(slotCapacity, 16);

        TileId = tileId;
        _container = container;
        _bundles = bundles ?? new CodeBundleRegistry(container, allowPrivilegedBootCaps);
        _memory = memory;
        _router = router;
        _actors = actors;
        _replayRecorder = replayRecorder;
        _replayPlayer = replayPlayer;
        _fullTrace = fullTrace;
        _breakpoints = breakpoints;
        _allowPrivilegedBootCaps = allowPrivilegedBootCaps;

        _slots = new NodeSlot[slotCapacity];
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i].KindRaw = NodeSlot.FreeKind;
        }

        _freeStack = new int[slotCapacity];
        _freeTop = 0;
        _highWaterSlot = 0;
        _liveSlotCount = 0;

        _activePairs = new ActivePairRing(activeQueueCapacity);
        _chunkPool = new ChunkPool(64);
        _rootPorts = new PortValue[Math.Max(1, rootPortCount)];
        Array.Fill(_rootPorts, PortValue.Unwired);

        GetOrCreateRegion(0);
    }

    public ushort TileId { get; }

    public int SlotCapacity => _slots.Length;

    public int LiveSlotCount => _liveSlotCount;

    public int ActivePairCount => _activePairs.Count;

    public bool HasWork => _activePairs.Count > 0;

    public ulong LocalSteps => _counters.TotalInteractions;

    public BreakpointHit? LastBreakpointHit { get; private set; }

    internal TileOutbox Outbox => _outbox;

    internal void AttachBufferCapBackend(IBufferCapMemoryBackend? backend) => _bufferBackend = backend;

    internal void SetBspMode(bool enabled)
    {
        _bspMode = enabled;
        if (enabled && _fullTrace is not null && _localTrace is null)
        {
            _localTrace = [];
        }
    }

    internal void FlushLocalTrace()
    {
        if (_localTrace is null || _localTrace.Count == 0 || _fullTrace is null)
        {
            return;
        }

        for (var i = 0; i < _localTrace.Count; i++)
        {
            var e = _localTrace[i];
            _fullTrace.Record(e.TileId, e.LocalStep, e.KindA, e.KindB, e.RegionId);
        }

        _localTrace.Clear();
    }

    public TileCounters GetCounters() => _counters.ToSnapshot(TileId, _activePairs.PeakCount);

    public IReadOnlyList<RegionCounters> GetRegionCounters()
    {
        var list = new List<RegionCounters>(_activeRegionIds.Count);
        for (var i = 0; i < _activeRegionIds.Count; i++)
        {
            var region = _regions[_activeRegionIds[i]];
            if (region is not null)
            {
                list.Add(region.ToCounters());
            }
        }

        return list;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RegionHeader GetOrCreateRegion(byte regionId, PlacementHint hint = PlacementHint.None)
    {
        var header = _regions[regionId];
        if (header is null)
        {
            header = CreateRegionSlow(regionId, hint);
        }

        return header;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RegionHeader CreateRegionSlow(byte regionId, PlacementHint hint)
    {
        var header = new RegionHeader(regionId, TileId, hint);
        _regions[regionId] = header;
        _activeRegionIds.Add(regionId);
        if (regionId > 0)
        {
            _counters.RegionSplits++;
        }

        return header;
    }

    public PortValue GetRootPort(uint rootIndex) =>
        rootIndex < (uint)_rootPorts.Length ? _rootPorts[rootIndex] : PortValue.Unwired;

    public NodeSlot GetSlot(int slotIndex) => _slots[slotIndex];

    /// <summary>
    /// Creates a hardware-tagged boot capability slot. This and <see cref="AttenuateCapability"/>
    /// are the ONLY operations permitted to set <see cref="NodeSlot.CapTagBit"/>.
    /// </summary>
    public int CreateBootCapability(
        uint targetActorId,
        uint generation,
        CapPermissions permissions,
        byte regionId = 0)
    {
        var slot = AllocateSlot(NodeKind.Cap, (ushort)permissions, regionId, capTag: true);
        _slots[slot].Payload64Raw = NodeDescriptor.PackCap(targetActorId, generation);
        return slot;
    }

    /// <summary>
    /// Hardware CAP_ATTENUATE: monotonically narrows an existing tagged CAP's permissions.
    /// Never widens permissions and rejects untagged/forged CAPs with ERR(ContractViolation).
    /// </summary>
    public int AttenuateCapability(int sourceCapSlot, CapPermissions permissionMask, byte regionId = 0)
    {
        ref readonly var src = ref _slots[sourceCapSlot];
        if (src.IsFree || src.Kind != NodeKind.Cap || !src.IsCapabilityTagged)
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var currentPerms = (CapPermissions)src.SubOpOrLabelRaw;
        if ((currentPerms & CapPermissions.Attenuate) == 0)
        {
            return AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        }

        var narrowed = currentPerms & permissionMask;
        var slot = AllocateSlot(NodeKind.Cap, (ushort)narrowed, regionId, capTag: true);
        _slots[slot].Payload64Raw = src.Payload64Raw;
        return slot;
    }

    /// <summary>
    /// Instantiates a template onto this tile, wiring its root ports to the tile's root ports 0..R-1.
    /// </summary>
    public void LoadEntryTemplate(uint templateIndex, byte regionId = 0)
    {
        _entryRegionId = regionId;
        var template = _container.Templates[(int)templateIndex];
        Span<PortValue> roots = template.RootPortCount <= 32
            ? stackalloc PortValue[(int)template.RootPortCount]
            : new PortValue[template.RootPortCount];

        for (var i = 0; i < roots.Length; i++)
        {
            roots[i] = PortValue.FromRoot((uint)i);
        }

        ExpandTemplateInternal(CodeBundleRegistry.PrimaryBundleId, templateIndex, roots, regionId, checkBreakpoint: false);
    }

    /// <summary>
    /// Instantiates a template with custom external root connections (used for multi-tile placement and tests).
    /// </summary>
    public void LoadTemplateWithRoots(uint templateIndex, ReadOnlySpan<PortValue> externalRoots, byte regionId = 0) =>
        ExpandTemplateInternal(CodeBundleRegistry.PrimaryBundleId, templateIndex, externalRoots, regionId, checkBreakpoint: false);

    /// <summary>
    /// Instantiates a template from any registered code bundle without resetting other resident state on this tile.
    /// </summary>
    public void LoadBundleTemplate(ushort bundleId, uint templateIndex, ReadOnlySpan<PortValue> externalRoots, byte regionId = 0) =>
        ExpandTemplateInternal(bundleId, templateIndex, externalRoots, regionId, checkBreakpoint: false);

    /// <summary>
    /// Resets volatile slot, active-pair, region, and outbox graph state on this tile while keeping
    /// the bound container and cumulative hardware telemetry counters intact.
    /// </summary>
    public void ResetTileGraph() => ResetForContainer(_container, preserveCounters: true);

    /// <summary>
    /// Binds a newly validated <see cref="LaeradrContainer"/> to this tile and resets volatile slot/queue state
    /// while optionally preserving cumulative hardware telemetry counters.
    /// </summary>
    internal void ResetForContainer(LaeradrContainer container, bool preserveCounters = true)
    {
        ArgumentNullException.ThrowIfNull(container);
        _container = container;

        for (var i = 0; i < _highWaterSlot; i++)
        {
            _slots[i] = default;
            _slots[i].KindRaw = NodeSlot.FreeKind;
        }

        _freeTop = 0;
        _highWaterSlot = 0;
        _liveSlotCount = 0;
        _activePairs.Clear(resetPeak: !preserveCounters);
        _chunkPool.Reset();
        _extendedRefTargets.Clear();
        _replayMergeBuffer.Clear();
        _outbox.Reset();
        _localTrace?.Clear();
        Array.Fill(_rootPorts, PortValue.Unwired);
        Array.Clear(_regions);
        _activeRegionIds.Clear();
        GetOrCreateRegion(0);
        _entryRegionId = 0;
        LastBreakpointHit = null;

        if (!preserveCounters)
        {
            _counters = default;
        }
    }

    /// <summary>
    /// Allocates a local PROXY slot pointing to a remote (TileId, RemoteSlot, RemotePort).
    /// </summary>
    public int AllocateProxySlot(ProxyAddress target, byte regionId = 0)
    {
        var slot = AllocateSlot(NodeKind.Proxy, target.TileId, regionId);
        _slots[slot].PayloadHiRaw = target.PackSlotAndPort();
        var region = GetOrCreateRegion(regionId);
        region.ProxyCount++;
        return slot;
    }

    public int AllocateImmU32Node(uint value, byte regionId = 0) =>
        AllocateImmU32(value, regionId);

    public int AllocateNum64U64Node(ulong value, byte regionId = 0) =>
        AllocateNum64U64(value, regionId);

    public int AllocateTagNode(uint tagId, byte regionId = 0)
    {
        var slot = AllocateSlot(NodeKind.Tag, 0, regionId);
        _slots[slot].PayloadHiRaw = tagId;
        return slot;
    }

    public int AllocateCombNode(ushort label = 0, byte regionId = 0) =>
        AllocateSlot(NodeKind.Comb, label, regionId);

    public int AllocateMergeNode(byte regionId = 0) =>
        AllocateSlot(NodeKind.Merge, 0, regionId);

    public int AllocateChunkNode(ReadOnlySpan<byte> bytes, byte regionId = 0)
    {
        var handle = _chunkPool.Allocate(bytes);
        var slot = AllocateSlot(NodeKind.Chunk, (ushort)ChunkOp.Const, regionId);
        _slots[slot].PayloadLoRaw = (uint)handle;
        _slots[slot].PayloadHiRaw = (uint)Math.Min(bytes.Length, ChunkPool.ChunkSizeBytes);
        return slot;
    }

    /// <summary>
    /// Connects two ports directly on this tile. If both are Principal ports, enqueues an active pair.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void LinkPorts(PortValue portA, PortValue portB)
    {
        if (portA.IsUnwired || portB.IsUnwired)
        {
            return;
        }

        if (portA.IsRoot && portB.IsRoot)
        {
            _rootPorts[portA.RootIndex] = portB;
            _rootPorts[portB.RootIndex] = portA;
            return;
        }

        if (portA.IsRoot)
        {
            _rootPorts[portA.RootIndex] = portB;
            _slots[portB.SlotIndex].SetPort(portB.PortSlot, portA);
            return;
        }

        if (portB.IsRoot)
        {
            _rootPorts[portB.RootIndex] = portA;
            _slots[portA.SlotIndex].SetPort(portA.PortSlot, portB);
            return;
        }

        _slots[portA.SlotIndex].SetPort(portA.PortSlot, portB);
        _slots[portB.SlotIndex].SetPort(portB.PortSlot, portA);

        if (portA.PortSlot == PortSlot.Principal && portB.PortSlot == PortSlot.Principal)
        {
            _activePairs.Enqueue(portA.SlotIndex, portB.SlotIndex);
        }
    }

    /// <summary>
    /// Executes up to <paramref name="maxSteps"/> purely tile-local interactions in a tight batch loop
    /// for Bulk Synchronous Parallel (BSP) Phase A execution. Outbound cross-tile frames go to <see cref="Outbox"/>.
    /// </summary>
    internal int StepLocalBatch(int maxSteps, out bool hitBreakpoint)
    {
        LastBreakpointHit = null;
        hitBreakpoint = false;

        var executed = 0;
        var hasBreakpoints = _breakpoints.HasAny;
        var recordTrace = _fullTrace is not null;

        if (!hasBreakpoints && !recordTrace)
        {
            // Hot fast-path: zero breakpoint/trace checks, zero heap allocations.
            while (executed < maxSteps && _activePairs.TryDequeue(out var slotA, out var slotB))
            {
                ref var a = ref _slots[slotA];
                ref var b = ref _slots[slotB];
                if (a.IsFree || b.IsFree)
                {
                    continue;
                }

                if (a.PrincipalRaw != PortValue.FromSlot(slotB, PortSlot.Principal)
                    || b.PrincipalRaw != PortValue.FromSlot(slotA, PortSlot.Principal))
                {
                    continue;
                }

                var regionId = a.RegionId;
                _counters.TotalInteractions++;
                var region = _regions[regionId];
                if (region is not null)
                {
                    region.Interactions++;
                    region.ResidencySteps++;
                }

                DispatchInteraction(slotA, slotB, regionId);
                executed++;
            }

            return executed;
        }

        while (executed < maxSteps && _activePairs.TryDequeue(out var slotA, out var slotB))
        {
            ref var a = ref _slots[slotA];
            ref var b = ref _slots[slotB];
            if (a.IsFree || b.IsFree)
            {
                continue;
            }

            if (a.PrincipalRaw != PortValue.FromSlot(slotB, PortSlot.Principal)
                || b.PrincipalRaw != PortValue.FromSlot(slotA, PortSlot.Principal))
            {
                continue;
            }

            var kindA = a.Kind;
            var kindB = b.Kind;
            var regionId = a.RegionId;

            if (hasBreakpoints && _breakpoints.MatchesRule(kindA, kindB))
            {
                _activePairs.Enqueue(slotA, slotB);
                LastBreakpointHit = new BreakpointHit(
                    BreakpointKind.Rule,
                    TileId,
                    _counters.TotalInteractions,
                    KindA: kindA,
                    KindB: kindB);
                hitBreakpoint = true;
                return executed;
            }

            if (hasBreakpoints)
            {
                if (kindA == NodeKind.Ref && kindB != NodeKind.Era && CheckTemplateBreakpoint(slotA))
                {
                    _activePairs.Enqueue(slotA, slotB);
                    hitBreakpoint = true;
                    return executed;
                }

                if (kindB == NodeKind.Ref && kindA != NodeKind.Era && CheckTemplateBreakpoint(slotB))
                {
                    _activePairs.Enqueue(slotA, slotB);
                    hitBreakpoint = true;
                    return executed;
                }
            }

            _counters.TotalInteractions++;
            var region = GetOrCreateRegion(regionId);
            region.Interactions++;
            region.ResidencySteps++;

            if (recordTrace)
            {
                if (_bspMode)
                {
                    (_localTrace ??= []).Add(new FullTraceEntry(TileId, _counters.TotalInteractions, kindA, kindB, regionId));
                }
                else
                {
                    _fullTrace!.Record(TileId, _counters.TotalInteractions, kindA, kindB, regionId);
                }
            }

            DispatchInteraction(slotA, slotB, regionId);
            executed++;
        }

        return executed;
    }

    /// <summary>
    /// Processes an incoming BSP Phase B <c>INTERACT</c> value-struct frame directly with zero heap allocations.
    /// </summary>
    internal void ProcessIncomingInteractFrame(in OutboxFrame frame, TileOutbox sourceOutbox)
    {
        var target = frame.TargetProxy;
        var proxySlotIdx = (int)target.RemoteSlot;
        if (proxySlotIdx < 0 || proxySlotIdx >= _slots.Length || _slots[proxySlotIdx].IsFree)
        {
            return;
        }

        var regionId = _slots[proxySlotIdx].RegionId;
        var localPartner = _slots[proxySlotIdx].GetPort(target.RemotePort);
        FreeSlot(proxySlotIdx);

        var shipped = frame.ShippedSlot;
        var newSlot = AllocateSlot(
            shipped.Kind,
            shipped.SubOpOrLabelRaw,
            regionId,
            shipped.IsCurried,
            shipped.IsCapabilityTagged);

        if (IsZeroArityLeaf(shipped))
        {
            _slots[newSlot].Payload64Raw = shipped.Payload64Raw;
            if (shipped.Kind == NodeKind.Chunk
                && shipped.SubOpOrLabelRaw == (ushort)ChunkOp.Const
                && frame.ChunkPayloadSlot >= 0)
            {
                var handle = _chunkPool.Allocate(sourceOutbox.GetStagedChunk(frame.ChunkPayloadSlot, frame.ChunkPayloadLength));
                _slots[newSlot].PayloadLoRaw = (uint)handle;
                _slots[newSlot].PayloadHiRaw = (uint)frame.ChunkPayloadLength;
            }
        }
        else
        {
            if (shipped.Kind == NodeKind.Tag)
            {
                _slots[newSlot].PayloadHiRaw = shipped.PayloadHiRaw;
            }
            else if (shipped.Kind == NodeKind.Proxy)
            {
                _slots[newSlot].PayloadHiRaw = shipped.PayloadHiRaw;
                GetOrCreateRegion(regionId).ProxyCount++;
            }
            else if (shipped.Kind == NodeKind.Ref)
            {
                SetRefTarget(newSlot, frame.ShippedRefBundleId, frame.ShippedRefTarget);
            }

            if (shipped.IsCurried && frame.HasCurriedOperand)
            {
                var captured = frame.ShippedCurriedOperand;
                var capSlot = AllocateSlot(
                    captured.Kind,
                    captured.SubOpOrLabelRaw,
                    regionId,
                    isCurried: false,
                    capTag: captured.IsCapabilityTagged);
                _slots[capSlot].Payload64Raw = captured.Payload64Raw;
                if (captured.Kind == NodeKind.Chunk
                    && captured.SubOpOrLabelRaw == (ushort)ChunkOp.Const
                    && frame.CurriedChunkPayloadSlot >= 0)
                {
                    var handle = _chunkPool.Allocate(sourceOutbox.GetStagedChunk(frame.CurriedChunkPayloadSlot, frame.CurriedChunkPayloadLength));
                    _slots[capSlot].PayloadLoRaw = (uint)handle;
                    _slots[capSlot].PayloadHiRaw = (uint)frame.CurriedChunkPayloadLength;
                }

                _slots[newSlot].Aux0Raw = PortValue.FromSlot(capSlot, PortSlot.Principal);
            }
            else if (frame.HasAux0Proxy)
            {
                var destProxy0 = AllocateProxySlot(frame.ShippedAux0Proxy, regionId);
                LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Aux0), PortValue.FromSlot(destProxy0, PortSlot.Principal));
            }

            if (frame.HasAux1Proxy)
            {
                var destProxy1 = AllocateProxySlot(frame.ShippedAux1Proxy, regionId);
                LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Aux1), PortValue.FromSlot(destProxy1, PortSlot.Principal));
            }
        }

        LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Principal), localPartner);
    }

    /// <summary>
    /// Executes one local interaction from the FIFO active-pair ring.
    /// Returns true if an interaction executed, false if idle or halted by a breakpoint.
    /// </summary>
    public bool StepOnce()
    {
        LastBreakpointHit = null;

        while (_activePairs.TryDequeue(out var slotA, out var slotB))
        {
            ref var a = ref _slots[slotA];
            ref var b = ref _slots[slotB];

            if (a.IsFree || b.IsFree)
            {
                continue;
            }

            // Verify still wired principal-to-principal (guards against stale pairs after spill/migration).
            if (a.PrincipalRaw != PortValue.FromSlot(slotB, PortSlot.Principal)
                || b.PrincipalRaw != PortValue.FromSlot(slotA, PortSlot.Principal))
            {
                continue;
            }

            var kindA = a.Kind;
            var kindB = b.Kind;
            var regionId = a.RegionId;

            if (_breakpoints.HasAny && _breakpoints.MatchesRule(kindA, kindB))
            {
                // Re-enqueue so the user can resume after inspecting.
                _activePairs.Enqueue(slotA, slotB);
                LastBreakpointHit = new BreakpointHit(
                    BreakpointKind.Rule,
                    TileId,
                    _counters.TotalInteractions,
                    KindA: kindA,
                    KindB: kindB);
                return false;
            }

            // Check template breakpoint before expanding REF.
            if (_breakpoints.HasAny)
            {
                if (kindA == NodeKind.Ref && kindB != NodeKind.Era && CheckTemplateBreakpoint(slotA))
                {
                    _activePairs.Enqueue(slotA, slotB);
                    return false;
                }

                if (kindB == NodeKind.Ref && kindA != NodeKind.Era && CheckTemplateBreakpoint(slotB))
                {
                    _activePairs.Enqueue(slotA, slotB);
                    return false;
                }
            }

            _counters.TotalInteractions++;
            var region = GetOrCreateRegion(regionId);
            region.Interactions++;
            region.ResidencySteps++;

            _fullTrace?.Record(TileId, _counters.TotalInteractions, kindA, kindB, regionId);

            DispatchInteraction(slotA, slotB, regionId);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Processes one incoming interconnect message targeting this tile.
    /// </summary>
    public bool ProcessIncomingMessage(InterconnectMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        LastBreakpointHit = null;

        switch (message.Kind)
        {
            case InterconnectMessageKind.Interact:
                HandleIncomingInteract(message);
                return true;

            case InterconnectMessageKind.SendMsg:
                return HandleIncomingSendMsg(message);

            case InterconnectMessageKind.Migrate:
            case InterconnectMessageKind.MergeReq:
                if (message.MigratedRegion is not null)
                {
                    RestoreRegion(message.MigratedRegion);
                    if (message.Kind == InterconnectMessageKind.MergeReq)
                    {
                        _counters.RegionMerges++;
                    }
                }

                return true;

            case InterconnectMessageKind.StealReq:
                return HandleStealRequest(message.RequesterTileId);

            default:
                return false;
        }
    }

    /// <summary>
    /// Zero-fixup region spill: captures all live slots in <paramref name="regionId"/> at their exact indices
    /// and frees them from local Tile SRAM without rewriting any internal port pointers.
    /// </summary>
    public RegionImage? SpillRegion(byte regionId)
    {
        var header = _regions[regionId];
        if (header is null || header.Tier != MemoryTier.TileSram || header.LiveSlots == 0)
        {
            return null;
        }

        // Collect contiguous span [minSlot..maxSlot] belonging to this region.
        var minSlot = int.MaxValue;
        var maxSlot = -1;
        for (var i = 0; i < _highWaterSlot; i++)
        {
            if (!_slots[i].IsFree && _slots[i].RegionId == regionId)
            {
                if (i < minSlot)
                {
                    minSlot = i;
                }

                maxSlot = i;
            }
        }

        if (maxSlot < minSlot)
        {
            return null;
        }

        var spanLen = maxSlot - minSlot + 1;
        var slotCopy = new NodeSlot[spanLen];
        var chunkList = new List<(int SlotIndex, byte[] Data)>();
        var extRefList = new List<(int SlotIndex, uint RawTarget)>();
        var extRefBundleList = new List<(int SlotIndex, ushort BundleId)>();

        for (var i = 0; i < spanLen; i++)
        {
            var idx = minSlot + i;
            if (!_slots[idx].IsFree && _slots[idx].RegionId == regionId)
            {
                slotCopy[i] = _slots[idx];
                if (_slots[idx].Kind == NodeKind.Chunk && _slots[idx].SubOpOrLabelRaw == (ushort)ChunkOp.Const)
                {
                    var handle = (int)_slots[idx].PayloadLoRaw;
                    chunkList.Add((idx, _chunkPool.GetReadOnlySpan(handle).ToArray()));
                    _chunkPool.Free(handle);
                }
                else if (_slots[idx].Kind == NodeKind.Ref && _slots[idx].SubOpOrLabelRaw == ExtendedRefSentinel)
                {
                    if (_extendedRefTargets.Remove(idx, out var extEntry))
                    {
                        extRefList.Add((idx, extEntry.RawTarget));
                        if (extEntry.BundleId != CodeBundleRegistry.PrimaryBundleId)
                        {
                            extRefBundleList.Add((idx, extEntry.BundleId));
                        }
                    }
                }

                _slots[idx].KindRaw = NodeSlot.FreeKind;
                _freeStack[_freeTop++] = idx;
                _liveSlotCount--;
            }
            else
            {
                slotCopy[i].KindRaw = NodeSlot.FreeKind;
            }
        }

        // Drain active pairs belonging to this region while preserving other regions' pairs in FIFO order.
        var regionPairs = new List<(int SlotA, int SlotB)>();
        var keptPairs = new List<(int SlotA, int SlotB)>();
        while (_activePairs.TryDequeue(out var a, out var b))
        {
            var aInRegion = a >= minSlot && a <= maxSlot && !slotCopy[a - minSlot].IsFree;
            var bInRegion = b >= minSlot && b <= maxSlot && !slotCopy[b - minSlot].IsFree;
            if (aInRegion || bInRegion)
            {
                regionPairs.Add((a, b));
            }
            else
            {
                keptPairs.Add((a, b));
            }
        }

        for (var i = 0; i < keptPairs.Count; i++)
        {
            _activePairs.Enqueue(keptPairs[i].SlotA, keptPairs[i].SlotB);
        }

        header.LiveSlots = 0;
        header.SpillCount++;
        header.Tier = MemoryTier.ClusterSram;
        _counters.RegionSpills++;

        return new RegionImage(
            regionId,
            TileId,
            MemoryTier.ClusterSram,
            header.PlacementHint,
            minSlot,
            slotCopy,
            [.. regionPairs],
            [.. chunkList],
            header.Interactions,
            header.ResidencySteps,
            header.SpillCount,
            [.. extRefList],
            extRefBundleList.Count > 0 ? [.. extRefBundleList] : null);
    }

    /// <summary>
    /// Restores a spilled or migrated region onto this tile. Uses the zero-fixup fast path
    /// when target slot indices are free, and cleanly relocates/remaps local slot indices
    /// without overwriting live slots when a collision occurs on a destination tile.
    /// </summary>
    public void RestoreRegion(RegionImage image) => RestoreRegion(image, out _);

    /// <summary>
    /// Restores a spilled or migrated region onto this tile, returning the old-to-new slot relocation
    /// map when a collision required relocating slots onto free SRAM indices.
    /// </summary>
    public void RestoreRegion(RegionImage image, out Dictionary<int, int>? slotRemap)
    {
        ArgumentNullException.ThrowIfNull(image);
        slotRemap = null;

        var header = GetOrCreateRegion(image.RegionId, image.PlacementHint);
        var slots = image.Slots;
        var baseOffset = image.BaseSlotOffset;

        var chunkMap = new Dictionary<int, byte[]>(image.ChunkPayloads.Length);
        foreach (var (slotIdx, data) in image.ChunkPayloads)
        {
            chunkMap[slotIdx] = data;
        }

        var extRefMap = new Dictionary<int, (ushort BundleId, uint RawTarget)>(image.ExtendedRefTargets.Length);
        var bundleBySlot = new Dictionary<int, ushort>(image.ExtendedRefBundleIds.Length);
        foreach (var (slotIdx, bId) in image.ExtendedRefBundleIds)
        {
            bundleBySlot[slotIdx] = bId;
        }

        foreach (var (slotIdx, rawTarget) in image.ExtendedRefTargets)
        {
            extRefMap[slotIdx] = (bundleBySlot.GetValueOrDefault(slotIdx, CodeBundleRegistry.PrimaryBundleId), rawTarget);
        }

        // Check whether zero-fixup in-place restore is collision-free.
        var canRestoreInPlace = true;
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].IsFree)
            {
                continue;
            }

            var idx = baseOffset + i;
            if (idx < 0 || idx >= _slots.Length || !_slots[idx].IsFree)
            {
                canRestoreInPlace = false;
                break;
            }
        }

        if (canRestoreInPlace)
        {
            var restoredCount = 0;
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].IsFree)
                {
                    continue;
                }

                var idx = baseOffset + i;
                if (idx < _highWaterSlot)
                {
                    RemoveFromFreeStackIfPresent(idx);
                }
                else
                {
                    // Push any skipped gap indices onto _freeStack so no SRAM slots are leaked.
                    for (var g = _highWaterSlot; g < idx; g++)
                    {
                        _freeStack[_freeTop++] = g;
                    }

                    _highWaterSlot = idx + 1;
                }

                _slots[idx] = slots[i];
                if (chunkMap.TryGetValue(idx, out var chunkBytes))
                {
                    var newHandle = _chunkPool.Allocate(chunkBytes);
                    _slots[idx].PayloadLoRaw = (uint)newHandle;
                }

                if (extRefMap.TryGetValue(idx, out var extRef))
                {
                    _extendedRefTargets[idx] = extRef;
                }

                _liveSlotCount++;
                restoredCount++;
            }

            if (_liveSlotCount > _counters.PeakLiveSlots)
            {
                _counters.PeakLiveSlots = _liveSlotCount;
            }

            header.OwnerTileId = TileId;
            header.Tier = MemoryTier.TileSram;
            header.LiveSlots += restoredCount;
            if (header.LiveSlots > header.PeakLiveSlots)
            {
                header.PeakLiveSlots = header.LiveSlots;
            }

            foreach (var (slotA, slotB) in image.ActivePairs)
            {
                _activePairs.Enqueue(slotA, slotB);
            }

            return;
        }

        // Collision-safe relocation path: allocate fresh slots and remap internal local slot pointers.
        var remap = new Dictionary<int, int>(slots.Length);
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].IsFree)
            {
                continue;
            }

            var oldIdx = baseOffset + i;
            var src = slots[i];
            var newIdx = AllocateSlot(
                src.Kind,
                src.SubOpOrLabelRaw,
                image.RegionId,
                src.IsCurried,
                src.IsCapabilityTagged);
            remap[oldIdx] = newIdx;
        }

        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].IsFree)
            {
                continue;
            }

            var oldIdx = baseOffset + i;
            var newIdx = remap[oldIdx];
            var src = slots[i];

            _slots[newIdx].PrincipalRaw = RemapPort(src.PrincipalRaw, remap);

            if (IsZeroArityLeaf(src))
            {
                _slots[newIdx].Payload64Raw = src.Payload64Raw;
                if (chunkMap.TryGetValue(oldIdx, out var chunkBytes))
                {
                    var newHandle = _chunkPool.Allocate(chunkBytes);
                    _slots[newIdx].PayloadLoRaw = (uint)newHandle;
                }
            }
            else if (src.Kind == NodeKind.Tag)
            {
                _slots[newIdx].Aux0Raw = RemapPort(src.Aux0Raw, remap);
                _slots[newIdx].PayloadHiRaw = src.PayloadHiRaw;
            }
            else if (src.Kind == NodeKind.Proxy)
            {
                _slots[newIdx].Aux0Raw = RemapPort(src.Aux0Raw, remap);
                _slots[newIdx].PayloadHiRaw = src.PayloadHiRaw;
                header.ProxyCount++;
            }
            else
            {
                _slots[newIdx].Aux0Raw = RemapPort(src.Aux0Raw, remap);
                _slots[newIdx].Aux1Raw = RemapPort(src.Aux1Raw, remap);
                if (extRefMap.TryGetValue(oldIdx, out var extRef))
                {
                    _extendedRefTargets[newIdx] = extRef;
                }
            }

            // Rebind any tile root ports that referenced this relocated slot.
            RebindRootPortIfMatches(newIdx, PortSlot.Principal, _slots[newIdx].PrincipalRaw);
            if (!IsZeroArityLeaf(src))
            {
                RebindRootPortIfMatches(newIdx, PortSlot.Aux0, _slots[newIdx].Aux0Raw);
                if (src.Kind is not NodeKind.Tag and not NodeKind.Proxy)
                {
                    RebindRootPortIfMatches(newIdx, PortSlot.Aux1, _slots[newIdx].Aux1Raw);
                }
            }
        }

        header.OwnerTileId = TileId;
        header.Tier = MemoryTier.TileSram;
        slotRemap = remap;

        foreach (var (slotA, slotB) in image.ActivePairs)
        {
            if (remap.TryGetValue(slotA, out var newA) && remap.TryGetValue(slotB, out var newB))
            {
                _activePairs.Enqueue(newA, newB);
            }
        }
    }

    private void RebindRootPortIfMatches(int newSlotIndex, PortSlot slotPort, PortValue targetPort)
    {
        if (targetPort.IsRoot && targetPort.RootIndex < (uint)_rootPorts.Length)
        {
            _rootPorts[targetPort.RootIndex] = PortValue.FromSlot(newSlotIndex, slotPort);
        }
    }

    private static PortValue RemapPort(PortValue port, Dictionary<int, int> remap) =>
        port.IsLocalNode && remap.TryGetValue(port.SlotIndex, out var mapped)
            ? PortValue.FromSlot(mapped, port.PortSlot)
            : port;

    /// <summary>
    /// Reads back the normal-form value wired to <paramref name="rootIndex"/> (or any port).
    /// </summary>
    public SimValue ReadRootValue(uint rootIndex, Func<ushort, TileEngine>? tileLookup = null, int maxDepth = 64)
    {
        var port = GetRootPort(rootIndex);
        return ReadPortValue(port, tileLookup, maxDepth);
    }

    public SimValue ReadPortValue(PortValue port, Func<ushort, TileEngine>? tileLookup = null, int maxDepth = 64)
    {
        if (port.IsUnwired || port.IsRoot || maxDepth <= 0)
        {
            return new SimValue(SimValueKind.Unwired);
        }

        ref readonly var slot = ref _slots[port.SlotIndex];
        if (slot.IsFree)
        {
            return new SimValue(SimValueKind.Unwired);
        }

        return slot.Kind switch
        {
            NodeKind.Era => new SimValue(SimValueKind.Era),
            NodeKind.ImmI8 => new SimValue(SimValueKind.I8, slot.PayloadLoRaw),
            NodeKind.ImmI16 => new SimValue(SimValueKind.I16, slot.PayloadLoRaw),
            NodeKind.ImmI32 => new SimValue(SimValueKind.I32, slot.PayloadLoRaw),
            NodeKind.ImmU8 => new SimValue(SimValueKind.U8, slot.PayloadLoRaw),
            NodeKind.ImmU16 => new SimValue(SimValueKind.U16, slot.PayloadLoRaw),
            NodeKind.ImmU32 => new SimValue(SimValueKind.U32, slot.PayloadLoRaw),
            NodeKind.ImmF32 => new SimValue(SimValueKind.F32, slot.PayloadLoRaw),
            NodeKind.ImmBool => new SimValue(SimValueKind.Bool, slot.PayloadLoRaw),
            NodeKind.ImmSingleton => new SimValue(SimValueKind.Singleton, slot.PayloadLoRaw),
            NodeKind.Num64 => (Num64SubKind)slot.SubOpOrLabelRaw switch
            {
                Num64SubKind.I64 => new SimValue(SimValueKind.I64, slot.Payload64Raw),
                Num64SubKind.U64 => new SimValue(SimValueKind.U64, slot.Payload64Raw),
                Num64SubKind.F64 => new SimValue(SimValueKind.F64, slot.Payload64Raw),
                _ => new SimValue(SimValueKind.U64, slot.Payload64Raw),
            },
            NodeKind.Err => new SimValue(SimValueKind.Err, LabelOrCode: slot.SubOpOrLabelRaw),
            NodeKind.Comb when port.PortSlot == PortSlot.Principal => new SimValue(
                SimValueKind.Comb,
                LabelOrCode: slot.SubOpOrLabelRaw,
                Left: ReadPortValue(slot.Aux0Raw, tileLookup, maxDepth - 1),
                Right: ReadPortValue(slot.Aux1Raw, tileLookup, maxDepth - 1)),
            NodeKind.Tag when port.PortSlot == PortSlot.Principal => new SimValue(
                SimValueKind.Tag,
                RawScalar: slot.PayloadHiRaw,
                Left: ReadPortValue(slot.Aux0Raw, tileLookup, maxDepth - 1)),
            NodeKind.Chunk when slot.SubOpOrLabelRaw == (ushort)ChunkOp.Const => new SimValue(
                SimValueKind.Chunk,
                RawScalar: slot.PayloadHiRaw,
                ChunkBytes: [.. _chunkPool.GetReadOnlySpan((int)slot.PayloadLoRaw)]),
            NodeKind.Cap => new SimValue(
                SimValueKind.Cap,
                RawScalar: slot.Payload64Raw,
                LabelOrCode: slot.SubOpOrLabelRaw,
                IsCapabilityTagged: slot.IsCapabilityTagged),
            NodeKind.Proxy => ReadProxyValue(slot, tileLookup, maxDepth - 1),
            NodeKind.Ref => new SimValue(SimValueKind.Ref, RawScalar: GetRefTarget(port.SlotIndex)),
            _ => new SimValue(SimValueKind.Other, LabelOrCode: slot.KindRaw),
        };
    }

    private static SimValue ReadProxyValue(in NodeSlot proxySlot, Func<ushort, TileEngine>? tileLookup, int maxDepth)
    {
        var addr = ProxyAddress.FromTileAndSlotPort(proxySlot.SubOpOrLabelRaw, proxySlot.PayloadHiRaw);
        if (tileLookup is not null && maxDepth > 0)
        {
            var remoteTile = tileLookup(addr.TileId);
            var remoteSlot = remoteTile.GetSlot((int)addr.RemoteSlot);
            if (!remoteSlot.IsFree)
            {
                var remotePartner = remoteSlot.GetPort(addr.RemotePort);
                if (remotePartner.IsLocalNode)
                {
                    return remoteTile.ReadPortValue(remotePartner, tileLookup, maxDepth - 1);
                }
            }
        }

        return new SimValue(SimValueKind.Proxy, ProxyTarget: addr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int AllocateSlot(
        NodeKind kind,
        ushort subOpOrLabel,
        byte regionId,
        bool isCurried = false,
        bool capTag = false)
    {
        int index;
        if (_freeTop > 0)
        {
            index = _freeStack[--_freeTop];
        }
        else
        {
            if (_highWaterSlot >= _slots.Length)
            {
                throw new InvalidOperationException($"Tile {TileId} SRAM exhausted ({_slots.Length} slots).");
            }

            index = _highWaterSlot++;
        }

        ref var slot = ref _slots[index];
        slot.KindRaw = (byte)kind;
        slot.FlagsRaw = NodeSlot.MakeFlags(regionId, isCurried, capTag);
        slot.SubOpOrLabelRaw = subOpOrLabel;
        slot.PrincipalRaw = PortValue.Unwired;
        slot.Aux0Raw = PortValue.Unwired;
        slot.Aux1Raw = PortValue.Unwired;

        _liveSlotCount++;
        if (_liveSlotCount > _counters.PeakLiveSlots)
        {
            _counters.PeakLiveSlots = _liveSlotCount;
        }

        GetOrCreateRegion(regionId).RecordSlotAllocated();
        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void FreeSlot(int index)
    {
        ref var slot = ref _slots[index];
        if (slot.IsFree)
        {
            return;
        }

        var regionId = slot.RegionId;
        if (slot.Kind == NodeKind.Chunk && slot.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
        {
            _chunkPool.Free((int)slot.PayloadLoRaw);
        }
        else if (slot.Kind == NodeKind.Proxy)
        {
            var region = GetOrCreateRegion(regionId);
            if (region.ProxyCount > 0)
            {
                region.ProxyCount--;
            }
        }
        else if (slot.Kind == NodeKind.Ref && slot.SubOpOrLabelRaw == ExtendedRefSentinel)
        {
            _extendedRefTargets.Remove(index);
        }

        slot.KindRaw = NodeSlot.FreeKind;
        slot.FlagsRaw = 0;
        slot.PrincipalRaw = PortValue.Unwired;
        slot.Aux0Raw = PortValue.Unwired;
        slot.Aux1Raw = PortValue.Unwired;

        _freeStack[_freeTop++] = index;
        _liveSlotCount--;
        GetOrCreateRegion(regionId).RecordSlotFreed();
    }

    private void DispatchInteraction(int slotA, int slotB, byte regionId)
    {
        var kindA = _slots[slotA].Kind;
        var kindB = _slots[slotB].Kind;

        // 1. PROXY: ship the non-proxy active node across the interconnect!
        if (kindA == NodeKind.Proxy || kindB == NodeKind.Proxy)
        {
            if (kindA == NodeKind.Proxy && kindB == NodeKind.Proxy)
            {
                // Proxy-to-proxy: forward slotA's remote target to slotB's remote tile.
                ShipNodeAcrossProxy(slotA, slotB);
                return;
            }

            var proxySlot = kindA == NodeKind.Proxy ? slotA : slotB;
            var nodeSlot = kindA == NodeKind.Proxy ? slotB : slotA;
            ShipNodeAcrossProxy(proxySlot, nodeSlot);
            return;
        }

        // 2. ERA: erases any partner (including REF in O(1) without expanding!).
        if (kindA == NodeKind.Era || kindB == NodeKind.Era)
        {
            var eraSlot = kindA == NodeKind.Era ? slotA : slotB;
            var otherSlot = kindA == NodeKind.Era ? slotB : slotA;
            ExecuteErasure(eraSlot, otherSlot, regionId);
            return;
        }

        // 3. REF: lazy template expansion when meeting any active non-ERA node.
        if (kindA == NodeKind.Ref)
        {
            ExpandRefNode(slotA, slotB, regionId);
            return;
        }

        if (kindB == NodeKind.Ref)
        {
            ExpandRefNode(slotB, slotA, regionId);
            return;
        }

        // 4. Comb vs Comb (CON / DUP_k): same label annihilates, different label commutes.
        if (kindA == NodeKind.Comb && kindB == NodeKind.Comb)
        {
            ExecuteCombComb(slotA, slotB, regionId);
            return;
        }

        // 5. DUP_k (label != 0) duplicating a non-Comb node (leaf, TAG, etc.).
        if (kindA == NodeKind.Comb && _slots[slotA].SubOpOrLabelRaw != 0)
        {
            ExecuteDupOther(slotA, slotB, regionId);
            return;
        }

        if (kindB == NodeKind.Comb && _slots[slotB].SubOpOrLabelRaw != 0)
        {
            ExecuteDupOther(slotB, slotA, regionId);
            return;
        }

        // 6. ERR(code) 1-cycle short-circuit on OP_*/SWI/CHUNK/EXT_MEM/SEND.
        if (kindA == NodeKind.Err || kindB == NodeKind.Err)
        {
            var errSlot = kindA == NodeKind.Err ? slotA : slotB;
            var otherSlot = kindA == NodeKind.Err ? slotB : slotA;
            ExecuteErrorShortCircuit(errSlot, otherSlot, regionId);
            return;
        }

        // 7. TAG vs TAG.
        if (kindA == NodeKind.Tag && kindB == NodeKind.Tag)
        {
            ExecuteTagTag(slotA, slotB, regionId);
            return;
        }

        // 8. SWI vs scalar / TAG.
        if (kindA == NodeKind.Swi || kindB == NodeKind.Swi)
        {
            var swiSlot = kindA == NodeKind.Swi ? slotA : slotB;
            var valSlot = kindA == NodeKind.Swi ? slotB : slotA;
            ExecuteSwitch(swiSlot, valSlot, regionId);
            return;
        }

        // 9. Native math/data ops: OP_INT, OP_BIT, OP_CMP, OP_FLT.
        if (IsDataOp(kindA))
        {
            ExecuteDataOp(slotA, slotB, regionId);
            return;
        }

        if (IsDataOp(kindB))
        {
            ExecuteDataOp(slotB, slotA, regionId);
            return;
        }

        // 10. CHUNK operations (LoadElem, StoreElem, Slice, Concat).
        if (IsChunkOpNode(slotA))
        {
            ExecuteChunkOp(slotA, slotB, regionId);
            return;
        }

        if (IsChunkOpNode(slotB))
        {
            ExecuteChunkOp(slotB, slotA, regionId);
            return;
        }

        // 11. EXT_MEM linear off-tile load/store.
        if (kindA == NodeKind.ExtMem || kindB == NodeKind.ExtMem)
        {
            var extSlot = kindA == NodeKind.ExtMem ? slotA : slotB;
            var valSlot = kindA == NodeKind.ExtMem ? slotB : slotA;
            ExecuteExtMem(extSlot, valSlot, regionId);
            return;
        }

        // 12. SEND actor messaging (meets CAP -> curries payload -> sends SEND_MSG).
        if (kindA == NodeKind.Send || kindB == NodeKind.Send)
        {
            var sendSlot = kindA == NodeKind.Send ? slotA : slotB;
            var valSlot = kindA == NodeKind.Send ? slotB : slotA;
            ExecuteSend(sendSlot, valSlot, regionId);
            return;
        }
    }

    private void ExecuteErasure(int eraSlot, int otherSlot, byte regionId)
    {
        _counters.Erasures++;
        var other = _slots[otherSlot];

        // Free curried captured operand if other is a curried binary op.
        if (other.IsCurried && other.Aux0Raw.IsLocalNode)
        {
            FreeSlot(other.Aux0Raw.SlotIndex);
            var outPort = other.Aux1Raw;
            FreeSlot(eraSlot);
            FreeSlot(otherSlot);
            AttachEra(outPort, regionId);
            return;
        }

        var auxCount = GetDynamicAuxCount(other);
        var aux0 = other.Aux0Raw;
        var aux1 = other.Aux1Raw;

        FreeSlot(eraSlot);
        FreeSlot(otherSlot);

        if (auxCount >= 1 && !aux0.IsUnwired)
        {
            AttachEra(aux0, regionId);
        }

        if (auxCount >= 2 && !aux1.IsUnwired)
        {
            AttachEra(aux1, regionId);
        }
    }

    private void ExecuteCombComb(int slotA, int slotB, byte regionId)
    {
        var labelA = _slots[slotA].SubOpOrLabelRaw;
        var labelB = _slots[slotB].SubOpOrLabelRaw;
        var a0 = _slots[slotA].Aux0Raw;
        var a1 = _slots[slotA].Aux1Raw;
        var b0 = _slots[slotB].Aux0Raw;
        var b1 = _slots[slotB].Aux1Raw;

        FreeSlot(slotA);
        FreeSlot(slotB);

        if (labelA == labelB)
        {
            // Annihilation: a0 <-> b0, a1 <-> b1
            _counters.Annihilations++;
            LinkPorts(a0, b0);
            LinkPorts(a1, b1);
        }
        else
        {
            // Commutation: allocate 2 copies of A (aL, aR) and 2 copies of B (bL, bR) and cross-wire.
            _counters.Commutations++;
            var bL = AllocateSlot(NodeKind.Comb, labelB, regionId);
            var bR = AllocateSlot(NodeKind.Comb, labelB, regionId);
            var aL = AllocateSlot(NodeKind.Comb, labelA, regionId);
            var aR = AllocateSlot(NodeKind.Comb, labelA, regionId);

            LinkPorts(PortValue.FromSlot(bL, PortSlot.Principal), a0);
            LinkPorts(PortValue.FromSlot(bR, PortSlot.Principal), a1);
            LinkPorts(PortValue.FromSlot(aL, PortSlot.Principal), b0);
            LinkPorts(PortValue.FromSlot(aR, PortSlot.Principal), b1);

            LinkPorts(PortValue.FromSlot(bL, PortSlot.Aux0), PortValue.FromSlot(aL, PortSlot.Aux0));
            LinkPorts(PortValue.FromSlot(bL, PortSlot.Aux1), PortValue.FromSlot(aR, PortSlot.Aux0));
            LinkPorts(PortValue.FromSlot(bR, PortSlot.Aux0), PortValue.FromSlot(aL, PortSlot.Aux1));
            LinkPorts(PortValue.FromSlot(bR, PortSlot.Aux1), PortValue.FromSlot(aR, PortSlot.Aux1));
        }
    }

    private void ExecuteDupOther(int dupSlot, int otherSlot, byte regionId)
    {
        _counters.Commutations++;
        var dupLabel = _slots[dupSlot].SubOpOrLabelRaw;
        var d0 = _slots[dupSlot].Aux0Raw;
        var d1 = _slots[dupSlot].Aux1Raw;
        var other = _slots[otherSlot];

        // 0-arity leaf values (Imm*, Num64, Err, Chunk(Const), Cap): clone in 1 cycle!
        if (IsZeroArityLeaf(other))
        {
            FreeSlot(dupSlot);
            var copy0 = CloneLeafSlot(other, regionId);
            var copy1 = CloneLeafSlot(other, regionId);
            FreeSlot(otherSlot);

            LinkPorts(PortValue.FromSlot(copy0, PortSlot.Principal), d0);
            LinkPorts(PortValue.FromSlot(copy1, PortSlot.Principal), d1);
            return;
        }

        // 1-arity TAG: commute TAG through DUP_k.
        if (other.Kind == NodeKind.Tag)
        {
            var inner = other.Aux0Raw;
            var tagId = other.PayloadHiRaw;
            FreeSlot(dupSlot);
            FreeSlot(otherSlot);

            var tag0 = AllocateSlot(NodeKind.Tag, 0, regionId);
            _slots[tag0].PayloadHiRaw = tagId;
            var tag1 = AllocateSlot(NodeKind.Tag, 0, regionId);
            _slots[tag1].PayloadHiRaw = tagId;
            var innerDup = AllocateSlot(NodeKind.Comb, dupLabel, regionId);

            LinkPorts(PortValue.FromSlot(tag0, PortSlot.Principal), d0);
            LinkPorts(PortValue.FromSlot(tag1, PortSlot.Principal), d1);
            LinkPorts(PortValue.FromSlot(innerDup, PortSlot.Principal), inner);
            LinkPorts(PortValue.FromSlot(innerDup, PortSlot.Aux0), PortValue.FromSlot(tag0, PortSlot.Aux0));
            LinkPorts(PortValue.FromSlot(innerDup, PortSlot.Aux1), PortValue.FromSlot(tag1, PortSlot.Aux0));
            return;
        }

        // Curried 2-arity op/external nodes: duplicate captured operand in Aux0 and commute Aux1 through DUP_k.
        if (other.IsCurried && other.Aux0Raw.IsLocalNode)
        {
            var capturedSlotIdx = other.Aux0Raw.SlotIndex;
            var captured = _slots[capturedSlotIdx];
            var outPort = other.Aux1Raw;
            var oKind = other.Kind;
            var oSub = other.SubOpOrLabelRaw;

            FreeSlot(dupSlot);
            var cap0 = CloneLeafSlot(captured, regionId);
            var cap1 = CloneLeafSlot(captured, regionId);
            FreeSlot(capturedSlotIdx);
            FreeSlot(otherSlot);

            var opL = AllocateSlot(oKind, oSub, regionId, isCurried: true);
            var opR = AllocateSlot(oKind, oSub, regionId, isCurried: true);
            _slots[opL].Aux0Raw = PortValue.FromSlot(cap0, PortSlot.Principal);
            _slots[opR].Aux0Raw = PortValue.FromSlot(cap1, PortSlot.Principal);

            var dupOut = AllocateSlot(NodeKind.Comb, dupLabel, regionId);
            LinkPorts(PortValue.FromSlot(opL, PortSlot.Principal), d0);
            LinkPorts(PortValue.FromSlot(opR, PortSlot.Principal), d1);
            LinkPorts(PortValue.FromSlot(dupOut, PortSlot.Principal), outPort);
            LinkPorts(PortValue.FromSlot(dupOut, PortSlot.Aux0), PortValue.FromSlot(opL, PortSlot.Aux1));
            LinkPorts(PortValue.FromSlot(dupOut, PortSlot.Aux1), PortValue.FromSlot(opR, PortSlot.Aux1));
            return;
        }

        // 2-arity op/switch nodes (uncurried): commute through DUP_k.
        if (!other.IsCurried && GetDynamicAuxCount(other) == 2)
        {
            var o0 = other.Aux0Raw;
            var o1 = other.Aux1Raw;
            var oKind = other.Kind;
            var oSub = other.SubOpOrLabelRaw;
            FreeSlot(dupSlot);
            FreeSlot(otherSlot);

            var opL = AllocateSlot(oKind, oSub, regionId);
            var opR = AllocateSlot(oKind, oSub, regionId);
            var dup0 = AllocateSlot(NodeKind.Comb, dupLabel, regionId);
            var dup1 = AllocateSlot(NodeKind.Comb, dupLabel, regionId);

            LinkPorts(PortValue.FromSlot(opL, PortSlot.Principal), d0);
            LinkPorts(PortValue.FromSlot(opR, PortSlot.Principal), d1);
            LinkPorts(PortValue.FromSlot(dup0, PortSlot.Principal), o0);
            LinkPorts(PortValue.FromSlot(dup1, PortSlot.Principal), o1);
            LinkPorts(PortValue.FromSlot(dup0, PortSlot.Aux0), PortValue.FromSlot(opL, PortSlot.Aux0));
            LinkPorts(PortValue.FromSlot(dup0, PortSlot.Aux1), PortValue.FromSlot(opR, PortSlot.Aux0));
            LinkPorts(PortValue.FromSlot(dup1, PortSlot.Aux0), PortValue.FromSlot(opL, PortSlot.Aux1));
            LinkPorts(PortValue.FromSlot(dup1, PortSlot.Aux1), PortValue.FromSlot(opR, PortSlot.Aux1));
        }
    }

    private void ExecuteErrorShortCircuit(int errSlot, int otherSlot, byte regionId)
    {
        var errCode = _slots[errSlot].SubOpOrLabelRaw;
        var other = _slots[otherSlot];

        if (other.IsCurried)
        {
            if (other.Aux0Raw.IsLocalNode)
            {
                FreeSlot(other.Aux0Raw.SlotIndex);
            }

            var outPort = other.Aux1Raw;
            FreeSlot(otherSlot);
            LinkPorts(PortValue.FromSlot(errSlot, PortSlot.Principal), outPort);
            return;
        }

        switch (other.Kind)
        {
            case NodeKind.OpInt:
            case NodeKind.OpBit:
            case NodeKind.OpCmp:
            case NodeKind.OpFlt:
            case NodeKind.Swi:
            case NodeKind.ExtMem:
            case NodeKind.Send:
            case NodeKind.Chunk when other.SubOpOrLabelRaw != (ushort)ChunkOp.Const:
                {
                    var aux0 = other.Aux0Raw;
                    var outPort = other.Aux1Raw;
                    FreeSlot(otherSlot);
                    AttachEra(aux0, regionId);
                    LinkPorts(PortValue.FromSlot(errSlot, PortSlot.Principal), outPort);
                    return;
                }

            case NodeKind.Tag:
                {
                    var inner = other.Aux0Raw;
                    FreeSlot(otherSlot);
                    LinkPorts(PortValue.FromSlot(errSlot, PortSlot.Principal), inner);
                    return;
                }

            case NodeKind.Comb when other.SubOpOrLabelRaw == 0:
                {
                    // CON meeting ERR: propagate ERR to both aux ports (erasing nothing).
                    var a0 = other.Aux0Raw;
                    var a1 = other.Aux1Raw;
                    FreeSlot(otherSlot);
                    var errCopy = AllocateSlot(NodeKind.Err, errCode, regionId);
                    LinkPorts(PortValue.FromSlot(errSlot, PortSlot.Principal), a0);
                    LinkPorts(PortValue.FromSlot(errCopy, PortSlot.Principal), a1);
                    return;
                }

            default:
                FreeSlot(errSlot);
                FreeSlot(otherSlot);
                break;
        }
    }

    private void ExecuteTagTag(int slotA, int slotB, byte regionId)
    {
        var tagA = _slots[slotA].PayloadHiRaw;
        var tagB = _slots[slotB].PayloadHiRaw;
        var a0 = _slots[slotA].Aux0Raw;
        var b0 = _slots[slotB].Aux0Raw;

        FreeSlot(slotA);
        FreeSlot(slotB);

        if (tagA == tagB)
        {
            _counters.Annihilations++;
            LinkPorts(a0, b0);
        }
        else
        {
            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            AttachEra(a0, regionId);
            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), b0);
        }
    }

    private void ExecuteSwitch(int swiSlot, int valSlot, byte regionId)
    {
        _counters.DataOps++;
        var branchesPort = _slots[swiSlot].Aux0Raw;
        var resultPort = _slots[swiSlot].Aux1Raw;
        var val = _slots[valSlot];

        bool isZero;
        if (val.Kind == NodeKind.Tag)
        {
            isZero = val.PayloadHiRaw == 0;
            var inner = val.Aux0Raw;
            FreeSlot(valSlot);
            AttachEra(inner, regionId);
        }
        else if (TryExtractUInt64(val, out var uVal))
        {
            isZero = uVal == 0;
            FreeSlot(valSlot);
        }
        else
        {
            FreeSlot(swiSlot);
            FreeSlot(valSlot);
            AttachEra(branchesPort, regionId);
            var err = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            LinkPorts(PortValue.FromSlot(err, PortSlot.Principal), resultPort);
            return;
        }

        FreeSlot(swiSlot);

        // Route via CON(result, ERA) for zero/false or CON(ERA, result) for non-zero/true.
        var selector = AllocateSlot(NodeKind.Comb, 0, regionId);
        var era = AllocateSlot(NodeKind.Era, 0, regionId);

        LinkPorts(PortValue.FromSlot(selector, PortSlot.Principal), branchesPort);
        if (isZero)
        {
            LinkPorts(PortValue.FromSlot(selector, PortSlot.Aux0), resultPort);
            LinkPorts(PortValue.FromSlot(selector, PortSlot.Aux1), PortValue.FromSlot(era, PortSlot.Principal));
        }
        else
        {
            LinkPorts(PortValue.FromSlot(selector, PortSlot.Aux0), PortValue.FromSlot(era, PortSlot.Principal));
            LinkPorts(PortValue.FromSlot(selector, PortSlot.Aux1), resultPort);
        }
    }

    private void ExpandRefNode(int refSlot, int partnerSlot, byte regionId)
    {
        var (ownerBundleId, rawTarget) = GetRefTargetWithBundle(refSlot);
        var aux0Port = _slots[refSlot].Aux0Raw;
        var aux1Port = _slots[refSlot].Aux1Raw;
        FreeSlot(refSlot);

        ushort targetBundleId;
        uint templateIndex;
        if (RefTarget.IsExternal(rawTarget))
        {
            var importIndex = RefTarget.GetIndex(rawTarget);
            var ownerContainer = _bundles.GetContainer(ownerBundleId);
            if (importIndex >= (uint)ownerContainer.Imports.Length)
            {
                EmitRefResolutionError(partnerSlot, aux0Port, aux1Port, regionId);
                return;
            }

            var import = ownerContainer.Imports[(int)importIndex];
            if (!_bundles.TryGetByHash(import.Hash, out targetBundleId, out var importedContainer)
                || importedContainer is null
                || import.MemberIndex >= (uint)importedContainer.Templates.Length)
            {
                EmitRefResolutionError(partnerSlot, aux0Port, aux1Port, regionId);
                return;
            }

            templateIndex = import.MemberIndex;
        }
        else
        {
            targetBundleId = ownerBundleId;
            templateIndex = RefTarget.GetIndex(rawTarget);
        }

        var targetContainer = _bundles.GetContainer(targetBundleId);
        var template = targetContainer.Templates[(int)templateIndex];

        Span<PortValue> roots = stackalloc PortValue[3];
        roots[0] = PortValue.FromSlot(partnerSlot, PortSlot.Principal);
        roots[1] = aux0Port;
        roots[2] = aux1Port;

        _counters.TemplateExpansions++;
        ExpandTemplateInternal(targetBundleId, templateIndex, roots[..(int)Math.Min(template.RootPortCount, 3u)], regionId, checkBreakpoint: false);
    }

    private void EmitRefResolutionError(int partnerSlot, PortValue aux0Port, PortValue aux1Port, byte regionId)
    {
        var errPartner = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
        LinkPorts(PortValue.FromSlot(errPartner, PortSlot.Principal), PortValue.FromSlot(partnerSlot, PortSlot.Principal));

        if (!aux0Port.IsUnwired)
        {
            var errAux0 = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            LinkPorts(PortValue.FromSlot(errAux0, PortSlot.Principal), aux0Port);
        }

        if (!aux1Port.IsUnwired)
        {
            var errAux1 = AllocateSlot(NodeKind.Err, ErrCodes.ContractViolation, regionId);
            LinkPorts(PortValue.FromSlot(errAux1, PortSlot.Principal), aux1Port);
        }
    }

    private void ExpandTemplateInternal(
        ushort bundleId,
        uint templateIndex,
        ReadOnlySpan<PortValue> externalRoots,
        byte regionId,
        bool checkBreakpoint)
    {
        var container = _bundles.GetContainer(bundleId);
        var allowPrivCaps = _bundles.AllowsPrivilegedCaps(bundleId);
        var template = container.Templates[(int)templateIndex];
        if (checkBreakpoint && _breakpoints.HasAny && _breakpoints.MatchesTemplate(templateIndex, template.Name))
        {
            LastBreakpointHit = new BreakpointHit(
                BreakpointKind.TemplateExpansion,
                TileId,
                _counters.TotalInteractions,
                TemplateIndex: templateIndex,
                TemplateName: template.Name);
            return;
        }

        var nodes = template.Nodes;
        if (_expandSlotMap.Length < nodes.Length)
        {
            _expandSlotMap = new int[Math.Max(nodes.Length, _expandSlotMap.Length * 2)];
        }

        for (var i = 0; i < nodes.Length; i++)
        {
            var desc = nodes[i];
            var capTag = desc.Kind == NodeKind.Cap && allowPrivCaps;
            var slot = AllocateSlot(desc.Kind, desc.SubOpOrLabel, regionId, isCurried: false, capTag: capTag);
            _expandSlotMap[i] = slot;

            switch (desc.Kind)
            {
                case NodeKind.Num64:
                case NodeKind.Cap:
                    _slots[slot].Payload64Raw = desc.Payload;
                    break;

                case NodeKind.ImmI8:
                case NodeKind.ImmI16:
                case NodeKind.ImmI32:
                case NodeKind.ImmU8:
                case NodeKind.ImmU16:
                case NodeKind.ImmU32:
                case NodeKind.ImmF32:
                case NodeKind.ImmBool:
                case NodeKind.ImmSingleton:
                    _slots[slot].PayloadLoRaw = unchecked((uint)desc.Payload);
                    break;

                case NodeKind.Tag:
                    _slots[slot].PayloadHiRaw = unchecked((uint)desc.Payload);
                    break;

                case NodeKind.Ref:
                    SetRefTarget(slot, bundleId, unchecked((uint)desc.Payload));
                    break;

                case NodeKind.Chunk when desc.SubOpOrLabel == (ushort)ChunkOp.Const:
                    {
                        var chunkIdx = (int)desc.Payload;
                        var data = container.ConstantChunks[chunkIdx].Data.Span;
                        var handle = _chunkPool.Allocate(data);
                        _slots[slot].PayloadLoRaw = (uint)handle;
                        _slots[slot].PayloadHiRaw = (uint)Math.Min(data.Length, ChunkPool.ChunkSizeBytes);
                        break;
                    }

                case NodeKind.Proxy:
                    {
                        var addr = ProxyAddress.Unpack(desc.Payload);
                        _slots[slot].SubOpOrLabelRaw = addr.TileId;
                        _slots[slot].PayloadHiRaw = addr.PackSlotAndPort();
                        GetOrCreateRegion(regionId).ProxyCount++;
                        break;
                    }
            }
        }

        var wires = template.Wires;
        for (var i = 0; i < wires.Length; i++)
        {
            var wire = wires[i];
            var portA = ResolveTemplatePort(wire.A, externalRoots);
            var portB = ResolveTemplatePort(wire.B, externalRoots);
            LinkPorts(portA, portB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PortValue ResolveTemplatePort(PortRef portRef, ReadOnlySpan<PortValue> externalRoots) =>
        portRef.IsRoot
            ? externalRoots[(int)portRef.Index]
            : PortValue.FromSlot(_expandSlotMap[(int)portRef.Index], portRef.Slot);

    private void ShipNodeAcrossProxy(int proxySlot, int nodeSlot)
    {
        var proxy = _slots[proxySlot];
        var target = ProxyAddress.FromTileAndSlotPort(proxy.SubOpOrLabelRaw, proxy.PayloadHiRaw);
        var shipped = _slots[nodeSlot];
        var regionId = proxy.RegionId;
        ushort refBundleId = CodeBundleRegistry.PrimaryBundleId;
        uint refTarget = 0;

        if (shipped.Kind == NodeKind.Ref)
        {
            (refBundleId, refTarget) = GetRefTargetWithBundle(nodeSlot);
        }

        if (_bspMode)
        {
            var chunkSlot = -1;
            var chunkLen = 0;
            if (shipped.Kind == NodeKind.Chunk && shipped.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
            {
                chunkLen = (int)shipped.PayloadHiRaw;
                chunkSlot = _outbox.StageChunk(_chunkPool.GetReadOnlySpan((int)shipped.PayloadLoRaw)[..chunkLen]);
            }

            var auxCountBsp = GetDynamicAuxCount(shipped);
            var hasAux0 = false;
            ProxyAddress aux0Bsp = default;
            var hasAux1 = false;
            ProxyAddress aux1Bsp = default;
            var hasCurried = false;
            NodeSlot curriedOpBsp = default;
            var curriedChunkSlot = -1;
            var curriedChunkLen = 0;

            if (shipped.IsCurried && shipped.Aux0Raw.IsLocalNode)
            {
                var capturedIdx = shipped.Aux0Raw.SlotIndex;
                var captured = _slots[capturedIdx];
                if (captured.Kind == NodeKind.Chunk && captured.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
                {
                    curriedChunkLen = (int)captured.PayloadHiRaw;
                    curriedChunkSlot = _outbox.StageChunk(_chunkPool.GetReadOnlySpan((int)captured.PayloadLoRaw)[..curriedChunkLen]);
                }

                hasCurried = true;
                curriedOpBsp = captured;
                FreeSlot(capturedIdx);
            }
            else if (auxCountBsp >= 1 && !shipped.Aux0Raw.IsUnwired)
            {
                var revProxy0 = AllocateSlot(NodeKind.Proxy, target.TileId, regionId);
                LinkPorts(PortValue.FromSlot(revProxy0, PortSlot.Aux0), shipped.Aux0Raw);
                hasAux0 = true;
                aux0Bsp = new ProxyAddress(TileId, (uint)revProxy0, PortSlot.Aux0);
            }

            if (auxCountBsp >= 2 && !shipped.Aux1Raw.IsUnwired)
            {
                var revProxy1 = AllocateSlot(NodeKind.Proxy, target.TileId, regionId);
                LinkPorts(PortValue.FromSlot(revProxy1, PortSlot.Aux0), shipped.Aux1Raw);
                hasAux1 = true;
                aux1Bsp = new ProxyAddress(TileId, (uint)revProxy1, PortSlot.Aux0);
            }

            FreeSlot(proxySlot);
            FreeSlot(nodeSlot);

            var frame = new OutboxFrame
            {
                Kind = InterconnectMessageKind.Interact,
                SourceTileId = TileId,
                TargetTileId = target.TileId,
                LocalSeq = _outbox.NextLocalSeq(),
                TargetProxy = target,
                ShippedSlot = shipped,
                ChunkPayloadSlot = chunkSlot,
                ChunkPayloadLength = chunkLen,
                HasAux0Proxy = hasAux0,
                ShippedAux0Proxy = aux0Bsp,
                HasAux1Proxy = hasAux1,
                ShippedAux1Proxy = aux1Bsp,
                ShippedRefTarget = refTarget,
                ShippedRefBundleId = refBundleId,
                HasCurriedOperand = hasCurried,
                ShippedCurriedOperand = curriedOpBsp,
                CurriedChunkPayloadSlot = curriedChunkSlot,
                CurriedChunkPayloadLength = curriedChunkLen,
            };

            _counters.CrossTileMessages++;
            GetOrCreateRegion(regionId).CrossTileTraffic++;
            _outbox.Add(in frame);
            return;
        }

        ReadOnlyMemory<byte> chunkData = default;
        if (shipped.Kind == NodeKind.Chunk && shipped.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
        {
            chunkData = _chunkPool.GetReadOnlySpan((int)shipped.PayloadLoRaw)[..(int)shipped.PayloadHiRaw].ToArray();
        }

        var auxCount = GetDynamicAuxCount(shipped);
        ProxyAddress? aux0Proxy = null;
        ProxyAddress? aux1Proxy = null;
        NodeSlot? curriedOperand = null;
        ReadOnlyMemory<byte> curriedChunkData = default;

        // If the shipped node is a curried 2-arity op, ship its captured leaf operand directly
        // so Stage 2 evaluation works natively on the destination tile.
        if (shipped.IsCurried && shipped.Aux0Raw.IsLocalNode)
        {
            var capturedIdx = shipped.Aux0Raw.SlotIndex;
            var captured = _slots[capturedIdx];
            if (captured.Kind == NodeKind.Chunk && captured.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
            {
                curriedChunkData = _chunkPool.GetReadOnlySpan((int)captured.PayloadLoRaw)[..(int)captured.PayloadHiRaw].ToArray();
            }

            curriedOperand = captured;
            FreeSlot(capturedIdx);
        }
        else if (auxCount >= 1 && !shipped.Aux0Raw.IsUnwired)
        {
            // Preserve wire linearity for non-zero-arity nodes by allocating reverse PROXY stubs on this tile
            // wired to the shipped node's original Aux0/Aux1 ports (never erasing live local subnets!).
            var revProxy0 = AllocateSlot(NodeKind.Proxy, target.TileId, regionId);
            LinkPorts(PortValue.FromSlot(revProxy0, PortSlot.Aux0), shipped.Aux0Raw);
            aux0Proxy = new ProxyAddress(TileId, (uint)revProxy0, PortSlot.Aux0);
        }

        if (auxCount >= 2 && !shipped.Aux1Raw.IsUnwired)
        {
            var revProxy1 = AllocateSlot(NodeKind.Proxy, target.TileId, regionId);
            LinkPorts(PortValue.FromSlot(revProxy1, PortSlot.Aux0), shipped.Aux1Raw);
            aux1Proxy = new ProxyAddress(TileId, (uint)revProxy1, PortSlot.Aux0);
        }

        FreeSlot(proxySlot);
        FreeSlot(nodeSlot);

        var msg = new InterconnectMessage(
            InterconnectMessageKind.Interact,
            TileId,
            target.TileId,
            _router.AllocateSequence())
        {
            TargetProxy = target,
            ShippedSlot = shipped,
            ShippedChunkData = chunkData,
            ShippedAux0Proxy = aux0Proxy,
            ShippedAux1Proxy = aux1Proxy,
            ShippedRefTarget = refTarget,
            ShippedRefBundleId = refBundleId,
            ShippedCurriedOperand = curriedOperand,
            ShippedCurriedChunkData = curriedChunkData,
        };

        _counters.CrossTileMessages++;
        GetOrCreateRegion(regionId).CrossTileTraffic++;
        _router.Enqueue(msg);
    }

    private void HandleIncomingInteract(InterconnectMessage message)
    {
        var target = message.TargetProxy;
        var proxySlotIdx = (int)target.RemoteSlot;
        if (proxySlotIdx < 0 || proxySlotIdx >= _slots.Length || _slots[proxySlotIdx].IsFree)
        {
            return;
        }

        var regionId = _slots[proxySlotIdx].RegionId;
        var localPartner = _slots[proxySlotIdx].GetPort(target.RemotePort);
        FreeSlot(proxySlotIdx);

        if (message.ReplyStructured)
        {
            var replyRoot = AllocateStructuredReplyTuple(
                message.ReplyStatusCode,
                message.ReplyScalarResult,
                message.ReplyPayloadBytes.Span,
                regionId);
            LinkPorts(PortValue.FromSlot(replyRoot, PortSlot.Principal), localPartner);
            return;
        }

        var shipped = message.ShippedSlot;
        var newSlot = AllocateSlot(
            shipped.Kind,
            shipped.SubOpOrLabelRaw,
            regionId,
            shipped.IsCurried,
            shipped.IsCapabilityTagged);

        if (IsZeroArityLeaf(shipped))
        {
            _slots[newSlot].Payload64Raw = shipped.Payload64Raw;
            if (shipped.Kind == NodeKind.Chunk
                && shipped.SubOpOrLabelRaw == (ushort)ChunkOp.Const
                && !message.ShippedChunkData.IsEmpty)
            {
                var handle = _chunkPool.Allocate(message.ShippedChunkData.Span);
                _slots[newSlot].PayloadLoRaw = (uint)handle;
            }
        }
        else
        {
            if (shipped.Kind == NodeKind.Tag)
            {
                _slots[newSlot].PayloadHiRaw = shipped.PayloadHiRaw;
            }
            else if (shipped.Kind == NodeKind.Proxy)
            {
                _slots[newSlot].PayloadHiRaw = shipped.PayloadHiRaw;
                GetOrCreateRegion(regionId).ProxyCount++;
            }
            else if (shipped.Kind == NodeKind.Ref)
            {
                SetRefTarget(newSlot, message.ShippedRefBundleId, message.ShippedRefTarget);
            }

            if (shipped.IsCurried && message.ShippedCurriedOperand is NodeSlot captured)
            {
                var capSlot = AllocateSlot(
                    captured.Kind,
                    captured.SubOpOrLabelRaw,
                    regionId,
                    isCurried: false,
                    capTag: captured.IsCapabilityTagged);
                _slots[capSlot].Payload64Raw = captured.Payload64Raw;
                if (captured.Kind == NodeKind.Chunk
                    && captured.SubOpOrLabelRaw == (ushort)ChunkOp.Const
                    && !message.ShippedCurriedChunkData.IsEmpty)
                {
                    var handle = _chunkPool.Allocate(message.ShippedCurriedChunkData.Span);
                    _slots[capSlot].PayloadLoRaw = (uint)handle;
                }

                _slots[newSlot].Aux0Raw = PortValue.FromSlot(capSlot, PortSlot.Principal);
            }
            else if (message.ShippedAux0Proxy is ProxyAddress p0)
            {
                var destProxy0 = AllocateProxySlot(p0, regionId);
                LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Aux0), PortValue.FromSlot(destProxy0, PortSlot.Principal));
            }

            if (message.ShippedAux1Proxy is ProxyAddress p1)
            {
                var destProxy1 = AllocateProxySlot(p1, regionId);
                LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Aux1), PortValue.FromSlot(destProxy1, PortSlot.Principal));
            }
        }

        LinkPorts(PortValue.FromSlot(newSlot, PortSlot.Principal), localPartner);
    }

    private bool HandleIncomingSendMsg(InterconnectMessage message)
    {
        if (_breakpoints.HasAny && _breakpoints.MatchesActorMessage(message.TargetActorId))
        {
            LastBreakpointHit = new BreakpointHit(
                BreakpointKind.ActorMessage,
                TileId,
                _counters.TotalInteractions,
                ActorId: message.TargetActorId);
            return false;
        }

        if (!_actors.TryGetActor(message.TargetActorId, out var actor) || actor is null)
        {
            DeliverReplyToSender(message, AllocateErrorOrReply(ErrCodes.Revoked));
            return true;
        }

        // Forward in-flight SEND_MSG transparently if the target actor migrated after the message was sent.
        if (!actor.IsEdgeActor && actor.HostTileId != TileId)
        {
            var forwardedTile = _actors.ResolveActorTile(actor.ActorId, TileId, out _);
            if (forwardedTile != TileId)
            {
                message.TargetTileId = forwardedTile;
                _counters.CrossTileMessages++;
                _router.Enqueue(message);
                return true;
            }
        }

        // Verify hardware generation/epoch (O(1) capability revocation check!).
        if (!actor.IsAlive || actor.Generation != message.CapabilityGeneration)
        {
            DeliverReplyToSender(message, AllocateErrorOrReply(ErrCodes.Revoked));
            return true;
        }

        // Edge-tile hardware I/O actor path.
        if (actor.EdgeActor is not null)
        {
            var edgeTileId = actor.EdgeActor.EdgeTileId;
            var reqSeq = _actors.AllocateEdgeIoSequence(edgeTileId);
            actor.NextIoRequestSequence++;

            if (_router.FaultInjector.ShouldFailIo(edgeTileId, reqSeq, out var faultErrCode))
            {
                DeliverReplyToSender(message, AllocateErrorOrReply(faultErrCode));
                return true;
            }

            var ioDelay = _router.FaultInjector.GetIoDelaySteps(edgeTileId, reqSeq);
            if (ioDelay > 0 && message.RemainingDelaySteps == 0)
            {
                message.RemainingDelaySteps = ioDelay;
                _router.Enqueue(message);
                return true;
            }

            var req = new EdgeIoRequest(
                actor.ActorId,
                edgeTileId,
                reqSeq,
                message.SenderActorId,
                message.CommandOrTag,
                message.Argument,
                message.MessagePayloadBytes,
                message.CapabilityPermissions);

            EdgeIoResponse response;
            if (_replayPlayer is not null && _replayPlayer.TryGetIoReply(edgeTileId, reqSeq, out var recordedReply))
            {
                if (!recordedReply.Succeeded)
                {
                    response = EdgeIoResponse.Fail(recordedReply.ErrorCode);
                }
                else
                {
                    var scalar = recordedReply.HasExplicitScalar
                        ? recordedReply.ScalarResult
                        : recordedReply.PayloadBytes.Length >= 8
                            ? BinaryPrimitives.ReadUInt64LittleEndian(recordedReply.PayloadBytes.Span)
                            : 0UL;
                    response = EdgeIoResponse.OkScalar(scalar, recordedReply.PayloadBytes);
                }

                if (actor.EdgeActor is IReplayableEdgeTileActor replayable)
                {
                    replayable.ApplyRecordedReply(req, response);
                }
            }
            else
            {
                response = actor.EdgeActor.HandleMessage(req);
            }

            _replayRecorder.RecordIoReply(
                edgeTileId,
                reqSeq,
                response.PayloadBytes.Span,
                response.Succeeded,
                response.ErrorCode,
                response.ScalarResult,
                hasExplicitScalar: true);
            _counters.ActorMerges++;

            if (message.StructuredReply)
            {
                DeliverStructuredReplyToSender(
                    message,
                    response.Succeeded ? 0U : response.ErrorCode,
                    response.Succeeded ? response.ScalarResult : 0UL,
                    response.Succeeded ? response.PayloadBytes : ReadOnlyMemory<byte>.Empty);
            }
            else if (response.Succeeded)
            {
                var replySlot = new NodeSlot
                {
                    KindRaw = (byte)NodeKind.Num64,
                    FlagsRaw = NodeSlot.MakeFlags(0),
                    SubOpOrLabelRaw = (ushort)Num64SubKind.U64,
                    Payload64Raw = response.ScalarResult,
                };
                DeliverReplyToSender(message, replySlot);
            }
            else
            {
                DeliverReplyToSender(message, AllocateErrorOrReply(response.ErrorCode));
            }

            return true;
        }

        // Regular actor MERGE mailbox path (with deterministic MergeChoice replay ordering!).
        if (_replayPlayer is not null && _replayPlayer.TryGetMergeChoice(actor.ActorId, actor.NextMergeSequence, out var expectedChoice))
        {
            var incomingHash = ComputeMessageHash(message.CommandOrTag, message.Argument, message.MessagePayloadBytes.Span);
            if (message.SenderActorId != expectedChoice.SenderId || incomingHash != expectedChoice.MessageHash)
            {
                if (!_replayMergeBuffer.TryGetValue(actor.ActorId, out var pending))
                {
                    pending = [];
                    _replayMergeBuffer[actor.ActorId] = pending;
                }

                pending.Add(message);
                return true;
            }
        }

        DeliverMergeMessage(actor, message);

        // Drain any buffered out-of-order messages that now match subsequent recorded MergeChoices.
        if (_replayPlayer is not null && _replayMergeBuffer.TryGetValue(actor.ActorId, out var buffered) && buffered.Count > 0)
        {
            var progressed = true;
            while (progressed && buffered.Count > 0)
            {
                progressed = false;
                if (!_replayPlayer.TryGetMergeChoice(actor.ActorId, actor.NextMergeSequence, out var nextExpected))
                {
                    break;
                }

                for (var i = 0; i < buffered.Count; i++)
                {
                    var candidate = buffered[i];
                    var candidateHash = ComputeMessageHash(candidate.CommandOrTag, candidate.Argument, candidate.MessagePayloadBytes.Span);
                    if (candidate.SenderActorId == nextExpected.SenderId && candidateHash == nextExpected.MessageHash)
                    {
                        buffered.RemoveAt(i);
                        DeliverMergeMessage(actor, candidate);
                        progressed = true;
                        break;
                    }
                }
            }
        }

        return true;
    }

    private void DeliverMergeMessage(ActorEntry actor, InterconnectMessage message)
    {
        var mergeSeq = actor.NextMergeSequence++;
        var msgHash = ComputeMessageHash(message.CommandOrTag, message.Argument, message.MessagePayloadBytes.Span);
        _replayRecorder.RecordMergeChoice(actor.ActorId, mergeSeq, message.SenderActorId, msgHash);
        _counters.ActorMerges++;

        if (actor.MailboxSlot >= 0 && !_slots[actor.MailboxSlot].IsFree && _slots[actor.MailboxSlot].Kind == NodeKind.Merge)
        {
            var mailbox = actor.MailboxSlot;
            var regionId = _slots[mailbox].RegionId;
            var deliveredPort = _slots[mailbox].Aux0Raw;
            var nextMailboxPort = _slots[mailbox].Aux1Raw;

            int payloadSlot;
            if (!message.MessagePayloadBytes.IsEmpty || message.StructuredReply)
            {
                payloadSlot = AllocateStructuredReplyTuple(
                    unchecked((uint)message.CommandOrTag),
                    message.Argument,
                    message.MessagePayloadBytes.Span,
                    regionId);
            }
            else
            {
                payloadSlot = AllocateSlot(NodeKind.Num64, (ushort)Num64SubKind.U64, regionId);
                _slots[payloadSlot].Payload64Raw = message.Argument;
            }

            LinkPorts(PortValue.FromSlot(payloadSlot, PortSlot.Principal), deliveredPort);

            actor.MailboxSlot = nextMailboxPort.IsLocalNode && _slots[nextMailboxPort.SlotIndex].Kind == NodeKind.Merge
                ? nextMailboxPort.SlotIndex
                : -1;
            FreeSlot(mailbox);
        }

        if (message.HasReplyTarget)
        {
            var replySlot = new NodeSlot
            {
                KindRaw = (byte)NodeKind.Num64,
                FlagsRaw = NodeSlot.MakeFlags(0),
                SubOpOrLabelRaw = (ushort)Num64SubKind.U64,
                Payload64Raw = message.Argument,
            };
            DeliverReplyToSender(message, replySlot);
        }
    }

    private void DeliverStructuredReplyToSender(
        InterconnectMessage originalSend,
        uint statusCode,
        ulong scalarResult,
        ReadOnlyMemory<byte> payloadBytes)
    {
        if (!originalSend.HasReplyTarget)
        {
            return;
        }

        var interact = new InterconnectMessage(
            InterconnectMessageKind.Interact,
            TileId,
            originalSend.ReplyTarget.TileId,
            _router.AllocateSequence())
        {
            TargetProxy = originalSend.ReplyTarget,
            ReplyStructured = true,
            ReplyStatusCode = statusCode,
            ReplyScalarResult = scalarResult,
            ReplyPayloadBytes = payloadBytes,
        };

        _counters.CrossTileMessages++;
        _router.Enqueue(interact);
    }

    private int AllocateStructuredReplyTuple(
        uint statusOrTag,
        ulong scalarResult,
        ReadOnlySpan<byte> payloadBytes,
        byte regionId)
    {
        var outer = AllocateSlot(NodeKind.Comb, 0, regionId);
        var inner = AllocateSlot(NodeKind.Comb, 0, regionId);
        var statusNode = AllocateImmU32(statusOrTag, regionId);
        var scalarNode = AllocateNum64U64(scalarResult, regionId);
        var payloadNode = AllocatePayloadBytesNode(payloadBytes, regionId);

        LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux0), PortValue.FromSlot(statusNode, PortSlot.Principal));
        LinkPorts(PortValue.FromSlot(outer, PortSlot.Aux1), PortValue.FromSlot(inner, PortSlot.Principal));
        LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux0), PortValue.FromSlot(scalarNode, PortSlot.Principal));
        LinkPorts(PortValue.FromSlot(inner, PortSlot.Aux1), PortValue.FromSlot(payloadNode, PortSlot.Principal));
        return outer;
    }

    private int AllocatePayloadBytesNode(ReadOnlySpan<byte> payloadBytes, byte regionId)
    {
        if (payloadBytes.IsEmpty)
        {
            return AllocateImmSingleton(0, regionId);
        }

        if (payloadBytes.Length <= ChunkPool.ChunkSizeBytes)
        {
            return AllocateChunkNode(payloadBytes, regionId);
        }

        // Right-nested CON chain of 64-byte chunks preserving arbitrary-size responses (e.g. DeviceManifest).
        var chunkCount = (payloadBytes.Length + ChunkPool.ChunkSizeBytes - 1) / ChunkPool.ChunkSizeBytes;
        var lastOffset = (chunkCount - 1) * ChunkPool.ChunkSizeBytes;
        var current = AllocateChunkNode(payloadBytes[lastOffset..], regionId);
        for (var i = chunkCount - 2; i >= 0; i--)
        {
            var chunkSlot = AllocateChunkNode(payloadBytes.Slice(i * ChunkPool.ChunkSizeBytes, ChunkPool.ChunkSizeBytes), regionId);
            var pair = AllocateSlot(NodeKind.Comb, 0, regionId);
            LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux0), PortValue.FromSlot(chunkSlot, PortSlot.Principal));
            LinkPorts(PortValue.FromSlot(pair, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = pair;
        }

        return current;
    }

    private void DeliverReplyToSender(InterconnectMessage originalSend, NodeSlot replyNode)
    {
        if (!originalSend.HasReplyTarget)
        {
            return;
        }

        var interact = new InterconnectMessage(
            InterconnectMessageKind.Interact,
            TileId,
            originalSend.ReplyTarget.TileId,
            _router.AllocateSequence())
        {
            TargetProxy = originalSend.ReplyTarget,
            ShippedSlot = replyNode,
        };

        _counters.CrossTileMessages++;
        _router.Enqueue(interact);
    }

    private bool HandleStealRequest(ushort requesterTileId)
    {
        if (requesterTileId == TileId || _activePairs.Count < 2)
        {
            return false;
        }

        // Find a stealable child region (not root/entry region, not Pin/Frozen, has active work).
        for (var i = 0; i < _activeRegionIds.Count; i++)
        {
            var regionId = _activeRegionIds[i];
            var header = _regions[regionId];
            if (header is null
                || regionId == 0
                || regionId == _entryRegionId
                || header.Tier != MemoryTier.TileSram
                || header.PlacementHint is PlacementHint.Pin or PlacementHint.Frozen
                || header.LiveSlots == 0)
            {
                continue;
            }

            // Proxy any local root-port boundary wires before migrating this region off-tile
            // so the stolen region delivers its result back to this tile's root port.
            ProxyBoundaryRootsForMigration(regionId);

            var image = SpillRegion(regionId);
            if (image is null)
            {
                continue;
            }

            _counters.RegionSteals++;
            _counters.CrossTileMessages++;
            _router.Enqueue(new InterconnectMessage(
                InterconnectMessageKind.Migrate,
                TileId,
                requesterTileId,
                _router.AllocateSequence())
            {
                RegionId = regionId,
                MigratedRegion = image,
            });
            return true;
        }

        return false;
    }

    private void ProxyBoundaryRootsForMigration(byte regionId)
    {
        var limit = _highWaterSlot;
        for (var i = 0; i < limit; i++)
        {
            if (_slots[i].IsFree || _slots[i].RegionId != regionId)
            {
                continue;
            }

            var auxCount = GetDynamicAuxCount(_slots[i]);
            for (var p = 0; p <= auxCount; p++)
            {
                var portSlot = (PortSlot)p;
                var target = _slots[i].GetPort(portSlot);
                if (!target.IsRoot)
                {
                    continue;
                }

                // Allocate a local Proxy stub in region 0 wired to the root port, and a matching
                // Proxy inside `regionId` pointing back to it.
                var localStub = AllocateSlot(NodeKind.Proxy, TileId, regionId: 0);
                LinkPorts(PortValue.FromSlot(localStub, PortSlot.Aux0), target);

                var regionProxy = AllocateProxySlot(new ProxyAddress(TileId, (uint)localStub, PortSlot.Aux0), regionId);
                LinkPorts(PortValue.FromSlot(i, portSlot), PortValue.FromSlot(regionProxy, PortSlot.Principal));
            }
        }
    }

    private static NodeSlot AllocateErrorOrReply(ushort errCode) => new()
    {
        KindRaw = (byte)NodeKind.Err,
        FlagsRaw = NodeSlot.MakeFlags(0),
        SubOpOrLabelRaw = errCode,
    };

    private static ContentHash ComputeMessageHash(ulong commandOrTag, ulong argument, ReadOnlySpan<byte> payload)
    {
        Span<byte> buf = stackalloc byte[16 + Math.Min(payload.Length, 64)];
        BinaryPrimitives.WriteUInt64LittleEndian(buf[0..8], commandOrTag);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..16], argument);
        if (payload.Length > 0)
        {
            payload[..Math.Min(payload.Length, 64)].CopyTo(buf[16..]);
        }

        return ContentHash.ComputeSha256(buf);
    }

    private bool CheckTemplateBreakpoint(int refSlot)
    {
        var (bundleId, rawTarget) = GetRefTargetWithBundle(refSlot);
        if (RefTarget.IsExternal(rawTarget))
        {
            return false;
        }

        var idx = RefTarget.GetIndex(rawTarget);
        var container = _bundles.GetContainer(bundleId);
        if (idx >= (uint)container.Templates.Length)
        {
            return false;
        }

        var name = container.Templates[(int)idx].Name;
        if (_breakpoints.MatchesTemplate(idx, name))
        {
            LastBreakpointHit = new BreakpointHit(
                BreakpointKind.TemplateExpansion,
                TileId,
                _counters.TotalInteractions,
                TemplateIndex: idx,
                TemplateName: name);
            return true;
        }

        return false;
    }

    private void AttachEra(PortValue target, byte regionId)
    {
        if (target.IsUnwired)
        {
            return;
        }

        var era = AllocateSlot(NodeKind.Era, 0, regionId);
        LinkPorts(PortValue.FromSlot(era, PortSlot.Principal), target);
    }

    private int CloneLeafSlot(in NodeSlot source, byte regionId)
    {
        var clone = AllocateSlot(
            source.Kind,
            source.SubOpOrLabelRaw,
            regionId,
            isCurried: false,
            capTag: source.IsCapabilityTagged);
        _slots[clone].Payload64Raw = source.Payload64Raw;

        if (source.Kind == NodeKind.Chunk && source.SubOpOrLabelRaw == (ushort)ChunkOp.Const)
        {
            var newHandle = _chunkPool.Clone((int)source.PayloadLoRaw);
            _slots[clone].PayloadLoRaw = (uint)newHandle;
        }

        return clone;
    }

    private void SetRefTarget(int slot, ushort bundleId, uint rawTarget)
    {
        if (bundleId == CodeBundleRegistry.PrimaryBundleId && rawTarget < ExtendedRefSentinel)
        {
            _slots[slot].SubOpOrLabelRaw = (ushort)rawTarget;
        }
        else
        {
            _slots[slot].SubOpOrLabelRaw = ExtendedRefSentinel;
            _extendedRefTargets[slot] = (bundleId, rawTarget);
        }
    }

    private uint GetRefTarget(int slot) => GetRefTargetWithBundle(slot).RawTarget;

    private (ushort BundleId, uint RawTarget) GetRefTargetWithBundle(int slot)
    {
        var sub = _slots[slot].SubOpOrLabelRaw;
        return sub == ExtendedRefSentinel && _extendedRefTargets.TryGetValue(slot, out var ext)
            ? ext
            : (CodeBundleRegistry.PrimaryBundleId, sub);
    }

    private void RemoveFromFreeStackIfPresent(int slotIndex)
    {
        for (var i = 0; i < _freeTop; i++)
        {
            if (_freeStack[i] == slotIndex)
            {
                _freeStack[i] = _freeStack[--_freeTop];
                return;
            }
        }
    }

    private static bool IsDataOp(NodeKind kind) =>
        kind is NodeKind.OpInt or NodeKind.OpBit or NodeKind.OpCmp or NodeKind.OpFlt;

    private bool IsChunkOpNode(int slotIdx) =>
        _slots[slotIdx].Kind == NodeKind.Chunk && _slots[slotIdx].SubOpOrLabelRaw != (ushort)ChunkOp.Const;

    private static bool IsZeroArityLeaf(in NodeSlot slot) => slot.Kind switch
    {
        NodeKind.Era
        or NodeKind.Num64
        or NodeKind.Err
        or NodeKind.Cap
        or NodeKind.ImmI8
        or NodeKind.ImmI16
        or NodeKind.ImmI32
        or NodeKind.ImmU8
        or NodeKind.ImmU16
        or NodeKind.ImmU32
        or NodeKind.ImmF32
        or NodeKind.ImmBool
        or NodeKind.ImmSingleton => true,
        NodeKind.Chunk => slot.SubOpOrLabelRaw == (ushort)ChunkOp.Const,
        _ => false,
    };

    private static int GetDynamicAuxCount(in NodeSlot slot) => slot.Kind switch
    {
        NodeKind.Comb
        or NodeKind.Swi
        or NodeKind.OpInt
        or NodeKind.OpBit
        or NodeKind.OpCmp
        or NodeKind.OpFlt
        or NodeKind.ExtMem
        or NodeKind.Send
        or NodeKind.Merge => 2,
        NodeKind.Chunk => slot.SubOpOrLabelRaw == (ushort)ChunkOp.Const ? 0 : 2,
        NodeKind.Tag or NodeKind.Proxy => 1,
        NodeKind.Ref => slot.Aux1Raw.IsUnwired ? 1 : 2,
        _ => 0,
    };
}
