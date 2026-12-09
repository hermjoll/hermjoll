using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.Microkernel.Boot;

/// <summary>
/// Bitmask of attenuated hardware device capabilities that KernelBoot may grant to a Stage-2 service.
/// Never includes raw DeviceDirectory admin authority.
/// </summary>
[Flags]
public enum BootDeviceGrants
{
    None = 0,
    Clock = 1 << 0,
    LocalStorage = 1 << 1,
    NetworkInterface = 1 << 2,
    Display = 1 << 3,
    Keyboard = 1 << 4,
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches SPEC-HARDWARE-INPUT-SENSORS and SPEC-HERMJOLLOS-MICROKERNEL-ABI Pointer device name.")]
    Pointer = 1 << 5,
    Imu = 1 << 6,
    Entropy = 1 << 7,
    AudioDsp = 1 << 8,
    AllAllowed = Clock | LocalStorage | NetworkInterface | Display | Keyboard | Pointer | Imu | Entropy | AudioDsp,
}

/// <summary>
/// One fixed 112-byte service record inside a canonical "HBMF" BootManifest payload
/// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 1.3).
/// </summary>
public sealed record BootServiceEntry(
    string ServiceName,
    ContentHash CodeBundleHash,
    BudgetSlice InitialBudget,
    BootDeviceGrants DeviceGrantsMask,
    RestartPolicy RestartPolicy,
    PriorityClass PriorityClass,
    ushort Reserved = 0)
{
    public const int ServiceNameBytes = 32;
    public const int ByteSize = ServiceNameBytes + ContentHash.ByteLength + BudgetSlice.ByteSize + 4 + 1 + 1 + 2;

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"BootServiceEntry requires at least {ByteSize} bytes.", nameof(destination));
        }

        destination[..ByteSize].Clear();

        if (!string.IsNullOrEmpty(ServiceName))
        {
            var utf8 = Encoding.UTF8.GetBytes(ServiceName);
            var copyLen = Math.Min(utf8.Length, ServiceNameBytes);
            utf8.AsSpan(0, copyLen).CopyTo(destination[..ServiceNameBytes]);
        }

        CodeBundleHash.WriteTo(destination.Slice(32, ContentHash.ByteLength));
        InitialBudget.WriteTo(destination.Slice(64, BudgetSlice.ByteSize));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(104, 4), (uint)DeviceGrantsMask);
        destination[108] = checked((byte)RestartPolicy);
        destination[109] = checked((byte)PriorityClass);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(110, 2), Reserved);
    }

    public static bool TryReadFrom(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out BootServiceEntry? entry,
        out ushort errorCode)
    {
        entry = null;
        if (source.Length < ByteSize)
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var nameSpan = source[..ServiceNameBytes];
        var zeroIdx = nameSpan.IndexOf((byte)0);
        if (zeroIdx >= 0)
        {
            nameSpan = nameSpan[..zeroIdx];
        }

        var name = Encoding.UTF8.GetString(nameSpan);
        if (string.IsNullOrWhiteSpace(name))
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var codeHash = ContentHash.FromBytes(source.Slice(32, ContentHash.ByteLength));
        if (!BudgetSlice.TryReadFrom(source.Slice(64, BudgetSlice.ByteSize), out var budget, out _))
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var rawGrants = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(104, 4));
        if ((rawGrants & ~(uint)BootDeviceGrants.AllAllowed) != 0)
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var rawPolicy = source[108];
        var rawPriority = source[109];
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(110, 2));

        if (rawPolicy > (byte)RestartPolicy.TerminateSilent
            || rawPriority > (byte)PriorityClass.Background
            || reserved != 0)
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        entry = new BootServiceEntry(
            name,
            codeHash,
            budget,
            (BootDeviceGrants)rawGrants,
            (RestartPolicy)rawPolicy,
            (PriorityClass)rawPriority,
            reserved);
        errorCode = KernelErrorCodes.None;
        return true;
    }
}

/// <summary>
/// Explicit PQ-agile Boot Trust Anchor holding one or more authorized root public keys
/// (never an implicit ambient bypass).
/// </summary>
public sealed class BootTrustAnchor
{
    private readonly List<(SigAlg Algorithm, byte[] PublicKey, ContentHash KeyHash)> _trustedKeys = [];

    public BootTrustAnchor(SigAlg algorithm, ReadOnlySpan<byte> publicKey)
    {
        AddTrustedKey(algorithm, publicKey);
    }

    public BootTrustAnchor(SigningKeyPair rootKeyPair)
    {
        ArgumentNullException.ThrowIfNull(rootKeyPair);
        AddTrustedKey(rootKeyPair.Algorithm, rootKeyPair.PublicKey.Span);
    }

    public int TrustedKeyCount => _trustedKeys.Count;

