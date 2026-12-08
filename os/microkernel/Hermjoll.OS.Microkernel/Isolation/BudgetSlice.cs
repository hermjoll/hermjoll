using System.Buffers.Binary;
using System.Numerics;
using Hermjoll.OS.Microkernel.Boot;

namespace Hermjoll.OS.Microkernel.Isolation;

/// <summary>
/// Soft scheduling priority classes ordered strictly from highest (0) to lowest (2).
/// Monotonic attenuation: child.PriorityClass >= parent.PriorityClass.
/// </summary>
public enum PriorityClass
{
    RealtimeUi = 0,
    Interactive = 1,
    Background = 2,
}

/// <summary>
/// Tile affinity placement policy honoring Verdandi @together/@spread/@pin hints.
/// </summary>
public enum TilePlacement
{
    AutoSpread = 0,
    PinTile = 1,
    TileMask = 2,
}

/// <summary>
/// Fixed 40-byte little-endian hierarchical scheduling and resource budget slice
/// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 3.1).
/// </summary>
public readonly record struct BudgetSlice(
    ulong StepsPerEpoch,
    uint MaxNodeSlots,
    ulong MaxBufferBytes,
    uint MaxActors,
    uint MaxMailboxMsgs,
    PriorityClass PriorityClass,
    TilePlacement TilePlacement,
    ulong TileMask = 0,
    ushort Reserved = 0)
{
    public const int ByteSize = 40;
    public const ulong DefaultMinStepsPerEpoch = 1024;

    public ulong EffectiveStepsPerEpoch => StepsPerEpoch == 0 ? DefaultMinStepsPerEpoch : StepsPerEpoch;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"BudgetSlice requires at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[0..8], StepsPerEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], MaxNodeSlots);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[12..20], MaxBufferBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], MaxActors);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..28], MaxMailboxMsgs);
        destination[28] = checked((byte)PriorityClass);
        destination[29] = checked((byte)TilePlacement);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..32], Reserved);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[32..40], TileMask);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryReadFrom(
        ReadOnlySpan<byte> source,
        out BudgetSlice slice,
        out ushort errorCode)
    {
        if (source.Length < ByteSize)
        {
            slice = default;
            errorCode = KernelErrorCodes.InvalidBudget;
            return false;
        }

        var stepsPerEpoch = BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]);
        var maxNodeSlots = BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]);
        var maxBufferBytes = BinaryPrimitives.ReadUInt64LittleEndian(source[12..20]);
        var maxActors = BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]);
        var maxMailboxMsgs = BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]);
        var rawPriority = source[28];
        var rawPlacement = source[29];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(source[30..32]);
        var tileMask = BinaryPrimitives.ReadUInt64LittleEndian(source[32..40]);

        if (rawPriority > (byte)PriorityClass.Background
            || rawPlacement > (byte)TilePlacement.TileMask
            || reserved != 0)
        {
            slice = default;
            errorCode = KernelErrorCodes.InvalidBudget;
            return false;
        }

        slice = new BudgetSlice(
            stepsPerEpoch,
            maxNodeSlots,
            maxBufferBytes,
            maxActors,
            maxMailboxMsgs,
            (PriorityClass)rawPriority,
            (TilePlacement)rawPlacement,
            tileMask,
            reserved);
        errorCode = KernelErrorCodes.None;
        return true;
    }

    public static ulong ComputeAllTilesMask(int chipTileCount)
    {
        if (chipTileCount <= 0)
        {
            return 1UL;
        }

        return chipTileCount >= 64 ? ulong.MaxValue : (1UL << chipTileCount) - 1UL;
    }

    public ulong ResolveEffectiveTileMask(int chipTileCount)
    {
        var allMask = ComputeAllTilesMask(chipTileCount);
        return TileMask == 0 ? allMask : TileMask;
    }

    /// <summary>
    /// Validates structural fields, strict monotonic priority & tile-mask attenuation, and
    /// parent headroom conservation before carving a child slice out of a parent compartment.
    /// </summary>
    public static ushort ValidateCarveOut(
        in BudgetSlice parentTotal,
        in BudgetSlice parentAvailable,
        in BudgetSlice childRequested,
        int chipTileCount,
        out BudgetSlice normalizedChild)
    {
        normalizedChild = default;

        if (childRequested.Reserved != 0
            || childRequested.PriorityClass is < PriorityClass.RealtimeUi or > PriorityClass.Background
            || childRequested.TilePlacement is < TilePlacement.AutoSpread or > TilePlacement.TileMask)
        {
            return KernelErrorCodes.InvalidBudget;
        }

        // Strict monotonic priority: child priority class must be >= parent priority class (numeric 0 = highest).
        if (childRequested.PriorityClass < parentTotal.PriorityClass)
        {
            return KernelErrorCodes.InvalidBudget;
        }

        var allChipMask = ComputeAllTilesMask(chipTileCount);
        var parentMask = parentTotal.ResolveEffectiveTileMask(chipTileCount);

        ulong effectiveChildMask;
        if (childRequested.TileMask == 0)
        {
            // Inherit parent's tile mask so a child can never implicitly widen beyond parent bounds.
            effectiveChildMask = parentTotal.TileMask == 0 ? 0UL : parentMask;
        }
        else
        {
            // Explicit tile mask must reference valid chip tiles and be a strict subset of parent's allowed tiles.
            if ((childRequested.TileMask & ~allChipMask) != 0 || (childRequested.TileMask & ~parentMask) != 0)
            {
                return KernelErrorCodes.InvalidBudget;
            }

            effectiveChildMask = childRequested.TileMask;
        }

        if (childRequested.TilePlacement == TilePlacement.PinTile)
        {
            var resolved = effectiveChildMask == 0 ? allChipMask : effectiveChildMask;
            if (BitOperations.PopCount(resolved) != 1)
            {
                return KernelErrorCodes.InvalidBudget;
            }
        }

        var requiredSteps = childRequested.EffectiveStepsPerEpoch;
        if (requiredSteps > parentAvailable.StepsPerEpoch
            || childRequested.MaxNodeSlots > parentAvailable.MaxNodeSlots
            || childRequested.MaxBufferBytes > parentAvailable.MaxBufferBytes
            || childRequested.MaxActors > parentAvailable.MaxActors)
        {
            return KernelErrorCodes.QuotaExceeded;
        }

        normalizedChild = new BudgetSlice(
            requiredSteps,
            childRequested.MaxNodeSlots,
            childRequested.MaxBufferBytes,
            childRequested.MaxActors,
            childRequested.MaxMailboxMsgs == 0 ? Math.Max(1u, parentTotal.MaxMailboxMsgs) : childRequested.MaxMailboxMsgs,
            childRequested.PriorityClass,
            childRequested.TilePlacement,
            effectiveChildMask,
            Reserved: 0);
        return KernelErrorCodes.None;
    }
}

