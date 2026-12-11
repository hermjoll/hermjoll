using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.Tcb;

/// <summary>
/// Privileged Tier-0 hardware control commands accepted by <see cref="TcbControlEdgeActor"/>.
/// </summary>
public enum TcbControlCommand
{
    None = 0,
    SpawnActor = 1,
    RevokeGeneration = 2,
    FreezeResumeRegion = 3,
    HotSwap = 4,
}

/// <summary>
/// Record of an actor spawned through <c>@tcb_spawn_actor</c> -> <see cref="TcbControlEdgeActor"/>.
/// </summary>
public readonly record struct TcbSpawnedActorRecord(
    uint ActorId,
    uint BundleId,
    ushort TileId,
    byte RegionId);

/// <summary>
/// Dedicated hardware TCB control edge-tile actor registered by <see cref="NativeBootRom"/> on Tile <c>(0, 0)</c>.
/// Authenticates every privileged TCB trampoline (<c>@tcb_spawn_actor</c>, <c>@tcb_revoke_generation</c>,
/// <c>@tcb_freeze_resume_region</c>, <c>@tcb_hot_swap</c>) via hardware-tagged <c>CAP</c> delivery
/// (<see cref="NodeSlot.CapTagBit"/> + live actor generation + <see cref="CapPermissions.Send"/> +
/// <see cref="CapPermissions.Admin"/>) and executes real chip-level state transitions on <see cref="ChipSimulator"/>.
/// Plain <c>u64</c> integers and non-Admin capabilities fail closed.
/// </summary>
public sealed class TcbControlEdgeActor : IEdgeTileActor
{
    /// <summary>
    /// Reserved silicon TCB control actor ID outside the peripheral range (<c>2..65535</c>)
    /// and never exposed through <c>DeviceDirectory</c>.
    /// </summary>
    public const uint ControlActorId = 0xFFFF_0001u;

    public const ushort ErrPermissionDenied = 0x8200;

    private readonly Lock _sync = new();
    private readonly ChipSimulator _simulator;
    private readonly Dictionary<uint, TcbSpawnedActorRecord> _spawnedActors = [];
    private readonly HashSet<byte> _frozenRegions = [];
    private uint _nextActorId = 100_000u;
    private byte _activeTcbSlot;
    private uint _hotSwapCount;

