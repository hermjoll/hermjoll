using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

/// <summary>
/// Standardized hardware error codes (SPEC-HARDWARE-IO-CAP Section 7).
/// </summary>
public static class HardwareErrorCodes
{
    public const ushort ContractViolation = ErrCodes.ContractViolation;
    public const ushort Revoked = ErrCodes.Revoked;

    public const ushort PermissionDenied = 0x8100;
    public const ushort InvalidDevice = 0x8101;
    public const ushort AlreadyClaimed = 0x8102;
    public const ushort InvalidArgument = 0x8103;
    public const ushort QueueFull = 0x8104;
    public const ushort OutOfDeviceMemory = 0x8105;
    public const ushort BufferFault = 0x8106;
    public const ushort DeviceDisconnected = 0x8107;
    public const ushort DeviceReset = 0x8108;
    public const ushort AlreadySubscribed = 0x8109;
    public const ushort Timeout = 0x810A;
}

/// <summary>
/// Standardized peripheral device kinds registered in <see cref="DeviceDirectoryEdgeActor"/>.
/// </summary>
[SuppressMessage("Design", "CA1027:Mark enums with FlagsAttribute", Justification = "DeviceKind is a discrete wire discriminator with VendorTestBase = 0x8000 per SPEC-HARDWARE-IO-CAP.")]
public enum DeviceKind
{
    DeviceDirectory = 0x0000,
    Clock = 0x0001,
    Display = 0x0002,
    InputAndSensors = 0x0003,
    NetworkInterface = 0x0004,
    Entropy = 0x0005,
    LocalStorage = 0x0006,
    AudioDsp = 0x0007,
    CryptoEngine = 0x0008,
    VendorTestBase = 0x8000,
}

/// <summary>
/// Sub-kind discriminator stored in bits 0..7 of <see cref="DeviceDescriptor.Flags"/> for <see cref="DeviceKind.InputAndSensors"/>.
/// </summary>
public enum InputSubKind
{
    None = 0x00,
    Keyboard = 0x01,
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches SPEC-HARDWARE-INPUT-SENSORS InputSubKind.Pointer.")]
    Pointer = 0x02,
    Imu = 0x03,
}

/// <summary>
/// Lifecycle state of a device entry in <see cref="DeviceDirectoryEdgeActor"/>.
/// </summary>
public enum DeviceState
{
    Unclaimed = 0,
    Claimed = 1,
    Detached = 2,
}

/// <summary>
/// Shared edge-tile command opcodes defined by SPEC-HARDWARE-IO-CAP.
/// </summary>
public static class PeripheralCommandIds
{
    public const ulong ListDevices = 0x0000;
    public const ulong ClaimDevice = 0x0001;
    public const ulong ReclaimAndReset = 0x0002;

    public const ulong Subscribe = 0x0010;
    public const ulong GrantCredits = 0x0011;
    public const ulong Unsubscribe = 0x0012;
}

/// <summary>
/// Hardware-tagged capability token wrapping <c>CAP(target_id, generation, permissions)</c>.
/// </summary>
public readonly record struct CapabilityToken(
    uint TargetActorId,
    uint Generation,
    CapPermissions Permissions,
    bool IsCapabilityTagged = true)
{
    public const int ByteSize = 16;

    public bool HasPermissions(CapPermissions required) =>
        IsCapabilityTagged && (Permissions & required) == required;

    /// <summary>
    /// Monotonically attenuates this capability by clearing permission bits outside <paramref name="allowedMask"/>.
    /// </summary>
    public bool TryAttenuate(CapPermissions allowedMask, out CapabilityToken attenuated)
    {
        if (!IsCapabilityTagged || (Permissions & CapPermissions.Attenuate) == 0)
        {
            attenuated = default;
            return false;
        }

        attenuated = new CapabilityToken(
            TargetActorId,
            Generation,
            Permissions & allowedMask,
            IsCapabilityTagged: true);
        return true;
    }

    public CapabilityToken Attenuate(CapPermissions allowedMask)
    {
        if (!TryAttenuate(allowedMask, out var attenuated))
        {
            throw new InvalidOperationException("Capability lacks CapTagBit or Attenuate permission.");
        }

        return attenuated;
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"CapabilityToken requires at least {ByteSize} bytes.", nameof(destination));
        }

        destination[..ByteSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], TargetActorId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], Generation);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], (ushort)Permissions);
        destination[10] = IsCapabilityTagged ? NodeSlot.CapTagBit : (byte)0;
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[ByteSize];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryReadFrom(ReadOnlySpan<byte> source, out CapabilityToken token)
    {
        if (source.Length < ByteSize)
        {
            token = default;
            return false;
        }

        var targetActorId = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var generation = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var rawPerms = BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]);
        var flags = source[10];

        // Fail closed if reserved permission bits (6..15) are set.
        if ((rawPerms & ~(ushort)CapPermissions.All) != 0)
        {
            token = default;
            return false;
        }

        token = new CapabilityToken(
            targetActorId,
            generation,
            (CapPermissions)rawPerms,
            IsCapabilityTagged: (flags & NodeSlot.CapTagBit) != 0);
        return true;
    }
}