/// <summary>
/// Enforces exact conservation invariant: AllocatedToChildren + Available == Total.
/// </summary>
public sealed class BudgetAccounting
{
    public BudgetAccounting(BudgetSlice total)
    {
        var normalized = total with { StepsPerEpoch = total.EffectiveStepsPerEpoch };
        Total = normalized;
        Available = normalized;
    }

    public BudgetSlice Total { get; private set; }

    public BudgetSlice Available { get; private set; }

    /// <summary>
    /// Headroom available to carve out to children or grow a child without violating
    /// LocalUsed + AllocatedToChildren &lt;= Total for node slots, buffer bytes, and actors.
    /// </summary>
    public BudgetSlice UncommittedAvailable => Available with
    {
        MaxNodeSlots = Available.MaxNodeSlots > LocalUsedNodeSlots ? Available.MaxNodeSlots - LocalUsedNodeSlots : 0u,
        MaxBufferBytes = Available.MaxBufferBytes > LocalUsedBufferBytes ? Available.MaxBufferBytes - LocalUsedBufferBytes : 0UL,
        MaxActors = Available.MaxActors > LocalUsedActors ? Available.MaxActors - LocalUsedActors : 0u,
    };

    public ulong AllocatedChildSteps { get; private set; }

    public uint AllocatedChildNodeSlots { get; private set; }

    public ulong AllocatedChildBufferBytes { get; private set; }

    public uint AllocatedChildActors { get; private set; }

    public uint LocalUsedNodeSlots { get; set; }

    public ulong LocalUsedBufferBytes { get; set; }

    public uint LocalUsedActors { get; set; }

    public ulong EpochStepsRemaining { get; set; }

    public void CarveOut(in BudgetSlice child)
    {
        var steps = child.EffectiveStepsPerEpoch;
        Available = Available with
        {
            StepsPerEpoch = checked(Available.StepsPerEpoch - steps),
            MaxNodeSlots = checked(Available.MaxNodeSlots - child.MaxNodeSlots),
            MaxBufferBytes = checked(Available.MaxBufferBytes - child.MaxBufferBytes),
            MaxActors = checked(Available.MaxActors - child.MaxActors),
        };

        AllocatedChildSteps = checked(AllocatedChildSteps + steps);
        AllocatedChildNodeSlots = checked(AllocatedChildNodeSlots + child.MaxNodeSlots);
        AllocatedChildBufferBytes = checked(AllocatedChildBufferBytes + child.MaxBufferBytes);
        AllocatedChildActors = checked(AllocatedChildActors + child.MaxActors);

        if (EpochStepsRemaining > Available.StepsPerEpoch)
        {
            EpochStepsRemaining = Available.StepsPerEpoch;
        }
    }

