using System.Buffers.Binary;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

/// <summary>
/// Exclusive ownership state of a linear DMA <see cref="BufferCap"/> region.
/// </summary>
public enum BufferOwnership
{
    ComputeOwned = 0,
    DeviceOwned = 1,
    Freed = 2,
}

/// <summary>
/// Linear capability handle referencing a contiguous, 64-byte-aligned off-chip/DMA buffer region.
/// </summary>
public readonly record struct BufferCap(
    uint BufferId,
    uint Generation,
    ulong ByteLength,
    uint Alignment,
    CapPermissions Permissions,
    uint OwnerActorId)
{
    public const int ByteSize = 32;
    public const uint RequiredAlignment = 64;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"BufferCap requires at least {ByteSize} bytes.", nameof(destination));
        }

        destination[..ByteSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], BufferId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..16], ByteLength);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], Alignment);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[20..22], (ushort)Permissions);
        // Bytes 22..24 reserved.
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..28], OwnerActorId);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryReadFrom(ReadOnlySpan<byte> source, out BufferCap cap)
    {
        if (source.Length < ByteSize)
        {
            cap = default;
            return false;
        }

        var bufferId = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var generation = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var byteLength = BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]);
        var alignment = BinaryPrimitives.ReadUInt32LittleEndian(source[16..20]);
        var perms = (CapPermissions)BinaryPrimitives.ReadUInt16LittleEndian(source[20..22]);
        var ownerActorId = BinaryPrimitives.ReadUInt32LittleEndian(source[24..28]);

        cap = new BufferCap(bufferId, generation, byteLength, alignment, perms, ownerActorId);
        return true;
    }
}

/// <summary>
/// Hardware memory-controller backing table enforcing 64-byte alignment, generation-based revocation,
/// exclusive compute/device ownership handoff, bounds-checked EXT_MEM spans, and clean reclamation.
/// </summary>
public sealed class BufferCapTable : IBufferCapMemoryBackend
{
    private sealed class BufferEntry
    {
        public BufferEntry(uint bufferId, uint generation, byte[] data, CapPermissions permissions, uint ownerActorId)
        {
            BufferId = bufferId;
            Generation = generation;
            Data = data;
            ByteLength = (ulong)data.Length;
            Permissions = permissions;
            OwnerActorId = ownerActorId;
            Ownership = BufferOwnership.ComputeOwned;
        }

        public uint BufferId { get; }

        public uint Generation { get; set; }

        public byte[]? Data { get; set; }

        public ulong ByteLength { get; }

        public CapPermissions Permissions { get; set; }

        public uint OwnerActorId { get; }

        public BufferOwnership Ownership { get; set; }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<uint, BufferEntry> _entries = [];
    private readonly Dictionary<uint, ulong> _allocatedBytesByDevice = [];
    private readonly Dictionary<uint, HashSet<uint>> _buffersByDevice = [];
    private uint _nextBufferId = 1;
    private int _liveBufferCount;
    private ulong _totalAllocatedBytes;

    public int LiveBufferCount
    {
        get
        {
            lock (_sync)
            {
                return _liveBufferCount;
            }
        }
    }

    public ulong TotalAllocatedBytes
    {
        get
        {
            lock (_sync)
            {
                return _totalAllocatedBytes;
            }
        }
    }

    public ulong GetDeviceAllocatedBytes(uint ownerActorId)
    {
        lock (_sync)
        {
            return _allocatedBytesByDevice.TryGetValue(ownerActorId, out var bytes) ? bytes : 0UL;
        }
    }

    public static ulong AlignUp64(ulong byteLength)
    {
        if (byteLength == 0)
        {
            return 0;
        }

        var rem = byteLength & 63UL;
        return rem == 0 ? byteLength : checked(byteLength + (64UL - rem));
    }

