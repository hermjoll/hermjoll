using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Request forwarded by a local CapBridge proxy actor to a remote FLIP endpoint.
/// </summary>
public readonly record struct CapBridgeSendRequest(
    FlipAddr TargetFlipAddr,
    NodeId? ExpectedResponderNodeId,
    CapToken Token,
    ulong CommandOpcode,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Result of an authorized local or bridged capability invocation, optionally returning a derived capability
/// that will be transitively wrapped if the invoked capability passes through a live Membrane.
/// </summary>
public readonly record struct CapInvocationResponse(
    ReadOnlyMemory<byte> Payload,
    OsCap? ReturnedCapability = null);

/// <summary>
/// Exclusive linear-disciplined revocation token cutting a Caretaker or transitive Membrane in O(1).
/// </summary>
public sealed class RevokeHandle
{
    private readonly Action _revokeAction;
    private int _consumed;

    internal RevokeHandle(uint id, Action revokeAction)
    {
        Id = id;
        _revokeAction = revokeAction;
    }

    public uint Id { get; }

    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;

    /// <summary>
    /// Consumes this linear RevokeHandle and atomically revokes all capabilities bound to its
    /// Caretaker or transitive Membrane in O(1).
    /// </summary>
    public bool Revoke()
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
        {
            return false;
        }

        _revokeAction();
        return true;
    }
}

/// <summary>
/// Shared O(1) revocation state for a transitive Membrane wrapping a capability bundle and all
/// capabilities transitively derived through it (SPEC-HERMJOLLOS-CAPABILITY-MODEL Section 4).
/// Supports arbitrary nested membranes via immutable Parent and Controller links.
/// </summary>
public sealed class Membrane
{
    private readonly ActorDirectory? _actorDirectory;
    private readonly uint? _membraneActorId;
    private volatile bool _isRevoked;

    internal Membrane(
        uint id,
        Membrane? parent = null,
        Membrane? controller = null,
        ActorDirectory? actorDirectory = null,
        uint? membraneActorId = null)
    {
        Id = id;
        Parent = parent;
        Controller = controller;
        _actorDirectory = actorDirectory;
        _membraneActorId = membraneActorId;
    }

    public uint Id { get; }

    public Membrane? Parent { get; }

    internal Membrane? Controller { get; }