    public void Reclaim(in BudgetSlice child)
    {
        var steps = child.EffectiveStepsPerEpoch;
        Available = Available with
        {
            StepsPerEpoch = checked(Available.StepsPerEpoch + steps),
            MaxNodeSlots = checked(Available.MaxNodeSlots + child.MaxNodeSlots),
            MaxBufferBytes = checked(Available.MaxBufferBytes + child.MaxBufferBytes),
            MaxActors = checked(Available.MaxActors + child.MaxActors),
        };

        AllocatedChildSteps = checked(AllocatedChildSteps - steps);
        AllocatedChildNodeSlots = checked(AllocatedChildNodeSlots - child.MaxNodeSlots);
        AllocatedChildBufferBytes = checked(AllocatedChildBufferBytes - child.MaxBufferBytes);
        AllocatedChildActors = checked(AllocatedChildActors - child.MaxActors);
    }

    /// <summary>
    /// Updates this compartment's total budget while preserving exact conservation against parent's
    /// uncommitted headroom (Available - LocalUsed).
    /// </summary>
    public ushort TryResize(in BudgetSlice newNormalizedTotal, BudgetAccounting parentAccounting)
    {
        ArgumentNullException.ThrowIfNull(parentAccounting);

        // Cannot shrink below what is already carved to children or locally consumed.
        if (newNormalizedTotal.StepsPerEpoch < AllocatedChildSteps
            || newNormalizedTotal.MaxNodeSlots < checked(AllocatedChildNodeSlots + LocalUsedNodeSlots)
            || newNormalizedTotal.MaxBufferBytes < checked(AllocatedChildBufferBytes + LocalUsedBufferBytes)
            || newNormalizedTotal.MaxActors < checked(AllocatedChildActors + LocalUsedActors))
        {
            return KernelErrorCodes.InvalidBudget;
        }

        var oldTotal = Total;
        var parentUncommitted = parentAccounting.UncommittedAvailable;

        // Check parent uncommitted headroom for any growth deltas.
        if (newNormalizedTotal.StepsPerEpoch > oldTotal.StepsPerEpoch
            && newNormalizedTotal.StepsPerEpoch - oldTotal.StepsPerEpoch > parentUncommitted.StepsPerEpoch)
        {
            return KernelErrorCodes.QuotaExceeded;
        }

        if (newNormalizedTotal.MaxNodeSlots > oldTotal.MaxNodeSlots
            && newNormalizedTotal.MaxNodeSlots - oldTotal.MaxNodeSlots > parentUncommitted.MaxNodeSlots)
        {
            return KernelErrorCodes.QuotaExceeded;
        }

        if (newNormalizedTotal.MaxBufferBytes > oldTotal.MaxBufferBytes
            && newNormalizedTotal.MaxBufferBytes - oldTotal.MaxBufferBytes > parentUncommitted.MaxBufferBytes)
        {
            return KernelErrorCodes.QuotaExceeded;
        }

        if (newNormalizedTotal.MaxActors > oldTotal.MaxActors
            && newNormalizedTotal.MaxActors - oldTotal.MaxActors > parentUncommitted.MaxActors)
        {
            return KernelErrorCodes.QuotaExceeded;
        }

        // Apply atomic transfer with parent.
        parentAccounting.Reclaim(oldTotal);
        parentAccounting.CarveOut(newNormalizedTotal);

        Total = newNormalizedTotal;
        Available = newNormalizedTotal with
        {
            StepsPerEpoch = checked(newNormalizedTotal.StepsPerEpoch - AllocatedChildSteps),
            MaxNodeSlots = checked(newNormalizedTotal.MaxNodeSlots - AllocatedChildNodeSlots),
            MaxBufferBytes = checked(newNormalizedTotal.MaxBufferBytes - AllocatedChildBufferBytes),
            MaxActors = checked(newNormalizedTotal.MaxActors - AllocatedChildActors),
        };

        if (EpochStepsRemaining > Available.StepsPerEpoch)
        {
            EpochStepsRemaining = Available.StepsPerEpoch;
        }

        return KernelErrorCodes.None;
    }

    public bool CheckConservation() =>
        checked(AllocatedChildSteps + Available.StepsPerEpoch) == Total.StepsPerEpoch
        && checked(AllocatedChildNodeSlots + Available.MaxNodeSlots) == Total.MaxNodeSlots
        && checked(AllocatedChildBufferBytes + Available.MaxBufferBytes) == Total.MaxBufferBytes
        && checked(AllocatedChildActors + Available.MaxActors) == Total.MaxActors
        && LocalUsedNodeSlots <= Available.MaxNodeSlots
        && LocalUsedBufferBytes <= Available.MaxBufferBytes
        && LocalUsedActors <= Available.MaxActors
        && EpochStepsRemaining <= Available.StepsPerEpoch;
}