    public void AddTrustedKey(SigAlg algorithm, ReadOnlySpan<byte> publicKey)
    {
        if (!SigningKeyPair.TryGetExpectedLengths(algorithm, out var expectedLen, out _)
            || publicKey.Length != expectedLen)
        {
            throw new ArgumentException($"Invalid public key length for signature algorithm '{algorithm}'.", nameof(publicKey));
        }

        var copy = publicKey.ToArray();
        var hash = CapToken.ComputeKeyHash(algorithm, copy);
        _trustedKeys.Add((algorithm, copy, hash));
    }

    public bool IsTrusted(SigAlg algorithm, ReadOnlySpan<byte> publicKey)
    {
        for (var i = 0; i < _trustedKeys.Count; i++)
        {
            var entry = _trustedKeys[i];
            if (entry.Algorithm == algorithm && entry.PublicKey.AsSpan().SequenceEqual(publicKey))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Canonical "HBMF" verified boot manifest (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 1.3),
/// carried inside a PQ-signed SignedRoot object.
/// </summary>
public sealed record BootManifest(
    ushort Version,
    ushort Flags,
    ulong BootRollbackEpoch,
    ImmutableArray<BootServiceEntry> Entries,
    ushort Reserved = 0)
{
    public const ushort CurrentVersion = 1;
    public const int HeaderSize = 20;
    public const int MinServiceCount = 1;
    public const int MaxServiceCount = 64;
    public const uint SignedRootNamespaceTag = 0x4842_4D46u; // "HBMF"

    private static ReadOnlySpan<byte> Magic => "HBMF"u8;

    public byte[] EncodePayload()
    {
        var entries = Entries.IsDefault ? [] : Entries;
        if (entries.Length is < MinServiceCount or > MaxServiceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(Entries), $"BootManifest requires {MinServiceCount}..{MaxServiceCount} service entries.");
        }

        var bytes = new byte[HeaderSize + (entries.Length * BootServiceEntry.ByteSize)];
        var span = bytes.AsSpan();

        Magic.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], BootRollbackEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..18], (ushort)entries.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[18..20], Reserved);

        for (var i = 0; i < entries.Length; i++)
        {
            entries[i].WriteTo(span.Slice(HeaderSize + (i * BootServiceEntry.ByteSize), BootServiceEntry.ByteSize));
        }

        return bytes;
    }

    public static bool TryDecodePayload(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out BootManifest? manifest,
        out ushort errorCode)
    {
        manifest = null;
        if (source.Length < HeaderSize || !source[0..4].SequenceEqual(Magic))
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(source[6..8]);
        var rollbackEpoch = BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]);
        var serviceCount = BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]);
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(source[18..20]);

        if (version != CurrentVersion
            || flags != 0
            || reserved != 0
            || serviceCount is < MinServiceCount or > MaxServiceCount)
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var expectedLength = HeaderSize + (serviceCount * BootServiceEntry.ByteSize);
        if (source.Length != expectedLength)
        {
            errorCode = KernelErrorCodes.BootVerificationFailed;
            return false;
        }

        var entriesBuilder = ImmutableArray.CreateBuilder<BootServiceEntry>(serviceCount);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < serviceCount; i++)
        {
            var offset = HeaderSize + (i * BootServiceEntry.ByteSize);
            if (!BootServiceEntry.TryReadFrom(source.Slice(offset, BootServiceEntry.ByteSize), out var entry, out errorCode))
            {
                return false;
            }

            if (!seenNames.Add(entry.ServiceName))
            {
                errorCode = KernelErrorCodes.BootVerificationFailed;
                return false;
            }

            entriesBuilder.Add(entry);
        }

        manifest = new BootManifest(version, flags, rollbackEpoch, entriesBuilder.MoveToImmutable(), reserved);
        errorCode = KernelErrorCodes.None;
        return true;
    }

    /// <summary>
    /// Encodes this manifest as a RawLeaf in <paramref name="store"/> and wraps it in a PQ-signed
    /// SignedRoot object stored in <paramref name="store"/>.
    /// </summary>
    public HermjollObject SignAndStore(
        SigningKeyPair signer,
        IContentStore store,
        ulong seqEpoch = 1,
        ulong clockTicks = 1_000,
        ReadOnlySpan<ContentHash> previousRoots = default)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(store);

        var payload = EncodePayload();
        var leaf = HermjollObject.CreateRawLeaf(payload, schemaOrCodecTag: SignedRootNamespaceTag);
        store.Put(leaf);

        var signedRoot = HermjollObject.CreateSignedRoot(
            leaf.Hash,
            previousRoots,
            seqEpoch,
            clockTicks,
            signer,
            namespaceTag: SignedRootNamespaceTag);
        store.Put(signedRoot);
        return signedRoot;
    }
}