/// <summary>
/// Fixed-width 64-byte little-endian hardware descriptor returned by <see cref="DeviceDirectoryEdgeActor"/>.
/// </summary>
public readonly record struct DeviceDescriptor(
    uint DeviceId,
    uint ActorId,
    ushort EdgeTileId,
    DeviceKind DeviceKind,
    uint Flags,
    DeviceState State,
    bool HotPluggable,
    uint Revision,
    ulong MaxBufferBytes,
    string Name)
{
    public const int ByteSize = 64;
    public const int NameFieldBytes = 32;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"DeviceDescriptor requires at least {ByteSize} bytes.", nameof(destination));
        }

        destination[..ByteSize].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], DeviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], ActorId);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], EdgeTileId);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], (ushort)DeviceKind);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], Flags);
        destination[16] = (byte)State;
        destination[17] = HotPluggable ? (byte)1 : (byte)0;
        // Bytes 18..20 reserved (0).
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], Revision);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..32], MaxBufferBytes);

        if (!string.IsNullOrEmpty(Name))
        {
            var utf8Bytes = Encoding.UTF8.GetBytes(Name);
            var copyLen = Math.Min(utf8Bytes.Length, NameFieldBytes);
            utf8Bytes.AsSpan(0, copyLen).CopyTo(destination[32..64]);
        }
    }

    public static DeviceDescriptor ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"DeviceDescriptor requires at least {ByteSize} bytes.", nameof(source));
        }

        var deviceId = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        var actorId = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        var edgeTileId = BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]);
        var kind = (DeviceKind)BinaryPrimitives.ReadUInt16LittleEndian(source[10..12]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]);
        var state = (DeviceState)source[16];
        var hotPluggable = source[17] != 0;
        var revision = BinaryPrimitives.ReadUInt32LittleEndian(source[20..24]);
        var maxBufferBytes = BinaryPrimitives.ReadUInt64LittleEndian(source[24..32]);

        var nameSpan = source[32..64];
        var zeroIndex = nameSpan.IndexOf((byte)0);
        if (zeroIndex >= 0)
        {
            nameSpan = nameSpan[..zeroIndex];
        }

        var name = Encoding.UTF8.GetString(nameSpan);
        return new DeviceDescriptor(
            deviceId,
            actorId,
            edgeTileId,
            kind,
            flags,
            state,
            hotPluggable,
            revision,
            maxBufferBytes,
            name);
    }
}

/// <summary>
/// Snapshot returned by <c>DeviceDirectory.ListDevices</c>.
/// </summary>
public sealed record DeviceManifest(ulong ManifestEpoch, IReadOnlyList<DeviceDescriptor> Devices)
{
    public const int HeaderByteSize = 16;

    public byte[] Encode()
    {
        var bytes = new byte[HeaderByteSize + (Devices.Count * DeviceDescriptor.ByteSize)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), ManifestEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), (uint)Devices.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), 0);

        for (var i = 0; i < Devices.Count; i++)
        {
            Devices[i].WriteTo(bytes.AsSpan(HeaderByteSize + (i * DeviceDescriptor.ByteSize), DeviceDescriptor.ByteSize));
        }

        return bytes;
    }

    public static DeviceManifest Decode(ReadOnlySpan<byte> source)
    {
        if (source.Length < HeaderByteSize)
        {
            throw new ArgumentException($"DeviceManifest requires at least {HeaderByteSize} bytes.", nameof(source));
        }

        var epoch = BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]);
        var expectedLength = (ulong)HeaderByteSize + ((ulong)count * DeviceDescriptor.ByteSize);
        if (count > int.MaxValue || (ulong)source.Length < expectedLength)
        {
            throw new ArgumentException($"DeviceManifest truncated: expected {expectedLength} bytes, got {source.Length}.", nameof(source));
        }

        var list = new DeviceDescriptor[(int)count];
        for (var i = 0; i < list.Length; i++)
        {
            list[i] = DeviceDescriptor.ReadFrom(source.Slice(HeaderByteSize + (i * DeviceDescriptor.ByteSize), DeviceDescriptor.ByteSize));
        }

        return new DeviceManifest(epoch, list);
    }
}

/// <summary>
/// Represents a deferred <c>Later[T]</c> hardware completion promise that resolves asynchronously
/// or fails closed with a standardized <see cref="HardwareErrorCodes"/> error on detach/reset.
/// </summary>
public sealed class HardwarePromise<T>
{
    private T? _value;

    public bool IsCompleted { get; private set; }

    public bool Succeeded { get; private set; }

    public ushort ErrorCode { get; private set; }

    public T Value => IsCompleted && Succeeded
        ? _value!
        : throw new InvalidOperationException(
            IsCompleted
                ? $"Promise failed with error 0x{ErrorCode:X4}."
                : "Promise has not completed yet.");

    internal bool TryResolve(T value)
    {
        if (IsCompleted)
        {
            return false;
        }

        _value = value;
        Succeeded = true;
        ErrorCode = 0;
        IsCompleted = true;
        return true;
    }

    internal bool TryFail(ushort errorCode)
    {
        if (IsCompleted)
        {
            return false;
        }

        _value = default;
        Succeeded = false;
        ErrorCode = errorCode;
        IsCompleted = true;
        return true;
    }
}

/// <summary>
/// Static factory helpers for <see cref="HardwarePromise{T}"/>.
/// </summary>
public static class HardwarePromise
{
    public static HardwarePromise<T> FromResult<T>(T value)
    {
        var promise = new HardwarePromise<T>();
        promise.TryResolve(value);
        return promise;
    }

    public static HardwarePromise<T> FromError<T>(ushort errorCode)
    {
        var promise = new HardwarePromise<T>();
        promise.TryFail(errorCode);
        return promise;
    }
}
