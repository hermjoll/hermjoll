using System.Buffers.Binary;
using System.Security.Cryptography;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Scaled;

/// <summary>
/// Multi-bundle residency registry for a <see cref="ChipSimulator"/>.
/// Assigns compact <see cref="ushort"/> bundle IDs (0 = primary container) and provides
/// lock-free array indexing during parallel BSP Phase A template expansion.
/// </summary>
public sealed class CodeBundleRegistry
{
    public const ushort PrimaryBundleId = 0;

    private readonly Lock _sync = new();
    private readonly Dictionary<ContentHash, ushort> _idByHash = [];
    private volatile LaeradrContainer[] _containers;
    private volatile bool[] _privilegedFlags;
    private volatile ContentHash[] _hashes;
    private int _count;

    public CodeBundleRegistry(LaeradrContainer primaryContainer, bool allowPrivilegedCaps = false)
    {
        ArgumentNullException.ThrowIfNull(primaryContainer);
        var primaryHash = ComputeContainerHash(primaryContainer);
        _containers = new LaeradrContainer[16];
        _privilegedFlags = new bool[16];
        _hashes = new ContentHash[16];
        _containers[0] = primaryContainer;
        _privilegedFlags[0] = allowPrivilegedCaps;
        _hashes[0] = primaryHash;
        _idByHash[primaryHash] = PrimaryBundleId;
        _count = 1;
    }

    public int BundleCount
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }

    public ContentHash PrimaryBundleHash => _hashes[0];

    public LaeradrContainer GetContainer(ushort bundleId) => _containers[bundleId];

    public bool AllowsPrivilegedCaps(ushort bundleId) => _privilegedFlags[bundleId];

    public ContentHash GetHash(ushort bundleId) => _hashes[bundleId];

    public ushort Register(ContentHash bundleHash, LaeradrContainer container, bool allowPrivilegedCaps = false)
    {
        ArgumentNullException.ThrowIfNull(container);
        lock (_sync)
        {
            if (_idByHash.TryGetValue(bundleHash, out var existingId))
            {
                return existingId;
            }

            if (_count >= ushort.MaxValue)
            {
                throw new InvalidOperationException("CodeBundleRegistry capacity exhausted.");
            }

            var id = (ushort)_count;
            if (id >= _containers.Length)
            {
                var nextCap = _containers.Length * 2;
                var nextContainers = new LaeradrContainer[nextCap];
                var nextPriv = new bool[nextCap];
                var nextHashes = new ContentHash[nextCap];
                Array.Copy(_containers, nextContainers, _count);
                Array.Copy(_privilegedFlags, nextPriv, _count);
                Array.Copy(_hashes, nextHashes, _count);
                _containers = nextContainers;
                _privilegedFlags = nextPriv;
                _hashes = nextHashes;
            }

            _containers[id] = container;
            _privilegedFlags[id] = allowPrivilegedCaps;
            _hashes[id] = bundleHash;
            _idByHash[bundleHash] = id;
            _count++;
            return id;
        }
    }

    public bool TryGetByHash(ContentHash bundleHash, out ushort bundleId, out LaeradrContainer? container)
    {
        lock (_sync)
        {
            if (_idByHash.TryGetValue(bundleHash, out bundleId))
            {
                container = _containers[bundleId];
                return true;
            }

            bundleId = 0;
            container = null;
            return false;
        }
    }

    internal void ReplacePrimary(LaeradrContainer container, bool allowPrivilegedCaps)
    {
        ArgumentNullException.ThrowIfNull(container);
        var hash = ComputeContainerHash(container);
        lock (_sync)
        {
            _idByHash.Clear();
            _containers[0] = container;
            _privilegedFlags[0] = allowPrivilegedCaps;
            _hashes[0] = hash;
            for (var i = 1; i < _count; i++)
            {
                _containers[i] = null!;
                _privilegedFlags[i] = false;
                _hashes[i] = default;
            }

            _idByHash[hash] = PrimaryBundleId;
            _count = 1;
        }
    }

    /// <summary>
    /// Computes a deterministic SHA-256 content hash over a <see cref="LaeradrContainer"/>'s
    /// templates, imports, and constant chunks.
    /// </summary>
    public static ContentHash ComputeContainerHash(LaeradrContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> scratch = stackalloc byte[32];

        BinaryPrimitives.WriteUInt32LittleEndian(scratch[0..4], container.FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(scratch[4..8], container.FeatureFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(scratch[8..12], (uint)container.Imports.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(scratch[12..16], (uint)container.Templates.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(scratch[16..20], (uint)container.ConstantChunks.Length);
        hasher.AppendData(scratch[..20]);

        for (var i = 0; i < container.Imports.Length; i++)
        {
            var imp = container.Imports[i];
            imp.Hash.WriteTo(scratch);
            hasher.AppendData(scratch);
            BinaryPrimitives.WriteUInt32LittleEndian(scratch[0..4], imp.MemberIndex);
            hasher.AppendData(scratch[..4]);
        }

        for (var i = 0; i < container.Templates.Length; i++)
        {
            var tpl = container.Templates[i];
            tpl.ContentHash.WriteTo(scratch);
            hasher.AppendData(scratch);
            BinaryPrimitives.WriteUInt32LittleEndian(scratch[0..4], tpl.RootPortCount);
            BinaryPrimitives.WriteUInt32LittleEndian(scratch[4..8], (uint)tpl.Nodes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(scratch[8..12], (uint)tpl.Wires.Length);
            hasher.AppendData(scratch[..12]);
        }

        for (var i = 0; i < container.ConstantChunks.Length; i++)
        {
            container.ConstantChunks[i].ContentHash.WriteTo(scratch);
            hasher.AppendData(scratch);
        }

        hasher.GetHashAndReset(scratch);
        return ContentHash.FromBytes(scratch);
    }
}