    /// <summary>
    /// Allocates a zero-initialized, 64-byte-aligned buffer region within <paramref name="maxDeviceBytes"/>.
    /// </summary>
    public bool TryAllocate(
        uint ownerActorId,
        ulong requestedBytes,
        CapPermissions permissions,
        ulong maxDeviceBytes,
        out BufferCap cap,
        out ushort errorCode)
    {
        if (requestedBytes == 0 || requestedBytes > int.MaxValue - 64UL)
        {
            cap = default;
            errorCode = HardwareErrorCodes.InvalidArgument;
            return false;
        }

        lock (_sync)
        {
            var alignedLength = AlignUp64(requestedBytes);
            var currentDeviceBytes = _allocatedBytesByDevice.TryGetValue(ownerActorId, out var existingBytes) ? existingBytes : 0UL;
            if (maxDeviceBytes > 0 && (alignedLength > maxDeviceBytes || currentDeviceBytes > maxDeviceBytes - alignedLength))
            {
                cap = default;
                errorCode = HardwareErrorCodes.OutOfDeviceMemory;
                return false;
            }

            var bufferId = _nextBufferId++;
            var data = new byte[(int)alignedLength];
            var effectivePerms = permissions & (CapPermissions.Read | CapPermissions.Write);
            var entry = new BufferEntry(bufferId, generation: 1, data, effectivePerms, ownerActorId);

            _entries[bufferId] = entry;
            _allocatedBytesByDevice[ownerActorId] = currentDeviceBytes + alignedLength;
            if (!_buffersByDevice.TryGetValue(ownerActorId, out var deviceSet))
            {
                deviceSet = [];
                _buffersByDevice[ownerActorId] = deviceSet;
            }

            deviceSet.Add(bufferId);
            _liveBufferCount++;
            _totalAllocatedBytes += alignedLength;

            cap = new BufferCap(bufferId, entry.Generation, alignedLength, BufferCap.RequiredAlignment, effectivePerms, ownerActorId);
            errorCode = 0;
            return true;
        }
    }

    public bool TryGetOwnership(BufferCap cap, out BufferOwnership ownership)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(cap.BufferId, out var entry) && entry.Generation == cap.Generation)
            {
                ownership = entry.Ownership;
                return true;
            }