    public bool IsRevoked
    {
        get
        {
            for (var current = this; current is not null; current = current.Parent)
            {
                if (current._isRevoked || (current.Controller is not null && current.Controller.IsRevoked))
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal void RevokeInternal()
    {
        if (_isRevoked)
        {
            return;
        }

        _isRevoked = true;
        if (_actorDirectory is not null && _membraneActorId is uint actorId)
        {
            _actorDirectory.TerminateActor(actorId);
        }
    }
}

/// <summary>
/// Proxy descriptor binding a remote PQ-signed CapToken to a local HardwareCap handle.
/// </summary>
public sealed class CapBridgeBinding
{
    public CapBridgeBinding(
        CapToken token,
        Func<CapBridgeSendRequest, CapResult<CapInvocationResponse>> remoteTransport,
        Func<ulong>? currentRevocationEpochProvider = null,
        IReadOnlySet<Laeradr.Isa.Model.ContentHash>? authorizedIssuerIds = null,
        NodeId? expectedResponderNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(remoteTransport);

        Token = token;
        RemoteTransport = remoteTransport;
        CurrentRevocationEpochProvider = currentRevocationEpochProvider;
        AuthorizedIssuerIds = authorizedIssuerIds;
        ExpectedResponderNodeId = expectedResponderNodeId;
        CaveatState = new CaveatEnforcementState();
    }

    public CapToken Token { get; }

    public Func<CapBridgeSendRequest, CapResult<CapInvocationResponse>> RemoteTransport { get; }

    public Func<ulong>? CurrentRevocationEpochProvider { get; }

    public IReadOnlySet<Laeradr.Isa.Model.ContentHash>? AuthorizedIssuerIds { get; }

    public NodeId? ExpectedResponderNodeId { get; }

    public CaveatEnforcementState CaveatState { get; }
}

/// <summary>
/// Immutable linked segment of caveats and its associated live stateful enforcement counters.
/// Attenuated children append a new segment pointing to their parent segment so ancestor counters
/// (MaxUses, RateLimit, QuotaBytes, BudgetCap) can NEVER be reset by re-attenuation.
/// </summary>
internal sealed class CaveatSegment
{
    public CaveatSegment(
        ImmutableArray<Caveat> caveats,
        CaveatEnforcementState? state,
        CaveatSegment? parent)
    {
        Caveats = caveats;
        State = state;
        Parent = parent;
    }

    public ImmutableArray<Caveat> Caveats { get; }

    public CaveatEnforcementState? State { get; }

    public CaveatSegment? Parent { get; }

    public ImmutableArray<Caveat> CollectAllCaveats()
    {
        if (Parent is null)
        {
            return Caveats;
        }

        var segments = new Stack<CaveatSegment>();
        for (var cur = this; cur is not null; cur = cur.Parent)
        {
            segments.Push(cur);
        }

        var builder = ImmutableArray.CreateBuilder<Caveat>();
        while (segments.Count > 0)
        {
            builder.AddRange(segments.Pop().Caveats);
        }

        return builder.ToImmutable();
    }
}

/// <summary>
/// Internal POLA-preserving capability transfer record carrying full membrane, caveat-segment,
/// and bridge/token state when a parent compartment delegates a handle into a spawned child.
/// </summary>
internal sealed record TransferredCapability(
    OsCap Cap,
    CapPermissions EffectivePerms,
    CaveatSegment? CaveatSegment,
    CaveatEnforcementState? TokenCaveatState,
    Membrane? Membrane,
    CapBridgeBinding? BridgeBinding,
    ushort DelegationDepth,
    bool IsRevocable);

/// <summary>
/// Thread-safe O(1) indexed per-compartment capability table enforcing strict POLA (zero ambient authority),
/// hardware CAP_ATTENUATE bitmask narrowing, O(1) generation-based bulk revocation, ancestor-chained
/// stateful Caretaker caveat enforcement, nested transitive O(1) Membranes with linear RevokeHandles,
/// direct L3 CapToken fail-closed verification, and transparent CapBridge remote CapToken proxying.
/// </summary>
public sealed class CapabilityTable
{
    private sealed class CapSlot
    {
        public bool Occupied { get; set; }

        public uint Generation { get; set; } = 1;

        public OsCap? Cap { get; set; }

        public CapPermissions EffectivePerms { get; set; }

        public CaveatSegment? CaveatSegment { get; set; }

        public CaveatEnforcementState? TokenCaveatState { get; set; }

        public Membrane? Membrane { get; set; }

        public CapBridgeBinding? BridgeBinding { get; set; }

        public bool Revoked { get; set; }

        public ushort DelegationDepth { get; set; }

        public bool IsRevocable { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly ActorDirectory? _actorDirectory;
    private readonly List<CapSlot> _slots = [];
    private readonly Stack<int> _freeSlots = new();
    private uint _nextMembraneId = 1;
    private uint _nextBridgeActorId = 100_000;
    private int _liveCount;

    public CapabilityTable(ActorDirectory? actorDirectory = null)
    {
        _actorDirectory = actorDirectory;
    }

    public int LiveCount
    {
        get
        {
            lock (_gate)
            {
                return _liveCount;
            }
        }
    }

    /// <summary>
    /// Installs a capability into this compartment's table in O(1), returning its indexed handle.
    /// </summary>
    public uint Insert(OsCap capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        var perms = capability.Layer switch
        {
            OsCapLayer.Hardware => capability.HardwareCap.Permissions,
            OsCapLayer.ReadCap => CapPermissions.Read,
            OsCapLayer.Token => capability.Token!.Links[^1].AttenuatedPerms,
            _ => CapPermissions.None,
        };

        var tokenState = capability.Layer == OsCapLayer.Token ? new CaveatEnforcementState() : null;
        lock (_gate)
        {
            return InsertLocked(
                capability,
                perms,
                caveatSegment: null,
                tokenCaveatState: tokenState,
                membrane: null,
                bridgeBinding: null,
                delegationDepth: 0,
                isRevocable: capability.Layer == OsCapLayer.Token);
        }
    }

    internal bool TryExportForTransfer(uint handle, out TransferredCapability? transferred, out ushort errorCode)
    {
        lock (_gate)
        {
            if (!TryGetLiveSlotLocked(handle, out var slot, out errorCode))
            {
                transferred = null;
                return false;
            }

            transferred = new TransferredCapability(
                slot!.Cap!,
                slot.EffectivePerms,
                slot.CaveatSegment,
                slot.TokenCaveatState,
                slot.Membrane,
                slot.BridgeBinding,
                slot.DelegationDepth,
                slot.IsRevocable);
            return true;
        }
    }

    internal uint ImportTransferred(TransferredCapability transferred)
    {
        ArgumentNullException.ThrowIfNull(transferred);
        lock (_gate)
        {
            return InsertLocked(
                transferred.Cap,
                transferred.EffectivePerms,
                transferred.CaveatSegment,
                transferred.TokenCaveatState,
                transferred.Membrane,
                transferred.BridgeBinding,
                transferred.DelegationDepth,
                transferred.IsRevocable);
        }
    }

    /// <summary>
    /// Registers a remote PQ-signed CapToken behind a local CapBridge proxy actor and returns
    /// both its O(1) table handle and an ordinary local HardwareCap handle.
    /// </summary>
    public (uint CapHandle, CapabilityToken LocalProxyHardwareCap) RegisterCapBridge(
        CapBridgeBinding binding,
        string displayLabel = "",
        ushort proxyTileId = 0)
    {
        ArgumentNullException.ThrowIfNull(binding);

        lock (_gate)
        {
            var proxyActorId = _nextBridgeActorId++;
            uint proxyGen = 1;
            if (_actorDirectory is not null)
            {
                var entry = _actorDirectory.RegisterActor(proxyActorId, proxyTileId, initialGeneration: 1);
                proxyGen = entry.Generation;
            }

            var tokenPerms = binding.Token.Links[^1].AttenuatedPerms;
            var localProxyCap = new CapabilityToken(proxyActorId, proxyGen, tokenPerms, IsCapabilityTagged: true);
            var osCap = OsCap.FromToken(binding.Token, displayLabel);

            var handle = InsertLocked(
                osCap,
                tokenPerms,
                caveatSegment: null,
                tokenCaveatState: binding.CaveatState,
                membrane: null,
                bridgeBinding: binding,
                delegationDepth: 0,
                isRevocable: true);

            return (handle, localProxyCap);
        }
    }

    /// <summary>
    /// Attenuates an existing capability monotonically with narrowed hardware permissions,
    /// ancestor-chained conjunctive caveats (preserving parent stateful counters), and an optional
    /// linear RevokeHandle backed by a chained Membrane node so all descendants revoke atomically in O(1).
    /// </summary>
    public CapResult<(uint AttenuatedHandle, RevokeHandle? RevokeHandle)> Attenuate(
        uint sourceHandle,
        CapPermissions allowedMask,
        ImmutableArray<Caveat> additionalCaveats = default,
        bool createCaretakerRevokeHandle = false,
        string? overrideLabel = null)
    {
        lock (_gate)
        {
            if (!TryGetLiveSlotLocked(sourceHandle, out var source, out var err))
            {
                return CapResult.Fail<(uint, RevokeHandle?)>(err);
            }

            if ((source!.EffectivePerms & CapPermissions.Attenuate) == 0)
            {
                return CapResult.Fail<(uint, RevokeHandle?)>(CapErrorCodes.NonDelegatable);
            }

            if (((ushort)allowedMask & ~(ushort)CapPermissions.All) != 0)
            {
                return CapResult.Fail<(uint, RevokeHandle?)>(CapErrorCodes.InvalidToken);
            }

            var narrowedPerms = source.EffectivePerms & allowedMask;
            var added = additionalCaveats.IsDefault ? [] : additionalCaveats;

            // Chain new caveats onto parent's CaveatSegment so parent stateful counters (MaxUses, RateLimit,
            // QuotaBytes, BudgetCap) are NEVER reset or bypassed by attenuation!
            var childSegment = added.IsEmpty
                ? source.CaveatSegment
                : new CaveatSegment(
                    added,
                    HasStatefulCaveat(added) ? new CaveatEnforcementState() : null,
                    source.CaveatSegment);

            var baseCap = source.Cap!;
            if (baseCap.Layer == OsCapLayer.Hardware)
            {
                if (!baseCap.HardwareCap.TryAttenuate(narrowedPerms, out var narrowedHw))
                {
                    return CapResult.Fail<(uint, RevokeHandle?)>(CapErrorCodes.NonDelegatable);
                }

                baseCap = OsCap.FromHardware(narrowedHw, baseCap.ResourceKind, overrideLabel ?? baseCap.DisplayLabel);
            }
            else if (overrideLabel is not null)
            {
                baseCap = baseCap.Layer == OsCapLayer.ReadCap
                    ? OsCap.FromReadCap(baseCap.ReadCap, overrideLabel)
                    : OsCap.FromToken(baseCap.Token!, overrideLabel);
            }

            // Back caretaker RevokeHandle with a chained Membrane node so every transitively attenuated
            // or wrapped descendant is revoked atomically in O(1)!
            var childMembrane = source.Membrane;
            RevokeHandle? revokeHandle = null;
            if (createCaretakerRevokeHandle)
            {
                var id = _nextMembraneId++;
                var caretakerMembrane = new Membrane(id, parent: source.Membrane);
                childMembrane = caretakerMembrane;
                revokeHandle = new RevokeHandle(id, caretakerMembrane.RevokeInternal);
            }

            var newHandle = InsertLocked(
                baseCap,
                narrowedPerms,
                childSegment,
                source.TokenCaveatState,
                childMembrane,
                source.BridgeBinding,
                (ushort)(source.DelegationDepth + 1),
                isRevocable: source.IsRevocable || createCaretakerRevokeHandle);

            return CapResult.Ok((newHandle, revokeHandle));
        }
    }

    /// <summary>
    /// Monotonically attenuates <paramref name="sourceHandle"/> and transfers the resulting capability
    /// into <paramref name="targetTable"/>, preserving the exact underlying <see cref="OsCap"/>, all
    /// ancestor caveat segments and stateful counters, all <paramref name="additionalCaveats"/>, and
    /// all parent/caretaker <see cref="Membrane"/> revocation links with zero leaked source slots.
    /// </summary>
    public CapResult<(uint TargetHandle, RevokeHandle? RevokeHandle, CapDescriptor Descriptor)> TransferAttenuatedTo(
        uint sourceHandle,
        CapabilityTable targetTable,
        CapPermissions allowedMask,
        ImmutableArray<Caveat> additionalCaveats = default,
        bool createRevocableMembrane = true,
        string? overrideLabel = null)
    {
        ArgumentNullException.ThrowIfNull(targetTable);

        var atten = Attenuate(
            sourceHandle,
            allowedMask,
            additionalCaveats,
            createCaretakerRevokeHandle: createRevocableMembrane,
            overrideLabel: overrideLabel);

        if (!atten.Succeeded)
        {
            return CapResult.Fail<(uint, RevokeHandle?, CapDescriptor)>(atten.ErrorCode);
        }

        var (attenuatedHandle, revokeHandle) = atten.Value;
        var inspect = InspectCap(attenuatedHandle);
        if (!inspect.Succeeded)
        {
            RevokeHandleSlot(attenuatedHandle);
            revokeHandle?.Revoke();
            return CapResult.Fail<(uint, RevokeHandle?, CapDescriptor)>(inspect.ErrorCode);
        }

        var descriptor = inspect.Value!;
        if (ReferenceEquals(targetTable, this))
        {
            return CapResult.Ok((attenuatedHandle, revokeHandle, descriptor));
        }

        if (!TryExportForTransfer(attenuatedHandle, out var transferred, out var exportErr) || transferred is null)
        {
            RevokeHandleSlot(attenuatedHandle);
            revokeHandle?.Revoke();
            return CapResult.Fail<(uint, RevokeHandle?, CapDescriptor)>(exportErr);
        }

        // Release the temporary attenuated slot on the source table so zero source slots leak.
        RevokeHandleSlot(attenuatedHandle);
        var targetHandle = targetTable.ImportTransferred(transferred);
        return CapResult.Ok((targetHandle, revokeHandle, descriptor));
    }

    /// <summary>
    /// Wraps a bundle of capabilities behind a single transitive Membrane, chaining any existing
    /// parent membranes so nested revocation cuts all descendants atomically in O(1).
    /// Pre-validates all handles before inserting any slot so failures leak zero slots.
    /// </summary>
    public CapResult<(uint[] WrappedHandles, RevokeHandle RevokeHandle, Membrane Membrane)> WrapInMembrane(
        ReadOnlySpan<uint> sourceHandles,
        ushort membraneTileId = 0)
    {
        lock (_gate)
        {
            // Phase 1: pre-validate ALL source handles before allocating any membrane or slots.
            var sourceSlots = new CapSlot[sourceHandles.Length];
            for (var i = 0; i < sourceHandles.Length; i++)
            {
                if (!TryGetLiveSlotLocked(sourceHandles[i], out var slot, out var err))
                {
                    return CapResult.Fail<(uint[], RevokeHandle, Membrane)>(err);
                }

                sourceSlots[i] = slot!;
            }

            var membraneId = _nextMembraneId++;
            uint? membraneActorId = null;
            if (_actorDirectory is not null)
            {
                var actorId = _nextBridgeActorId++;
                _actorDirectory.RegisterActor(actorId, membraneTileId, initialGeneration: 1);
                membraneActorId = actorId;
            }

            var rootMembrane = new Membrane(membraneId, parent: null, controller: null, _actorDirectory, membraneActorId);
            var wrapped = new uint[sourceSlots.Length];

            for (var i = 0; i < sourceSlots.Length; i++)
            {
                var slot = sourceSlots[i];
                // Chain existing parent membrane so revoking EITHER the outer parent OR the new membrane cuts this handle!
                var effectiveMembrane = slot.Membrane is null
                    ? rootMembrane
                    : new Membrane(_nextMembraneId++, parent: slot.Membrane, controller: rootMembrane);

                wrapped[i] = InsertLocked(
                    slot.Cap!,
                    slot.EffectivePerms,
                    slot.CaveatSegment,
                    slot.TokenCaveatState,
                    effectiveMembrane,
                    slot.BridgeBinding,
                    (ushort)(slot.DelegationDepth + 1),
                    isRevocable: true);
            }

            var revokeHandle = new RevokeHandle(membraneId, rootMembrane.RevokeInternal);
            return CapResult.Ok((wrapped, revokeHandle, rootMembrane));
        }
    }

    /// <summary>
    /// Authorizes an operation against a capability handle in O(1) using atomic two-phase caveat
    /// prepare/commit across all ancestor segments AND CapToken verification (both CapBridge and direct L3).
    /// Invokes external handlers strictly OUTSIDE locks; transitively wraps any returned capability in the membrane.
    /// </summary>
    public CapResult<(ReadOnlyMemory<byte> Payload, uint? ReturnedCapHandle)> AuthorizeAndInvoke(
        uint capHandle,
        CapPermissions requiredPerms,
        in CaveatEvaluationContext context,
        Func<OsCap, CapResult<CapInvocationResponse>>? localHandler = null)
    {
        OsCap cap;
        Membrane? membrane;
        CapBridgeBinding? bridge;

        lock (_gate)
        {
            if (!TryGetLiveSlotLocked(capHandle, out var slot, out var err))
            {
                return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(err);
            }

            // Standard 0x0008 InspectCap read-only query requires only Send permission.
            if (context.CommandOpcode == CapErrorCodes.InspectCapOpcode)
            {
                var inspectRes = InspectCapLocked(slot!);
                if (!inspectRes.Succeeded)
                {
                    return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(inspectRes.ErrorCode);
                }

                return CapResult.Ok<(ReadOnlyMemory<byte>, uint?)>((inspectRes.Value!.Encode(), null));
            }

            var authErr = AuthorizeSlotTwoPhaseLocked(slot!, requiredPerms, context);
            if (authErr != CapErrorCodes.None)
            {
                return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(authErr);
            }

            cap = slot!.Cap!;
            membrane = slot.Membrane;
            bridge = slot.BridgeBinding;
        }

        // Dispatch external remote/local handlers strictly OUTSIDE _gate to prevent reentrancy deadlocks.
        if (bridge is not null)
        {
            var remoteResult = bridge.RemoteTransport(new CapBridgeSendRequest(
                bridge.Token.Header.TargetFlipAddr,
                bridge.ExpectedResponderNodeId,
                bridge.Token,
                context.CommandOpcode,
                ReadOnlyMemory<byte>.Empty));

            if (!remoteResult.Succeeded)
            {
                return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(remoteResult.ErrorCode);
            }

            uint? returnedHandle = null;
            if (remoteResult.Value.ReturnedCapability is OsCap retCap)
            {
                lock (_gate)
                {
                    returnedHandle = WrapReturnedCapabilityLocked(membrane, retCap);
                }
            }

            return CapResult.Ok<(ReadOnlyMemory<byte>, uint?)>((remoteResult.Value.Payload, returnedHandle));
        }

        if (localHandler is not null)
        {
            var localResult = localHandler(cap);
            if (!localResult.Succeeded)
            {
                return CapResult.Fail<(ReadOnlyMemory<byte>, uint?)>(localResult.ErrorCode);
            }

            uint? returnedHandle = null;
            if (localResult.Value.ReturnedCapability is OsCap retCap)
            {
                lock (_gate)
                {
                    returnedHandle = WrapReturnedCapabilityLocked(membrane, retCap);
                }
            }

            return CapResult.Ok<(ReadOnlyMemory<byte>, uint?)>((localResult.Value.Payload, returnedHandle));
        }

        return CapResult.Ok<(ReadOnlyMemory<byte>, uint?)>((ReadOnlyMemory<byte>.Empty, null));
    }

    /// <summary>
    /// Fast thread-safe O(1) authorization check without invoking a handler (atomic two-phase prepare/commit).
    /// </summary>
    public ushort Authorize(uint capHandle, CapPermissions requiredPerms, in CaveatEvaluationContext context)
    {
        lock (_gate)
        {
            if (!TryGetLiveSlotLocked(capHandle, out var slot, out var err))
            {
                return err;
            }

            return AuthorizeSlotTwoPhaseLocked(slot!, requiredPerms, context);
        }
    }

    /// <summary>
    /// Standard 0x0008 InspectCap read-only introspection returning truthful, zero-secret metadata.
    /// Requires only CapPermissions.Send (or Read for L2 ReadCap).
    /// </summary>
    public CapResult<CapDescriptor> InspectCap(uint capHandle)
    {
        lock (_gate)
        {
            if (!TryGetLiveSlotLocked(capHandle, out var slot, out var err))
            {
                return CapResult.Fail<CapDescriptor>(err);
            }

            return InspectCapLocked(slot!);
        }
    }

    /// <summary>
    /// Produces a truthful, zero-secret CapDescriptor inventory of all live capabilities in this compartment.
    /// </summary>
    public ImmutableArray<CapDescriptor> ReadInventory()
    {
        lock (_gate)
        {
            var builder = ImmutableArray.CreateBuilder<CapDescriptor>(_liveCount);
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (!slot.Occupied || slot.Revoked || (slot.Membrane is not null && slot.Membrane.IsRevoked))
                {
                    continue;
                }

                if (slot.Cap is null)
                {
                    continue;
                }

                if (slot.Cap.Layer == OsCapLayer.Hardware && !IsHardwareCapLive(slot.Cap.HardwareCap))
                {
                    continue;
                }

                var allCaveats = slot.CaveatSegment is null ? [] : slot.CaveatSegment.CollectAllCaveats();
                var baseDesc = slot.Cap.ToDescriptor(slot.IsRevocable || slot.Membrane is not null, slot.DelegationDepth, allCaveats);
                builder.Add(baseDesc with { EffectivePerms = baseDesc.EffectivePerms & slot.EffectivePerms });
            }

            return builder.ToImmutable();
        }
    }

    /// <summary>
    /// Revokes a single capability handle in O(1) by bumping its slot generation.
    /// </summary>
    public bool RevokeHandleSlot(uint capHandle)
    {
        lock (_gate)
        {
            var (index, generation) = UnpackHandle(capHandle);
            if (index >= _slots.Count)
            {
                return false;
            }

            var slot = _slots[index];
            if (!slot.Occupied || slot.Generation != generation)
            {
                return false;
            }

            slot.Revoked = true;
            slot.Occupied = false;
            slot.Cap = null;
            slot.Membrane = null;
            slot.BridgeBinding = null;
            slot.CaveatSegment = null;
            slot.TokenCaveatState = null;
            slot.Generation = NextGeneration(slot.Generation);
            _freeSlots.Push(index);
            _liveCount--;
            return true;
        }
    }

    /// <summary>
    /// Revokes every capability held by this compartment (used on compartment termination).
    /// </summary>
    public void RevokeAll()
    {
        lock (_gate)
        {
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (!slot.Occupied)
                {
                    continue;
                }

                slot.Revoked = true;
                slot.Occupied = false;
                slot.Cap = null;
                slot.Membrane = null;
                slot.BridgeBinding = null;
                slot.CaveatSegment = null;
                slot.TokenCaveatState = null;
                slot.Generation = NextGeneration(slot.Generation);
                _freeSlots.Push(i);
            }

            _liveCount = 0;
        }
    }

    private static ushort AuthorizeSlotTwoPhaseLocked(
        CapSlot slot,
        CapPermissions requiredPerms,
        in CaveatEvaluationContext context)
    {
        if ((slot.EffectivePerms & requiredPerms) != requiredPerms)
        {
            return CapErrorCodes.PermissionDenied;
        }

        // Acquire cross-table CaveatEnforcementState locks in deterministic Id order so
        // capabilities transferred between parent and child compartments cannot race or deadlock.
        List<CaveatEnforcementState>? stateLocks = null;
        CaveatEnforcementState? singleState = null;
        CollectStateLocks(slot, ref singleState, ref stateLocks);

        if (stateLocks is not null)
        {
            stateLocks.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            var acquired = 0;
            try
            {
                for (var i = 0; i < stateLocks.Count; i++)
                {
                    if (i > 0 && ReferenceEquals(stateLocks[i], stateLocks[i - 1]))
                    {
                        continue;
                    }

                    stateLocks[i].SyncRoot.Enter();
                    acquired = i + 1;
                }

                return AuthorizeSlotCoreUnlocked(slot, requiredPerms, context);
            }
            finally
            {
                for (var i = acquired - 1; i >= 0; i--)
                {
                    if (i > 0 && ReferenceEquals(stateLocks[i], stateLocks[i - 1]))
                    {
                        continue;
                    }

                    stateLocks[i].SyncRoot.Exit();
                }
            }
        }

        if (singleState is not null)
        {
            lock (singleState.SyncRoot)
            {
                return AuthorizeSlotCoreUnlocked(slot, requiredPerms, context);
            }
        }

        return AuthorizeSlotCoreUnlocked(slot, requiredPerms, context);
    }

    private static void CollectStateLocks(
        CapSlot slot,
        ref CaveatEnforcementState? singleState,
        ref List<CaveatEnforcementState>? multiStates)
    {
        for (var seg = slot.CaveatSegment; seg is not null; seg = seg.Parent)
        {
            if (seg.State is not null)
            {
                AddStateLock(seg.State, ref singleState, ref multiStates);
            }
        }

        var tokenState = slot.BridgeBinding?.CaveatState ?? slot.TokenCaveatState;
        if (tokenState is not null)
        {
            AddStateLock(tokenState, ref singleState, ref multiStates);
        }
    }

    private static void AddStateLock(
        CaveatEnforcementState candidate,
        ref CaveatEnforcementState? singleState,
        ref List<CaveatEnforcementState>? multiStates)
    {
        if (multiStates is not null)
        {
            multiStates.Add(candidate);
            return;
        }

        if (singleState is null)
        {
            singleState = candidate;
            return;
        }

        if (ReferenceEquals(singleState, candidate))
        {
            return;
        }

        multiStates = new List<CaveatEnforcementState>(4) { singleState, candidate };
        singleState = null;
    }

    private static ushort AuthorizeSlotCoreUnlocked(
        CapSlot slot,
        CapPermissions requiredPerms,
        in CaveatEvaluationContext context)
    {
        List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending = null;

        // Phase 1a: Prepare ALL ancestor + local caveat segments without mutating any stateful counters.
        if (slot.CaveatSegment is not null)
        {
            var segErr = PrepareSegmentChainRecursive(slot.CaveatSegment, context, ref pending);
            if (segErr != CapErrorCodes.None)
            {
                return segErr;
            }
        }

        // Phase 1b: Verify CapToken (both CapBridge AND direct L3 OsCap.FromToken) before committing anything!
        if (slot.BridgeBinding is CapBridgeBinding bridge)
        {
            var revEpoch = bridge.CurrentRevocationEpochProvider?.Invoke() ?? 0UL;
            var verify = bridge.Token.VerifyPreparedUnlocked(
                context,
                requiredPerms,
                expectedTargetFlipAddr: bridge.Token.Header.TargetFlipAddr,
                authorizedIssuerIds: bridge.AuthorizedIssuerIds,
                currentServiceRevocationEpoch: revEpoch,
                caveatState: bridge.CaveatState,
                ref pending);
            if (!verify.Succeeded)
            {
                return verify.ErrorCode;
            }
        }
        else if (slot.Cap!.Layer == OsCapLayer.Token)
        {
            var token = slot.Cap.Token!;
            var verify = token.VerifyPreparedUnlocked(
                context,
                requiredPerms,
                expectedTargetFlipAddr: token.Header.TargetFlipAddr,
                authorizedIssuerIds: null,
                currentServiceRevocationEpoch: 0UL,
                caveatState: slot.TokenCaveatState,
                ref pending);
            if (!verify.Succeeded)
            {
                return verify.ErrorCode;
            }
        }

        // Phase 2: All checks across every ancestor segment and CapToken passed -> commit atomically!
        Caveat.CommitPreparedUnlocked(pending);
        return CapErrorCodes.None;
    }

    private static ushort PrepareSegmentChainRecursive(
        CaveatSegment segment,
        in CaveatEvaluationContext context,
        ref List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending)
    {
        if (segment.Parent is not null)
        {
            var parentErr = PrepareSegmentChainRecursive(segment.Parent, context, ref pending);
            if (parentErr != CapErrorCodes.None)
            {
                return parentErr;
            }
        }

        return Caveat.PrepareChainUnlocked(segment.Caveats, context, segment.State, ref pending);
    }

    private static CapResult<CapDescriptor> InspectCapLocked(CapSlot slot)
    {
        var cap = slot.Cap!;
        if (cap.Layer != OsCapLayer.ReadCap && (slot.EffectivePerms & CapPermissions.Send) == 0)
        {
            return CapResult.Fail<CapDescriptor>(CapErrorCodes.PermissionDenied);
        }

        var allCaveats = slot.CaveatSegment is null ? [] : slot.CaveatSegment.CollectAllCaveats();
        var baseDesc = cap.ToDescriptor(slot.IsRevocable || slot.Membrane is not null, slot.DelegationDepth, allCaveats);
        var effectivePerms = baseDesc.EffectivePerms & slot.EffectivePerms;
        return CapResult.Ok(baseDesc with { EffectivePerms = effectivePerms });
    }

    private uint WrapReturnedCapabilityLocked(Membrane? membrane, OsCap returnedCap)
    {
        var perms = returnedCap.Layer switch
        {
            OsCapLayer.Hardware => returnedCap.HardwareCap.Permissions,
            OsCapLayer.ReadCap => CapPermissions.Read,
            OsCapLayer.Token => returnedCap.Token!.Links[^1].AttenuatedPerms,
            _ => CapPermissions.None,
        };

        var tokenState = returnedCap.Layer == OsCapLayer.Token ? new CaveatEnforcementState() : null;
        return InsertLocked(
            returnedCap,
            perms,
            caveatSegment: null,
            tokenCaveatState: tokenState,
            membrane: membrane,
            bridgeBinding: null,
            delegationDepth: membrane is not null ? (ushort)1 : (ushort)0,
            isRevocable: membrane is not null || returnedCap.Layer == OsCapLayer.Token);
    }

    private uint InsertLocked(
        OsCap cap,
        CapPermissions effectivePerms,
        CaveatSegment? caveatSegment,
        CaveatEnforcementState? tokenCaveatState,
        Membrane? membrane,
        CapBridgeBinding? bridgeBinding,
        ushort delegationDepth,
        bool isRevocable)
    {
        int index;
        CapSlot slot;
        if (_freeSlots.Count > 0)
        {
            index = _freeSlots.Pop();
            slot = _slots[index];
        }
        else
        {
            index = _slots.Count;
            if (index > 0xFFFF)
            {
                throw new InvalidOperationException("CapabilityTable exceeded maximum 65536 slots per compartment.");
            }

            slot = new CapSlot();
            _slots.Add(slot);
        }

        slot.Occupied = true;
        slot.Revoked = false;
        slot.Cap = cap;
        slot.EffectivePerms = effectivePerms;
        slot.CaveatSegment = caveatSegment;
        slot.TokenCaveatState = tokenCaveatState;
        slot.Membrane = membrane;
        slot.BridgeBinding = bridgeBinding;
        slot.DelegationDepth = delegationDepth;
        slot.IsRevocable = isRevocable;
        _liveCount++;

        return PackHandle(index, slot.Generation);
    }

    private bool TryGetLiveSlotLocked(uint capHandle, out CapSlot? slot, out ushort errorCode)
    {
        var (index, generation) = UnpackHandle(capHandle);
        if (index >= _slots.Count)
        {
            slot = null;
            errorCode = CapErrorCodes.Revoked;
            return false;
        }

        var candidate = _slots[index];
        if (!candidate.Occupied || candidate.Revoked || candidate.Generation != generation || candidate.Cap is null)
        {
            slot = null;
            errorCode = CapErrorCodes.Revoked;
            return false;
        }

        if (candidate.Membrane is not null && candidate.Membrane.IsRevoked)
        {
            slot = null;
            errorCode = CapErrorCodes.Revoked;
            return false;
        }

        if (candidate.Cap.Layer == OsCapLayer.Hardware && !IsHardwareCapLive(candidate.Cap.HardwareCap))
        {
            slot = null;
            errorCode = CapErrorCodes.Revoked;
            return false;
        }

        slot = candidate;
        errorCode = CapErrorCodes.None;
        return true;
    }

    private bool IsHardwareCapLive(CapabilityToken hwCap)
    {
        if (!hwCap.IsCapabilityTagged)
        {
            return false;
        }

        if (_actorDirectory is null)
        {
            return true;
        }

        return _actorDirectory.IsCapabilityValid(hwCap.TargetActorId, hwCap.Generation);
    }

    private static bool HasStatefulCaveat(ImmutableArray<Caveat> caveats)
    {
        for (var i = 0; i < caveats.Length; i++)
        {
            if (caveats[i].Kind is CaveatKind.MaxUses or CaveatKind.RateLimit or CaveatKind.QuotaBytes or CaveatKind.BudgetCap)
            {
                return true;
            }
        }

        return false;
    }

    // Handle packing: lower 16 bits = slot index (0..65535), upper 16 bits = generation (1..65535).
    private static uint PackHandle(int index, uint generation) =>
        ((generation & 0xFFFFu) << 16) | ((uint)index & 0xFFFFu);

    private static (int Index, uint Generation) UnpackHandle(uint handle) =>
        ((int)(handle & 0xFFFFu), (handle >> 16) & 0xFFFFu);

    private static uint NextGeneration(uint current)
    {
        var next = (current + 1) & 0xFFFFu;
        return next == 0 ? 1u : next;
    }
}
