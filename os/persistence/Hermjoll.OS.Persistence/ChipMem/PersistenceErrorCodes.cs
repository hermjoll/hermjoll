using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Persistence.ChipMem;

/// <summary>
/// Standardized orthogonal persistence error codes per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 4 (0x82C0..0x82FF).
/// </summary>
public static class PersistenceErrorCodes
{
    public const ushort None = 0x0000;

    public const ushort RegionFaultFailed = 0x82C0;
    public const ushort CheckpointCorrupted = 0x82C1;
    public const ushort DeltaLogCorrupted = 0x82C2;
    public const ushort StorageQuotaExceeded = 0x82C3;
    public const ushort ForkConflict = 0x82C4;
    public const ushort UnknownCheckpoint = 0x82C5;
}

/// <summary>
/// Standardized PersistenceManager actor ABI command opcodes per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 4.
/// </summary>
public static class PersistenceCommandIds
{
    public const ulong TriggerCheckpoint = 0x0300;
    public const ulong CreateWorkspaceBarrier = 0x0301;
    public const ulong ListCheckpointHistory = 0x0302;
    public const ulong RestoreCheckpoint = 0x0303;
    public const ulong SetPinClass = 0x0304;
    public const ulong QueryTierStats = 0x0305;
    public const ulong RunGarbageCollect = 0x0306;
}

/// <summary>
/// Target scope of a minted PersistenceManager actor capability.
/// </summary>
public enum PersistenceCapScope
{
    None = 0,
    Compartment = 1,
    Workspace = 2,
    Admin = 3,
}

/// <summary>
/// Unforgeable, revocable, attenuatable capability authorizing PersistenceManager actor ABI commands
/// (persist_cap, workspace_persist_cap, persist_admin_cap per SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 4).
/// </summary>
public readonly record struct PersistenceCapability(
    ulong CapId,
    PersistenceCapScope Scope,
    ulong ScopeId,
    uint Generation,
    CapPermissions Permissions);

/// <summary>
/// Storage residency and pinning tier policy for a compartment region (T0..T3).
/// </summary>
public enum PinClass
{
    HotChip = 0,
    WarmRam = 1,
    DurableDisk = 2,
    ReplicatedNet = 3,
}

/// <summary>
/// Crash phase targeted by deterministic power-cut fault injection (SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE Section 5).
/// </summary>
public enum PowerCutPhase
{
    None = 0,
    Phase1RegionWrite = 1,
    Phase2SignedRootCommit = 2,
    DeltaJournalAppend = 3,
}

/// <summary>
/// Deterministic fault-injection hooks for crash-consistency, T2 bit-flip self-healing, and T0 SRAM pressure testing.
/// </summary>
public interface IPersistenceFaultInjector
{
    /// <summary>
    /// Returns true to halt an active persistence write abruptly at the specified power-cut phase.
    /// </summary>
    bool InjectPowerCut(PowerCutPhase phase);

    /// <summary>
    /// Returns true if a synthetic single-bit corruption should be injected for the specified T2 block hash.
    /// </summary>
    bool InjectT2BitFlip(ContentHash blockHash);

    /// <summary>
    /// Returns the effective T0 max_node_slots limit under optional synthetic SRAM pressure.
    /// </summary>
    uint InjectT0SramPressure(uint maxSlots);
}

/// <summary>
/// No-op default persistence fault injector.
/// </summary>
public sealed class NullPersistenceFaultInjector : IPersistenceFaultInjector
{
    public static NullPersistenceFaultInjector Instance { get; } = new();

    public bool InjectPowerCut(PowerCutPhase phase) => false;

    public bool InjectT2BitFlip(ContentHash blockHash) => false;

    public uint InjectT0SramPressure(uint maxSlots) => maxSlots;
}

/// <summary>
/// Scriptable deterministic fault injector supporting one-shot or repeatable power cuts,
/// targeted T2 bit flips, and synthetic T0 SRAM slot caps.
/// </summary>
public sealed class ScriptedPersistenceFaultInjector : IPersistenceFaultInjector
{
    private readonly Lock _gate = new();
    private readonly HashSet<ContentHash> _bitFlipTargets = [];
    private PowerCutPhase _armedPowerCutPhase;
    private int _powerCutCountdown;
    private int _remainingPowerCuts;
    private uint? _forcedT0MaxSlots;

    public void ArmPowerCut(PowerCutPhase phase, int skipCount = 0, int triggerCount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skipCount);
        ArgumentOutOfRangeException.ThrowIfNegative(triggerCount);

        lock (_gate)
        {
            _armedPowerCutPhase = phase;
            _powerCutCountdown = skipCount;
            _remainingPowerCuts = triggerCount;
        }
    }

    public void ClearPowerCut()
    {
        lock (_gate)
        {
            _armedPowerCutPhase = PowerCutPhase.None;
            _powerCutCountdown = 0;
            _remainingPowerCuts = 0;
        }
    }

    public void ArmT2BitFlip(ContentHash blockHash)
    {
        lock (_gate)
        {
            _bitFlipTargets.Add(blockHash);
        }
    }

    public void ClearT2BitFlips()
    {
        lock (_gate)
        {
            _bitFlipTargets.Clear();
        }
    }

    public void SetT0SramPressure(uint? maxSlots)
    {
        lock (_gate)
        {
            _forcedT0MaxSlots = maxSlots;
        }
    }

    public bool InjectPowerCut(PowerCutPhase phase)
    {
        if (phase == PowerCutPhase.None)
        {
            return false;
        }

        lock (_gate)
        {
            if (_armedPowerCutPhase != phase || _remainingPowerCuts <= 0)
            {
                return false;
            }

            if (_powerCutCountdown > 0)
            {
                _powerCutCountdown--;
                return false;
            }

            _remainingPowerCuts--;
            if (_remainingPowerCuts == 0)
            {
                _armedPowerCutPhase = PowerCutPhase.None;
            }

            return true;
        }
    }

    public bool InjectT2BitFlip(ContentHash blockHash)
    {
        lock (_gate)
        {
            return _bitFlipTargets.Remove(blockHash);
        }
    }

    public uint InjectT0SramPressure(uint maxSlots)
    {
        lock (_gate)
        {
            return _forcedT0MaxSlots is uint cap ? Math.Min(maxSlots, cap) : maxSlots;
        }
    }
}

/// <summary>
/// Allocation-free result for persistence operations returning no payload.
/// </summary>
public readonly record struct PersistenceResult(bool Succeeded, ushort ErrorCode)
{
    public static PersistenceResult Ok() => new(true, PersistenceErrorCodes.None);

    public static PersistenceResult Fail(ushort errorCode) => new(false, errorCode);

    public static PersistenceResult<T> Ok<T>(T value) => new(true, PersistenceErrorCodes.None, value);

    public static PersistenceResult<T> Fail<T>(ushort errorCode) => new(false, errorCode, default);
}

/// <summary>
/// Allocation-free result for persistence operations returning a typed value.
/// </summary>
public readonly record struct PersistenceResult<T>(bool Succeeded, ushort ErrorCode, T? Value);