            ownership = BufferOwnership.Freed;
            return false;
        }
    }

    /// <summary>
    /// Acquires a bounds-checked compute-tile EXT_MEM span over the buffer.
    /// Fails if the buffer is revoked, currently owned by an edge tile, unaligned, or lacks required permission.
    /// </summary>
    public bool TryAccessComputeBuffer(
        uint bufferId,
        uint generation,
        CapPermissions callerPermissions,
        bool requireWrite,
        int byteOffset,
        int byteLength,
        out Span<byte> slice,
        out ushort errorCode)
    {
        slice = default;
        if (byteOffset < 0 || byteLength < 0)
        {
            errorCode = HardwareErrorCodes.BufferFault;
            return false;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(bufferId, out var entry)
                || entry.Generation != generation
                || entry.Ownership == BufferOwnership.Freed)
            {
                errorCode = HardwareErrorCodes.Revoked;
                return false;
            }

            if (entry.Ownership != BufferOwnership.ComputeOwned || entry.Data is null)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            var requiredPerm = requireWrite ? CapPermissions.Write : CapPermissions.Read;
            if ((callerPermissions & requiredPerm) == 0 || (entry.Permissions & requiredPerm) == 0)
            {
                errorCode = HardwareErrorCodes.PermissionDenied;
                return false;
            }

            if ((long)byteOffset + byteLength > entry.Data.Length)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            slice = entry.Data.AsSpan(byteOffset, byteLength);
            errorCode = 0;
            return true;
        }
    }

    public bool TryGetComputeSpan(
        BufferCap cap,
        bool requireWrite,
        out Span<byte> span,
        out ushort errorCode)
    {
        lock (_sync)
        {
            return TryGetComputeSpanLocked(cap, requireWrite, out span, out errorCode);
        }
    }

    public bool TryWriteComputeBytes(BufferCap cap, int offset, ReadOnlySpan<byte> source, out ushort errorCode)
    {
        lock (_sync)
        {
            if (!TryGetComputeSpanLocked(cap, requireWrite: true, out var span, out errorCode))
            {
                return false;
            }

            if (offset < 0 || source.Length > span.Length || offset > span.Length - source.Length)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            source.CopyTo(span.Slice(offset, source.Length));
            return true;
        }
    }

    public bool TryReadComputeBytes(BufferCap cap, int offset, Span<byte> destination, out ushort errorCode)
    {
        lock (_sync)
        {
            if (!TryGetComputeSpanLocked(cap, requireWrite: false, out var span, out errorCode))
            {
                return false;
            }

            if (offset < 0 || destination.Length > span.Length || offset > span.Length - destination.Length)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            span.Slice(offset, destination.Length).CopyTo(destination);
            return true;
        }
    }

    /// <summary>
    /// Linearly transfers exclusive ownership of <paramref name="cap"/> from compute tiles to the target edge device.
    /// </summary>
    public bool TryTransferToDevice(
        BufferCap cap,
        uint deviceActorId,
        out byte[] backingArray,
        out ushort errorCode) =>
        TryTransferToDevice(cap, deviceActorId, CapPermissions.None, out backingArray, out errorCode);

    /// <summary>
    /// Linearly transfers exclusive ownership of <paramref name="cap"/> from compute tiles to the target edge device,
    /// verifying authoritative <paramref name="requiredPermissions"/> against the table entry.
    /// </summary>
    public bool TryTransferToDevice(
        BufferCap cap,
        uint deviceActorId,
        CapPermissions requiredPermissions,
        out byte[] backingArray,
        out ushort errorCode)
    {
        lock (_sync)
        {
            backingArray = [];
            if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
            {
                return false;
            }

            if (entry!.OwnerActorId != 0 && entry.OwnerActorId != deviceActorId)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            if (requiredPermissions != CapPermissions.None
                && ((entry.Permissions & requiredPermissions) != requiredPermissions
                    || (cap.Permissions & requiredPermissions) != requiredPermissions))
            {
                errorCode = HardwareErrorCodes.PermissionDenied;
                return false;
            }

            if (entry.Ownership != BufferOwnership.ComputeOwned || entry.Data is null)
            {
                errorCode = entry.Ownership == BufferOwnership.Freed
                    ? HardwareErrorCodes.Revoked
                    : HardwareErrorCodes.BufferFault;
                return false;
            }

            entry.Ownership = BufferOwnership.DeviceOwned;
            backingArray = entry.Data;
            errorCode = 0;
            return true;
        }
    }

    /// <summary>
    /// Returns exclusive ownership of a device-owned <see cref="BufferCap"/> back to compute tiles.
    /// </summary>
    public bool TryReturnToCompute(BufferCap cap, out ushort errorCode)
    {
        lock (_sync)
        {
            if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
            {
                return false;
            }

            if (entry!.Ownership != BufferOwnership.DeviceOwned || entry.Data is null)
            {
                errorCode = entry.Ownership == BufferOwnership.Freed
                    ? HardwareErrorCodes.Revoked
                    : HardwareErrorCodes.BufferFault;
                return false;
            }

            entry.Ownership = BufferOwnership.ComputeOwned;
            errorCode = 0;
            return true;
        }
    }

    /// <summary>
    /// Gets the backing array for an already device-owned buffer (used internally by edge tiles during DMA/RX fill).
    /// </summary>
    public bool TryGetDeviceBackingArray(BufferCap cap, uint deviceActorId, out byte[] backingArray, out ushort errorCode)
    {
        lock (_sync)
        {
            backingArray = [];
            if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
            {
                return false;
            }

            if ((entry!.OwnerActorId != 0 && entry.OwnerActorId != deviceActorId)
                || entry.Ownership != BufferOwnership.DeviceOwned
                || entry.Data is null)
            {
                errorCode = entry.Ownership == BufferOwnership.Freed
                    ? HardwareErrorCodes.Revoked
                    : HardwareErrorCodes.BufferFault;
                return false;
            }

            backingArray = entry.Data;
            errorCode = 0;
            return true;
        }
    }

    /// <summary>
    /// Frees a compute-owned buffer, bumping its generation so all stale handles fail with <c>ERR(Revoked)</c>.
    /// </summary>
    public bool TryFree(BufferCap cap, uint expectedOwnerActorId, out ushort errorCode)
    {
        lock (_sync)
        {
            if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
            {
                return false;
            }

            if (expectedOwnerActorId != 0 && entry!.OwnerActorId != expectedOwnerActorId)
            {
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            if (entry!.Ownership != BufferOwnership.ComputeOwned)
            {
                errorCode = entry.Ownership == BufferOwnership.Freed
                    ? HardwareErrorCodes.Revoked
                    : HardwareErrorCodes.BufferFault;
                return false;
            }

            ReleaseEntryLocked(entry);
            errorCode = 0;
            return true;
        }
    }

    /// <summary>
    /// Reclaims all buffers owned by <paramref name="ownerActorId"/> on device reset or hot-unplug,
    /// bumping every generation so any outstanding handle fails closed with <c>ERR(Revoked)</c>.
    /// </summary>
    public int ReclaimAllForDevice(uint ownerActorId)
    {
        lock (_sync)
        {
            if (!_buffersByDevice.TryGetValue(ownerActorId, out var ids) || ids.Count == 0)
            {
                return 0;
            }

            var reclaimed = 0;
            foreach (var id in ids.ToArray())
            {
                if (_entries.TryGetValue(id, out var entry) && entry.Ownership != BufferOwnership.Freed)
                {
                    ReleaseEntryLocked(entry);
                    reclaimed++;
                }
            }

            ids.Clear();
            _allocatedBytesByDevice[ownerActorId] = 0;
            return reclaimed;
        }
    }

    private bool TryGetComputeSpanLocked(
        BufferCap cap,
        bool requireWrite,
        out Span<byte> span,
        out ushort errorCode)
    {
        span = default;
        if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
        {
            return false;
        }

        if (entry!.Ownership != BufferOwnership.ComputeOwned || entry.Data is null)
        {
            errorCode = entry.Ownership == BufferOwnership.Freed
                ? HardwareErrorCodes.Revoked
                : HardwareErrorCodes.BufferFault;
            return false;
        }

        var requiredPerm = requireWrite ? CapPermissions.Write : CapPermissions.Read;
        if ((cap.Permissions & requiredPerm) == 0 || (entry.Permissions & requiredPerm) == 0)
        {
            errorCode = HardwareErrorCodes.PermissionDenied;
            return false;
        }

        span = entry.Data.AsSpan();
        errorCode = 0;
        return true;
    }

    private void ReleaseEntryLocked(BufferEntry entry)
    {
        entry.Generation++;
        entry.Ownership = BufferOwnership.Freed;
        entry.Data = null;

        _liveBufferCount--;
        _totalAllocatedBytes -= entry.ByteLength;
        if (_allocatedBytesByDevice.TryGetValue(entry.OwnerActorId, out var current))
        {
            _allocatedBytesByDevice[entry.OwnerActorId] = current >= entry.ByteLength ? current - entry.ByteLength : 0UL;
        }

        if (_buffersByDevice.TryGetValue(entry.OwnerActorId, out var set))
        {
            set.Remove(entry.BufferId);
        }
    }

    private bool ValidateCapHeaderLocked(BufferCap cap, out BufferEntry? entry, out ushort errorCode)
    {
        if (cap.Alignment == 0 || (cap.Alignment % BufferCap.RequiredAlignment) != 0)
        {
            entry = null;
            errorCode = HardwareErrorCodes.BufferFault;
            return false;
        }

        if (!_entries.TryGetValue(cap.BufferId, out entry))
        {
            errorCode = HardwareErrorCodes.Revoked;
            return false;
        }

        if (entry.Generation != cap.Generation || entry.Ownership == BufferOwnership.Freed)
        {
            errorCode = HardwareErrorCodes.Revoked;
            return false;
        }

        if (cap.ByteLength != entry.ByteLength)
        {
            errorCode = HardwareErrorCodes.BufferFault;
            return false;
        }

        if ((cap.Permissions & ~entry.Permissions) != 0)
        {
            errorCode = HardwareErrorCodes.PermissionDenied;
            return false;
        }

        errorCode = 0;
        return true;
    }

    /// <summary>
    /// Monotonically seals a live compute-owned buffer's authoritative permissions in the table
    /// to <see cref="CapPermissions.Read"/> (permanently stripping <see cref="CapPermissions.Write"/>).
    /// </summary>
    public bool TrySealReadOnly(BufferCap cap, out BufferCap readOnlyCap, out ushort errorCode)
    {
        lock (_sync)
        {
            if (!ValidateCapHeaderLocked(cap, out var entry, out errorCode))
            {
                readOnlyCap = default;
                return false;
            }

            if (entry!.Ownership != BufferOwnership.ComputeOwned)
            {
                readOnlyCap = default;
                errorCode = HardwareErrorCodes.BufferFault;
                return false;
            }

            entry.Permissions &= CapPermissions.Read;
            readOnlyCap = cap with { Permissions = entry.Permissions };
            errorCode = 0;
            return true;
        }
    }
}