    public TcbControlEdgeActor(ChipSimulator simulator, ushort edgeTileId = 0)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        _simulator = simulator;
        EdgeTileId = edgeTileId;
    }

    public uint ActorId => ControlActorId;

    public ushort EdgeTileId { get; }

    public string Name => "TcbControl";

    public byte ActiveTcbSlot
    {
        get
        {
            lock (_sync)
            {
                return _activeTcbSlot;
            }
        }
    }

    public uint HotSwapCount
    {
        get
        {
            lock (_sync)
            {
                return _hotSwapCount;
            }
        }
    }

    public bool IsRegionFrozen(byte regionId)
    {
        lock (_sync)
        {
            return _frozenRegions.Contains(regionId);
        }
    }

    public bool TryGetSpawnedActor(uint actorId, out TcbSpawnedActorRecord record)
    {
        lock (_sync)
        {
            return _spawnedActors.TryGetValue(actorId, out record);
        }
    }

    /// <summary>
    /// Attaches a <see cref="TcbControlEdgeActor"/> to <paramref name="simulator"/> if not already registered,
    /// returning the chip's active control actor instance.
    /// </summary>
    public static TcbControlEdgeActor AttachOrGet(ChipSimulator simulator, ushort edgeTileId = 0)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        if (simulator.Actors.TryGetActor(ControlActorId, out var existing)
            && existing?.EdgeActor is TcbControlEdgeActor existingControl)
        {
            return existingControl;
        }

        var control = new TcbControlEdgeActor(simulator, edgeTileId);
        simulator.RegisterEdgeActor(control, initialGeneration: 1);
        return control;
    }

    /// <summary>
    /// Allocates a hardware-tagged boot <c>TcbControlCap</c> on <paramref name="tileId"/>.
    /// Intended strictly for hardware Boot ROM reset (<see cref="NativeBootRom"/>) and root microkernel bring-up.
    /// </summary>
    public int CreateBootControlCapability(
        ushort tileId = 0,
        CapPermissions permissions = CapPermissions.Send | CapPermissions.Admin | CapPermissions.Attenuate,
        byte regionId = 0) =>
        _simulator.CreateBootCapability(tileId, ControlActorId, permissions, regionId);

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        if (!TryAuthenticateAdminControlCap(request.CapabilityPermissions))
        {
            return EdgeIoResponse.Fail(ErrPermissionDenied);
        }

        if (request.CommandOrTag > (ulong)TcbControlCommand.HotSwap)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        switch ((TcbControlCommand)request.CommandOrTag)
        {
            case TcbControlCommand.SpawnActor:
                return HandleSpawnActor(request.Argument);

            case TcbControlCommand.RevokeGeneration:
                return HandleRevokeGeneration(request.Argument);

            case TcbControlCommand.FreezeResumeRegion:
                return HandleFreezeResumeRegion(request.Argument);

            case TcbControlCommand.HotSwap:
                return HandleHotSwap(request.Argument);

            default:
                return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }
    }

    private bool TryAuthenticateAdminControlCap(CapPermissions authoritativePerms)
    {
        const CapPermissions required = CapPermissions.Send | CapPermissions.Admin;
        if ((authoritativePerms & required) != required)
        {
            return false;
        }

        return _simulator.Actors.TryGetActor(ControlActorId, out var entry)
            && entry is not null
            && entry.IsAlive;
    }

    private EdgeIoResponse HandleSpawnActor(ulong packedArg)
    {
        var bundleId = (uint)(packedArg & 0xFFFF_FFFFUL);
        var tileId = (ushort)((packedArg >> 32) & 0xFFFFUL);
        var regionId = (byte)((packedArg >> 48) & 0xFFUL);
        if ((packedArg >> 56) != 0)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        if (tileId >= _simulator.TileCount || bundleId >= (uint)_simulator.Bundles.BundleCount)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        lock (_sync)
        {
            while (_simulator.Actors.TryGetActor(_nextActorId, out _))
            {
                if (_nextActorId == uint.MaxValue)
                {
                    return EdgeIoResponse.Fail(ErrCodes.Overflow);
                }

                _nextActorId++;
            }

            var actorId = _nextActorId++;
            _simulator.RegisterActor(actorId, tileId, initialGeneration: 1);
            _spawnedActors[actorId] = new TcbSpawnedActorRecord(actorId, bundleId, tileId, regionId);
            return EdgeIoResponse.OkScalar(actorId);
        }
    }

    private EdgeIoResponse HandleRevokeGeneration(ulong targetActorRaw)
    {
        if (targetActorRaw > uint.MaxValue)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        var targetActorId = (uint)targetActorRaw;
        if (targetActorId == ControlActorId)
        {
            return EdgeIoResponse.Fail(ErrPermissionDenied);
        }

        if (!_simulator.Actors.TryGetActor(targetActorId, out var entry) || entry is null || !entry.IsAlive)
        {
            return EdgeIoResponse.Fail(ErrCodes.Revoked);
        }

        if (entry.Generation == uint.MaxValue)
        {
            _simulator.TerminateActor(targetActorId);
            return EdgeIoResponse.Fail(ErrCodes.Overflow);
        }

        if (!_simulator.RevokeActorCapabilities(targetActorId))
        {
            return EdgeIoResponse.Fail(ErrCodes.Revoked);
        }

        return EdgeIoResponse.OkScalar(entry.Generation);
    }

    private EdgeIoResponse HandleFreezeResumeRegion(ulong packedArg)
    {
        if ((packedArg >> 16) != 0)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        var regionId = (byte)((packedArg >> 8) & 0xFFUL);
        var freezeFlag = (byte)(packedArg & 0xFFUL);
        if (regionId == 0 || freezeFlag > 1)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        lock (_sync)
        {
            if (freezeFlag == 1)
            {
                _frozenRegions.Add(regionId);
            }
            else
            {
                _frozenRegions.Remove(regionId);
            }

            return EdgeIoResponse.OkScalar(((ulong)regionId << 8) | freezeFlag);
        }
    }

    private EdgeIoResponse HandleHotSwap(ulong packedArg)
    {
        if ((packedArg >> 16) != 0)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        var expectedSlot = (byte)((packedArg >> 8) & 0xFFUL);
        var previewOk = (byte)(packedArg & 0xFFUL);
        if (expectedSlot > 1 || previewOk != 1)
        {
            return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }

        lock (_sync)
        {
            if (expectedSlot != _activeTcbSlot)
            {
                return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
            }

            _activeTcbSlot ^= 1;
            _hotSwapCount++;
            return EdgeIoResponse.OkScalar(((ulong)_activeTcbSlot << 8) | 1UL);
        }
    }
}
