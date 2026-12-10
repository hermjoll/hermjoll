using System.Collections.Immutable;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.IdentityPayments.Identity;

/// <summary>
/// Signed payload envelope produced inside IdentityService without ever exposing raw private keys.
/// </summary>
public sealed record SignedPayloadResult(
    SigAlg SigAlg,
    ReadOnlyMemory<byte> SignerPublicKey,
    ReadOnlyMemory<byte> Signature,
    DeviceDelegationCert? DeviceCert,
    SigningSubkeyCert? SigningCert);

/// <summary>
/// Result of signing a content-addressed SignedRoot inside IdentityService.
/// </summary>
public sealed record SignedRootArtifact(
    HermjollObject SignedRoot,
    DeviceDelegationCert? DeviceCert,
    SigningSubkeyCert? SigningCert);

/// <summary>
/// Result of minting an attenuated HCAP CapToken inside IdentityService.
/// </summary>
public sealed record MintedCapTokenArtifact(
    CapToken Token,
    DeviceDelegationCert? DeviceCert,
    SigningSubkeyCert? SigningCert);

/// <summary>
/// Enrolled per-device 3-tier key bundle (kept private inside IdentityService; only certificates and public keys are returned).
/// </summary>
public sealed record EnrolledDeviceInfo(
    NodeId DeviceNodeId,
    DeviceDelegationCert DeviceCert,
    SigningSubkeyCert SigningCert,
    VaultKeySlot VaultKeySlot,
    bool IsRevoked);

/// <summary>
/// Isolated HermjollOS IdentityService compartment implementing SPEC-HERMJOLLOS-IDENTITY (opcodes 0x0200..0x020A).
/// Enforces local Argon2id vault locking, strict private-key non-extractability, hierarchical acyclic Domains,
/// single-owner transferable Personas, 3-tier PQ-agile keys, owned-Persona &amp; M-of-N guardian recovery,
/// capability-enforced Introduction Protocol, and Zooko-safe DisplayIdentity resolution.
/// </summary>
public sealed class IdentityService : IDisposable
{
    private sealed class DeviceKeyState
    {
        public DeviceKeyState(
            NodeId nodeId,
            SigningKeyPair deviceKey,
            DeviceDelegationCert deviceCert,
            SigningKeyPair signingSubkey,
            SigningSubkeyCert signingCert,
            HybridKemKeyPair? kemKeyPair,
            VaultKeySlot vaultKeySlot)
        {
            NodeId = nodeId;
            DeviceKey = deviceKey;
            DeviceCert = deviceCert;
            SigningSubkey = signingSubkey;
            SigningCert = signingCert;
            HistoricalSigningCerts.Add(signingCert);
            KemKeyPair = kemKeyPair;
            VaultKeySlot = vaultKeySlot;
        }

        public NodeId NodeId { get; }

        public SigningKeyPair DeviceKey { get; }

        public DeviceDelegationCert DeviceCert { get; set; }

        public SigningKeyPair SigningSubkey { get; set; }

        public SigningSubkeyCert SigningCert { get; set; }

        public List<SigningSubkeyCert> HistoricalSigningCerts { get; } = [];

        public HybridKemKeyPair? KemKeyPair { get; }

        public VaultKeySlot VaultKeySlot { get; set; }

        public bool IsRevoked { get; set; }
    }

    private sealed class DomainRecord
    {
        public DomainRecord(
            PrincipalId id,
            PrincipalId vaultOwner,
            PrincipalId parentDomainId,
            SubDomainCert? subDomainCert,
            SigningKeyPair activeRootKey,
            DomainManifest manifest,
            HermjollObject signedRoot,
            byte[] rootRecoverySeed)
        {
            Id = id;
            VaultOwner = vaultOwner;
            ParentDomainId = parentDomainId;
            SubDomainCert = subDomainCert;
            ActiveRootKey = activeRootKey;
            Manifest = manifest;
            SignedRoot = signedRoot;
            RootRecoverySeed = rootRecoverySeed;
        }

        public PrincipalId Id { get; }

        public PrincipalId VaultOwner { get; set; }

        public PrincipalId ParentDomainId { get; set; }

        public SubDomainCert? SubDomainCert { get; set; }

        public SigningKeyPair ActiveRootKey { get; set; }

        public DomainManifest Manifest { get; set; }

        public HermjollObject SignedRoot { get; set; }

        public byte[] RootRecoverySeed { get; set; }

        public uint KeyEpoch { get; set; } = 1;

        public ulong RevocationEpoch { get; set; } = 1;

        public ulong SeqEpoch { get; set; } = 1;

        public AutoIntroPolicy AutoIntroPolicy { get; set; } = AutoIntroPolicy.Deny;

        public Dictionary<string, DomainDirectoryEntry> DirectoryByName { get; } = new(StringComparer.Ordinal);

        public Dictionary<PrincipalId, DomainDirectoryEntry> DirectoryByPersona { get; } = [];

        public Dictionary<PrincipalId, MembershipCert> ActiveMemberships { get; } = [];

        public HashSet<ContentHash> RevokedMembershipHashes { get; } = [];

        public Dictionary<PrincipalId, List<RevokeHandle>> AutoIntroMembranesByMember { get; } = [];

        public RecoveryPolicy? RecoveryPolicy { get; set; }

        public PendingGuardianRotation? PendingRotation { get; set; }
    }

    private sealed class PersonaRecord
    {
        public PersonaRecord(
            PrincipalId id,
            PrincipalId vaultOwner,
            PrincipalId ownerDomainId,
            SigningKeyPair activeRootKey,
            PersonaManifest manifest,
            HermjollObject signedRoot,
            byte[] vaultRootKey,
            byte[] rootRecoverySeed)
        {
            Id = id;
            VaultOwner = vaultOwner;
            OwnerDomainId = ownerDomainId;
            ActiveRootKey = activeRootKey;
            Manifest = manifest;
            SignedRoot = signedRoot;
            VaultRootKey = vaultRootKey;
            RootRecoverySeed = rootRecoverySeed;
        }

        public PrincipalId Id { get; }

        public PrincipalId VaultOwner { get; set; }

        public PrincipalId OwnerDomainId { get; set; }

        public SigningKeyPair ActiveRootKey { get; set; }

        public PersonaManifest Manifest { get; set; }

        public HermjollObject SignedRoot { get; set; }

        public byte[] VaultRootKey { get; set; }

        public uint VaultEpoch { get; set; } = 1;

        public byte[] RootRecoverySeed { get; set; }

        public uint KeyEpoch { get; set; } = 1;

        public ulong RevocationEpoch { get; set; } = 1;

        public ulong SeqEpoch { get; set; } = 1;

        public ContactPolicy ContactPolicy { get; set; } = ContactPolicy.AllowDirectAndSharedDomain;

        public string? SelfClaimName { get; set; }

        public Dictionary<NodeId, DeviceKeyState> Devices { get; } = [];

        public NodeId? PrimaryDeviceNodeId { get; set; }

        public Dictionary<PrincipalId, MembershipCert> Memberships { get; } = [];

        public Dictionary<PrincipalId, string> PetnameBook { get; } = [];

        public Dictionary<PrincipalId, IntroductionVouch> VerifiedVouchesByRequester { get; } = [];

        public PendingPersonaKeyReset? PendingKeyReset { get; set; }

        public RecoveryPolicy? RecoveryPolicy { get; set; }

        public PendingGuardianRotation? PendingRotation { get; set; }
    }

    private sealed class PendingPersonaKeyReset
    {
        public PendingPersonaKeyReset(
            PersonaKeyResetCert cert,
            SigningKeyPair pendingNewRootKey,
            SigningKeyPair pendingNewDeviceKey,
            SigningKeyPair pendingNewSigningSubkey,
            SigningSubkeyCert pendingNewSigningCert)
        {
            Cert = cert;
            PendingNewRootKey = pendingNewRootKey;
            PendingNewDeviceKey = pendingNewDeviceKey;
            PendingNewSigningSubkey = pendingNewSigningSubkey;
            PendingNewSigningCert = pendingNewSigningCert;
        }

        public PersonaKeyResetCert Cert { get; }

        public SigningKeyPair PendingNewRootKey { get; }

        public SigningKeyPair PendingNewDeviceKey { get; }

        public SigningKeyPair PendingNewSigningSubkey { get; }

        public SigningSubkeyCert PendingNewSigningCert { get; }

        public bool IsCancelled { get; set; }
    }

    private sealed class PendingGuardianRotation
    {
        public PendingGuardianRotation(RootKeyRotationCert cert, SigningKeyPair pendingNewRootKey)
        {
            Cert = cert;
            PendingNewRootKey = pendingNewRootKey;
        }

        public RootKeyRotationCert Cert { get; set; }

        public SigningKeyPair PendingNewRootKey { get; }
    }

    private sealed class GrantTrackingRecord
    {
        public GrantTrackingRecord(IntroductionGrant grant, CapabilityTable table, uint wrappedCapHandle)
        {
            Grant = grant;
            Table = table;
            WrappedCapHandle = wrappedCapHandle;
        }

        public IntroductionGrant Grant { get; }

        public CapabilityTable Table { get; }

        public uint WrappedCapHandle { get; }
    }

    private readonly Lock _gate = new();
    private readonly INetworkClock _clock;
    private readonly INetworkRng _rng;
    private readonly LocalVaultGate _vaultGate;
    private readonly Dictionary<PrincipalId, DomainRecord> _domains = [];
    private readonly Dictionary<PrincipalId, PersonaRecord> _personas = [];
    private readonly Dictionary<NodeId, PrincipalId> _deviceNodeToPrincipal = [];
    private readonly Dictionary<ContentHash, GrantTrackingRecord> _grantsById = [];
    private readonly Dictionary<(PrincipalId Grantor, PrincipalId Recipient), List<GrantTrackingRecord>> _grantsByPair = [];
    private readonly Dictionary<PrincipalId, PrincipalId> _activePersonaByVaultOwner = [];
    private PrincipalId _defaultVaultOwner;
    private uint _nextTokenNonce = 1;
    private bool _disposed;

    public IdentityService(
        INetworkClock? clock = null,
        INetworkRng? rng = null,
        LocalVaultGate? vaultGate = null)
    {
        _clock = clock ?? SystemNetworkClock.Instance;
        _rng = rng ?? CryptoNetworkRng.Instance;
        _vaultGate = vaultGate ?? new LocalVaultGate(_rng);
    }

    public LocalVaultGate VaultGate => _vaultGate;

    public PrincipalId DefaultVaultOwner
    {
        get
        {
            lock (_gate)
            {
                return _defaultVaultOwner;
            }
        }
    }

    /// <summary>
    /// Initializes and seals a local user vault on this machine (Argon2id + ChaCha20-Poly1305).
    /// Per SPEC-HERMJOLLOS-IDENTITY Section 2.2, the vault starts strictly in Locked state.
    /// </summary>
    public (PrincipalId VaultOwner, SealedVaultBlob SealedBlob) InitializeLocalVault(
        ReadOnlySpan<byte> passphrase,
        Argon2IdParameters? kdfParameters = null,
        PrincipalId? explicitVaultOwner = null,
        ulong idleTimeoutTicks = 0)
    {
        Span<byte> deviceSecret = stackalloc byte[32];
        Span<byte> vaultRootKey = stackalloc byte[LocalVaultGate.VaultRootKeyLength];
        _rng.Fill(deviceSecret);
        _rng.Fill(vaultRootKey);

        PrincipalId owner;
        if (explicitVaultOwner is PrincipalId explicitId && !explicitId.IsZero)
        {
            owner = explicitId;
        }
        else
        {
            Span<byte> fakePub = stackalloc byte[32];
            Span<byte> nonce = stackalloc byte[PrincipalId.CreationNonceLength];
            _rng.Fill(fakePub);
            _rng.Fill(nonce);
            owner = PrincipalId.Derive(PrincipalKind.Domain, SigAlg.Ed25519, fakePub, nonce);
        }

        try
        {
            var blob = _vaultGate.SealVault(owner, passphrase, deviceSecret, vaultRootKey, kdfParameters, idleTimeoutTicks);
            lock (_gate)
            {
                if (_defaultVaultOwner.IsZero)
                {
                    _defaultVaultOwner = owner;
                }
            }

            return (owner, blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(deviceSecret);
            CryptographicOperations.ZeroMemory(vaultRootKey);
        }
    }

    /// <summary>
    /// Installs a previously persisted <see cref="SealedVaultBlob"/> in strictly Locked state
    /// (cold machine boot from persistent disk).
    /// </summary>
    public PrincipalId RestoreSealedVault(SealedVaultBlob sealedBlob, ulong idleTimeoutTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(sealedBlob);
        _vaultGate.InstallSealedVault(sealedBlob, idleTimeoutTicks);
        lock (_gate)
        {
            if (_defaultVaultOwner.IsZero)
            {
                _defaultVaultOwner = sealedBlob.VaultOwner;
            }
        }

        return sealedBlob.VaultOwner;
    }

    /// <summary>
    /// Opcode 0x0209 UnlockDeviceVault: transitions the specified (or default) local user vault from Locked to Unlocked.
    /// </summary>
    public IdentityResult UnlockDeviceVault(
        AuthFactorKind factorKind,
        ReadOnlySpan<byte> credential,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        if (owner.IsZero)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }

        return _vaultGate.Unlock(owner, factorKind, credential, _clock.NowTicks);
    }

    /// <summary>
    /// Opcode 0x0209 LockDeviceVault: locks the specified (or default) local user vault and zeroizes decrypted key material.
    /// </summary>
    public IdentityResult LockDeviceVault(PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        if (owner.IsZero)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }

        return _vaultGate.Lock(owner)
            ? IdentityResult.Ok()
            : IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
    }

    public VaultLockState GetVaultLockState(PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        return owner.IsZero ? VaultLockState.Locked : _vaultGate.GetState(owner, _clock.NowTicks);
    }

    /// <summary>
    /// Strict key isolation guard: private keys NEVER leave IdentityService.
    /// Any attempt to export raw private key material fails closed with ERR(KeyIsolationViolation).
    /// </summary>
    public IdentityResult<byte[]> TryExportPrivateKey(PrincipalId principalId, NodeId? deviceNodeId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = principalId;
        _ = deviceNodeId;
        return IdentityResult.Fail<byte[]>(IdentityErrorCodes.KeyIsolationViolation);
    }

    /// <summary>
    /// Opcode 0x0200 CreateDomain: generates a PQ-agile genesis Root Key, immutable PrincipalId,
    /// DomainManifest, and anchored SignedRoot. Enforces acyclic Sub-Domain hierarchy (max_depth = 16).
    /// </summary>
    public IdentityResult<DomainManifest> CreateDomain(
        PrincipalId parentDomainId = default,
        AutoIntroPolicy autoIntroPolicy = AutoIntroPolicy.Deny,
        SigAlg sigAlg = SigAlg.HybridEd25519MlDsa65,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<DomainManifest>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        var rootKey = SigningKeyPair.Generate(sigAlg);
        Span<byte> nonce = stackalloc byte[PrincipalId.CreationNonceLength];
        _rng.Fill(nonce);
        var domainId = PrincipalId.Derive(PrincipalKind.Domain, sigAlg, rootKey.PublicKey.Span, nonce);
        var recoverySeed = new byte[32];
        _rng.Fill(recoverySeed);

        lock (_gate)
        {
            SubDomainCert? subCert = null;
            var subCertHash = ContentHash.Zero;

            if (!parentDomainId.IsZero)
            {
                if (!_domains.TryGetValue(parentDomainId, out var parent))
                {
                    return IdentityResult.Fail<DomainManifest>(IdentityErrorCodes.UnknownPrincipal);
                }

                if (parent.VaultOwner != owner)
                {
                    return IdentityResult.Fail<DomainManifest>(IdentityErrorCodes.VaultLocked);
                }

                // Depth check: root is depth 1, child of depth 16 would be depth 17 (> MaxDomainDepth = 16).
                var parentDepthRes = ComputeDomainDepthLocked(parentDomainId, forbiddenAncestor: domainId);
                if (!parentDepthRes.Succeeded || parentDepthRes.Value >= SubDomainCert.MaxDomainDepth)
                {
                    return IdentityResult.Fail<DomainManifest>(IdentityErrorCodes.DomainCycle);
                }

                subCert = SubDomainCert.CreateSigned(
                    parentDomainId,
                    domainId,
                    sigAlg,
                    rootKey.PublicKey.Span,
                    issuedTicks: now,
                    notAfterTicks: 0,
                    parent.ActiveRootKey);
                subCertHash = subCert.ComputeHash();
            }

            var manifest = new DomainManifest(
                domainId,
                parentDomainId,
                subCertHash,
                sigAlg,
                rootKey.GetPublicKeyCopy(),
                keyEpoch: 1,
                revocationEpoch: 1,
                autoIntroPolicy,
                seqEpoch: 1,
                clockTicks: now,
                directoryEntries: [],
                revokedMembershipIds: []);

            var signedRoot = HermjollObject.CreateSignedRoot(manifest.ComputeHash(), [], seqEpoch: 1, now, rootKey);
            var record = new DomainRecord(domainId, owner, parentDomainId, subCert, rootKey, manifest, signedRoot, recoverySeed)
            {
                AutoIntroPolicy = autoIntroPolicy,
            };

            _domains[domainId] = record;
            return IdentityResult.Ok(manifest);
        }
    }

    /// <summary>
    /// Re-registers a persisted Domain principal in the local identity directory after a cold reboot
    /// (requires an unlocked vault owned by <paramref name="vaultOwner"/>). No-ops cleanly if already present.
    /// </summary>
    public IdentityResult<DomainManifest> RestoreDomain(
        PrincipalId domainId,
        AutoIntroPolicy autoIntroPolicy = AutoIntroPolicy.AllowMembersToContact,
        SigAlg sigAlg = SigAlg.Ed25519,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<DomainManifest>(lockCheck.ErrorCode);
        }

        if (domainId.IsZero)
        {
            return IdentityResult.Fail<DomainManifest>(IdentityErrorCodes.UnknownPrincipal);
        }

        lock (_gate)
        {
            if (_domains.TryGetValue(domainId, out var existing))
            {
                if (existing.VaultOwner != owner)
                {
                    return IdentityResult.Fail<DomainManifest>(IdentityErrorCodes.VaultLocked);
                }

                return IdentityResult.Ok(existing.Manifest);
            }

            var now = _clock.NowTicks;
            var rootKey = SigningKeyPair.Generate(sigAlg);
            var recoverySeed = new byte[32];
            _rng.Fill(recoverySeed);

            var manifest = new DomainManifest(
                domainId,
                PrincipalId.Zero,
                ContentHash.Zero,
                sigAlg,
                rootKey.GetPublicKeyCopy(),
                keyEpoch: 1,
                revocationEpoch: 1,
                autoIntroPolicy,
                seqEpoch: 1,
                clockTicks: now,
                directoryEntries: [],
                revokedMembershipIds: []);

            var signedRoot = HermjollObject.CreateSignedRoot(manifest.ComputeHash(), [], seqEpoch: 1, now, rootKey);
            var record = new DomainRecord(domainId, owner, PrincipalId.Zero, null, rootKey, manifest, signedRoot, recoverySeed)
            {
                AutoIntroPolicy = autoIntroPolicy,
            };

            _domains[domainId] = record;
            return IdentityResult.Ok(manifest);
        }
    }

    /// <summary>
    /// Validates and updates a Domain's parent link, rejecting cycles (e.g., A -> B -> A) and depth > 16 with ERR(DomainCycle).
    /// </summary>
    public IdentityResult SetDomainParent(PrincipalId childDomainId, PrincipalId newParentDomainId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_domains.TryGetValue(childDomainId, out var child))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (child.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            if (newParentDomainId.IsZero)
            {
                child.ParentDomainId = PrincipalId.Zero;
                child.SubDomainCert = null;
                RebuildDomainManifestLocked(child);
                return IdentityResult.Ok();
            }

            if (newParentDomainId == childDomainId)
            {
                return IdentityResult.Fail(IdentityErrorCodes.DomainCycle);
            }

            if (!_domains.TryGetValue(newParentDomainId, out var parent))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (parent.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            // Walk upward from newParentDomainId: if we hit childDomainId -> cycle!
            var parentDepthRes = ComputeDomainDepthLocked(newParentDomainId, forbiddenAncestor: childDomainId);
            if (!parentDepthRes.Succeeded)
            {
                return IdentityResult.Fail(IdentityErrorCodes.DomainCycle);
            }

            // Also ensure max subtree depth beneath childDomainId does not push total depth > 16.
            var maxSubtreeHeight = ComputeMaxSubtreeHeightLocked(childDomainId);
            if (parentDepthRes.Value + maxSubtreeHeight > SubDomainCert.MaxDomainDepth)
            {
                return IdentityResult.Fail(IdentityErrorCodes.DomainCycle);
            }

            var now = _clock.NowTicks;
            var cert = SubDomainCert.CreateSigned(
                newParentDomainId,
                childDomainId,
                child.ActiveRootKey.Algorithm,
                child.ActiveRootKey.PublicKey.Span,
                now,
                notAfterTicks: 0,
                parent.ActiveRootKey);

            child.ParentDomainId = newParentDomainId;
            child.SubDomainCert = cert;
            RebuildDomainManifestLocked(child);
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// O(depth <= 16) ancestry check returning whether ancestorDomainId is equal to or an ancestor of domainId.
    /// </summary>
    public bool IsDomainDescendantOrEqual(PrincipalId domainId, PrincipalId ancestorDomainId)
    {
        lock (_gate)
        {
            var cur = domainId;
            for (var step = 0; step < SubDomainCert.MaxDomainDepth; step++)
            {
                if (cur == ancestorDomainId)
                {
                    return true;
                }

                if (cur.IsZero || !_domains.TryGetValue(cur, out var rec))
                {
                    return false;
                }

                cur = rec.ParentDomainId;
            }

            return false;
        }
    }

    /// <summary>
    /// Opcode 0x0201 CreatePersona: creates a single-owner Persona owned by ownerDomainId with immutable PrincipalId.
    /// </summary>
    public IdentityResult<PersonaManifest> CreatePersona(
        PrincipalId ownerDomainId,
        ContactPolicy contactPolicy = ContactPolicy.AllowDirectAndSharedDomain,
        SigAlg sigAlg = SigAlg.HybridEd25519MlDsa65,
        string? selfClaimName = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<PersonaManifest>(lockCheck.ErrorCode);
        }

        if (ownerDomainId.IsZero)
        {
            return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.UnknownPrincipal);
        }

        var now = _clock.NowTicks;
        var rootKey = SigningKeyPair.Generate(sigAlg);
        Span<byte> nonce = stackalloc byte[PrincipalId.CreationNonceLength];
        _rng.Fill(nonce);
        var personaId = PrincipalId.Derive(PrincipalKind.Persona, sigAlg, rootKey.PublicKey.Span, nonce);
        var vaultRootKey = new byte[LocalVaultGate.VaultRootKeyLength];
        var recoverySeed = new byte[32];
        _rng.Fill(vaultRootKey);
        _rng.Fill(recoverySeed);

        lock (_gate)
        {
            if (!_domains.TryGetValue(ownerDomainId, out var ownerDomain))
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (ownerDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.VaultLocked);
            }

            var manifest = new PersonaManifest(
                personaId,
                ownerDomainId,
                sigAlg,
                rootKey.GetPublicKeyCopy(),
                keyEpoch: 1,
                revocationEpoch: 1,
                deviceCertHashes: [],
                membershipCertHashes: [],
                contactPolicy,
                seqEpoch: 1,
                clockTicks: now,
                previousRootHash: ContentHash.Zero,
                ownershipTransferCertHash: ContentHash.Zero);

            var signedRoot = HermjollObject.CreateSignedRoot(manifest.ComputeHash(), [], seqEpoch: 1, now, rootKey);
            var record = new PersonaRecord(personaId, owner, ownerDomainId, rootKey, manifest, signedRoot, vaultRootKey, recoverySeed)
            {
                ContactPolicy = contactPolicy,
                SelfClaimName = selfClaimName,
            };

            _personas[personaId] = record;
            if (!_activePersonaByVaultOwner.ContainsKey(owner))
            {
                _activePersonaByVaultOwner[owner] = personaId;
            }

            return IdentityResult.Ok(manifest);
        }
    }

    /// <summary>
    /// Step 1 of Opcode 0x0202 TransferPersonaOwnership: OldDomain signs a TransferOffer.
    /// </summary>
    public IdentityResult<TransferOffer> CreateTransferOffer(
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong notAfterTicks,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<TransferOffer>(lockCheck.ErrorCode);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona) ||
                !_domains.TryGetValue(fromDomainId, out var fromDomain) ||
                !_domains.ContainsKey(toDomainId))
            {
                return IdentityResult.Fail<TransferOffer>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (fromDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<TransferOffer>(IdentityErrorCodes.VaultLocked);
            }

            if (persona.OwnerDomainId != fromDomainId || fromDomainId == toDomainId)
            {
                return IdentityResult.Fail<TransferOffer>(IdentityErrorCodes.InvalidTransfer);
            }

            var offer = TransferOffer.CreateSigned(
                personaId,
                fromDomainId,
                toDomainId,
                persona.SeqEpoch,
                notAfterTicks,
                fromDomain.ActiveRootKey);
            return IdentityResult.Ok(offer);
        }
    }

    /// <summary>
    /// Step 2 of Opcode 0x0202 TransferPersonaOwnership: NewDomain countersigns TransferAccept to form OwnershipTransferCert.
    /// </summary>
    public IdentityResult<OwnershipTransferCert> AcceptTransferOffer(
        TransferOffer offer,
        bool rotatePersonaRootKey = true,
        SigAlg? rotatedSigAlg = null,
        PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<OwnershipTransferCert>(lockCheck.ErrorCode);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(offer.PersonaId, out var persona) ||
                !_domains.TryGetValue(offer.FromDomainId, out var oldDomain) ||
                !_domains.TryGetValue(offer.ToDomainId, out var newDomain))
            {
                return IdentityResult.Fail<OwnershipTransferCert>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (newDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<OwnershipTransferCert>(IdentityErrorCodes.VaultLocked);
            }

            if (!offer.Verify(oldDomain.ActiveRootKey.Algorithm, oldDomain.ActiveRootKey.PublicKey.Span, _clock.NowTicks))
            {
                return IdentityResult.Fail<OwnershipTransferCert>(IdentityErrorCodes.InvalidTransfer);
            }

            var targetAlg = rotatedSigAlg ?? persona.ActiveRootKey.Algorithm;
            SigningKeyPair? rotatedKey = rotatePersonaRootKey ? SigningKeyPair.Generate(targetAlg) : null;
            var accept = TransferAccept.CreateSigned(
                offer,
                newDomain.ActiveRootKey,
                rotatedKey is not null ? rotatedKey.Algorithm : SigAlg.None,
                rotatedKey is not null ? rotatedKey.PublicKey.Span : default);

            if (rotatedKey is not null)
            {
                _pendingRotatedTransferKeys[offer.ComputeHash()] = rotatedKey;
            }

            return IdentityResult.Ok(new OwnershipTransferCert(offer, accept));
        }
    }

    private readonly Dictionary<ContentHash, SigningKeyPair> _pendingRotatedTransferKeys = [];

    /// <summary>
    /// Step 3 of Opcode 0x0202 TransferPersonaOwnership: verifies BOTH OldDomain release AND NewDomain accept
    /// signatures and transitions owner_domain_id while preserving PrincipalId permanently.
    /// </summary>
    public IdentityResult<PersonaManifest> ApplyOwnershipTransfer(OwnershipTransferCert cert, PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(cert);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<PersonaManifest>(lockCheck.ErrorCode);
        }

        if (cert.Offer is null || cert.Accept is null)
        {
            return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.InvalidTransfer);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(cert.Offer.PersonaId, out var persona) ||
                !_domains.TryGetValue(cert.Offer.FromDomainId, out var oldDomain) ||
                !_domains.TryGetValue(cert.Offer.ToDomainId, out var newDomain))
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner && newDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.VaultLocked);
            }

            var verify = cert.Verify(
                persona.OwnerDomainId,
                persona.SeqEpoch,
                oldDomain.ActiveRootKey.Algorithm,
                oldDomain.ActiveRootKey.PublicKey.Span,
                newDomain.ActiveRootKey.Algorithm,
                newDomain.ActiveRootKey.PublicKey.Span,
                _clock.NowTicks);

            if (!verify.Succeeded)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.InvalidTransfer);
            }

            var offerHash = cert.Offer.ComputeHash();
            if (cert.Accept.HasRotatedRootKey)
            {
                if (!_pendingRotatedTransferKeys.TryGetValue(offerHash, out var rotatedKey) ||
                    rotatedKey.Algorithm != cert.Accept.NewRootSigAlg ||
                    !rotatedKey.PublicKey.Span.SequenceEqual(cert.Accept.NewRootPublicKey.Span))
                {
                    return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.InvalidTransfer);
                }

                _pendingRotatedTransferKeys.Remove(offerHash);
                persona.ActiveRootKey = rotatedKey;
                persona.KeyEpoch++;
                persona.RevocationEpoch++;
                RevokeAllDevicesLocked(persona);
            }

            persona.OwnerDomainId = cert.Offer.ToDomainId;
            persona.VaultOwner = newDomain.VaultOwner;
            RebuildPersonaManifestLocked(persona, ownershipTransferCertHash: cert.ComputeHash());
            return IdentityResult.Ok(persona.Manifest);
        }
    }

    /// <summary>
    /// Executes the full two-party TransferOffer + TransferAccept + ApplyOwnershipTransfer ceremony.
    /// </summary>
    public IdentityResult<PersonaManifest> TransferPersonaOwnership(
        PrincipalId personaId,
        PrincipalId fromDomainId,
        PrincipalId toDomainId,
        ulong notAfterTicks,
        bool rotateRootKey = true,
        PrincipalId? vaultOwner = null)
    {
        var offerRes = CreateTransferOffer(personaId, fromDomainId, toDomainId, notAfterTicks, vaultOwner);
        if (!offerRes.Succeeded)
        {
            return IdentityResult.Fail<PersonaManifest>(offerRes.ErrorCode);
        }

        var certRes = AcceptTransferOffer(offerRes.Value!, rotateRootKey, rotatedSigAlg: null, vaultOwner);
        if (!certRes.Succeeded)
        {
            return IdentityResult.Fail<PersonaManifest>(certRes.ErrorCode);
        }

        return ApplyOwnershipTransfer(certRes.Value!, vaultOwner);
    }

    /// <summary>
    /// Opcode 0x0203 IssueMembershipCert: associates an internal or external Persona with a Domain/sub-domain.
    /// </summary>
    public IdentityResult<MembershipCert> IssueMembershipCert(
        PrincipalId domainId,
        PrincipalId personaId,
        ImmutableArray<string> roleTags = default,
        ushort permissionsTemplate = 0,
        ulong notAfterTicks = 0,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<MembershipCert>(lockCheck.ErrorCode);
        }

        lock (_gate)
        {
            if (!_domains.TryGetValue(domainId, out var domain) ||
                !_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail<MembershipCert>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (domain.VaultOwner != owner)
            {
                return IdentityResult.Fail<MembershipCert>(IdentityErrorCodes.VaultLocked);
            }

            var cert = MembershipCert.CreateSigned(
                domainId,
                personaId,
                roleTags,
                permissionsTemplate,
                issuedTicks: _clock.NowTicks,
                notAfterTicks,
                domain.RevocationEpoch,
                domain.ActiveRootKey);

            domain.RevokedMembershipHashes.Remove(cert.ComputeHash());
            domain.ActiveMemberships[personaId] = cert;
            persona.Memberships[domainId] = cert;
            RebuildDomainManifestLocked(domain);
            RebuildPersonaManifestLocked(persona);
            return IdentityResult.Ok(cert);
        }
    }

    /// <summary>
    /// Opcode 0x0203 RevokeMembership: revokes a Persona's membership in a single Domain and cuts
    /// any Domain-derived auto-intro Membranes without affecting ownership or other Domain memberships.
    /// </summary>
    public IdentityResult RevokeMembership(PrincipalId domainId, PrincipalId personaId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_domains.TryGetValue(domainId, out var domain) ||
                !_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (domain.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            if (domain.ActiveMemberships.Remove(personaId, out var cert))
            {
                domain.RevokedMembershipHashes.Add(cert.ComputeHash());
            }

            persona.Memberships.Remove(domainId);

            // Cut any per-Domain auto-intro ContactCaps via their Membrane RevokeHandles in O(1).
            if (domain.AutoIntroMembranesByMember.Remove(personaId, out var handles))
            {
                for (var i = 0; i < handles.Count; i++)
                {
                    handles[i].Revoke();
                }
            }

            RebuildDomainManifestLocked(domain);
            RebuildPersonaManifestLocked(persona);
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Verifies whether personaId currently holds an active, non-revoked, non-expired MembershipCert in domainId.
    /// </summary>
    public bool HasActiveMembership(PrincipalId domainId, PrincipalId personaId, ulong? nowTicks = null)
    {
        var now = nowTicks ?? _clock.NowTicks;
        lock (_gate)
        {
            return HasActiveMembershipLocked(domainId, personaId, now);
        }
    }

    /// <summary>
    /// Checks whether two Personas share any active Domain (including owning Domain membership or explicit MembershipCerts)
    /// and returns that shared DomainId.
    /// </summary>
    public bool TryFindSharedDomain(
        PrincipalId personaA,
        PrincipalId personaB,
        out PrincipalId sharedDomainId,
        Func<DomainManifest, bool>? domainFilter = null,
        ulong? nowTicks = null)
    {
        var now = nowTicks ?? _clock.NowTicks;
        lock (_gate)
        {
            return TryFindSharedDomainLocked(personaA, personaB, domainFilter, now, out sharedDomainId);
        }
    }

    /// <summary>
    /// Opcode 0x0204 EnrollDevice: generates a Tier-2 DeviceSubkey (bound to NodeId), Tier-3 SigningSubkey,
    /// and X25519 + ML-KEM-768 wrapped IdentityVault key slot.
    /// </summary>
    public IdentityResult<EnrolledDeviceInfo> EnrollDevice(
        PrincipalId personaId,
        NodeId deviceNodeId,
        ulong deviceLeaseTicks,
        ulong signingSubkeyLeaseTicks,
        SigAlg sigAlg = SigAlg.HybridEd25519MlDsa65,
        HybridKemKeyPair? deviceKemKeyPair = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<EnrolledDeviceInfo>(lockCheck.ErrorCode);
        }

        if (deviceLeaseTicks == 0 || signingSubkeyLeaseTicks == 0)
        {
            return IdentityResult.Fail<EnrolledDeviceInfo>(IdentityErrorCodes.InvalidCertChain);
        }

        var now = _clock.NowTicks;
        if (!IdentityWireCodec.TryCheckedAddU64(now, deviceLeaseTicks, out var deviceNotAfter) ||
            !IdentityWireCodec.TryCheckedAddU64(now, signingSubkeyLeaseTicks, out var signingNotAfter))
        {
            return IdentityResult.Fail<EnrolledDeviceInfo>(IdentityErrorCodes.InvalidCertChain);
        }

        var deviceKey = SigningKeyPair.Generate(sigAlg);
        var signingKey = SigningKeyPair.Generate(sigAlg);
        HybridKemKeyPair? ownedKem = deviceKemKeyPair is null ? HybridKemKeyPair.Generate() : null;
        var kem = deviceKemKeyPair ?? ownedKem!;

        try
        {
            lock (_gate)
            {
                if (!_personas.TryGetValue(personaId, out var persona))
                {
                    return IdentityResult.Fail<EnrolledDeviceInfo>(IdentityErrorCodes.UnknownPrincipal);
                }

                if (persona.VaultOwner != owner)
                {
                    return IdentityResult.Fail<EnrolledDeviceInfo>(IdentityErrorCodes.VaultLocked);
                }

                var devCert = DeviceDelegationCert.CreateSigned(
                    personaId,
                    deviceNodeId,
                    sigAlg,
                    deviceKey.PublicKey.Span,
                    persona.KeyEpoch,
                    issuedTicks: now,
                    notAfterTicks: deviceNotAfter,
                    persona.ActiveRootKey);

                var signCert = SigningSubkeyCert.CreateSigned(
                    devCert,
                    deviceKey,
                    sigAlg,
                    signingKey.PublicKey.Span,
                    issuedTicks: now,
                    notAfterTicks: signingNotAfter);

                var wrappedVaultKey = HybridKemKeyPair.Seal(kem.X25519PublicKey.Span, kem.MlKemPublicKey.Span, persona.VaultRootKey);
                var keySlot = new VaultKeySlot(deviceNodeId, persona.VaultEpoch, wrappedVaultKey);

                var state = new DeviceKeyState(deviceNodeId, deviceKey, devCert, signingKey, signCert, kem, keySlot);
                ownedKem = null;
                persona.Devices[deviceNodeId] = state;
                persona.PrimaryDeviceNodeId ??= deviceNodeId;
                _deviceNodeToPrincipal[deviceNodeId] = personaId;

                RebuildPersonaManifestLocked(persona);
                return IdentityResult.Ok(new EnrolledDeviceInfo(deviceNodeId, devCert, signCert, keySlot, IsRevoked: false));
            }
        }
        finally
        {
            ownedKem?.Dispose();
        }
    }

    /// <summary>
    /// Opcode 0x0204 RevokeDevice: individually revokes a single DeviceSubkey, bumps revocation_epoch,
    /// and rotates the IdentityVault epoch key for remaining active devices (Section 2.1 &amp; 2.3).
    /// </summary>
    public IdentityResult RevokeDevice(
        PrincipalId personaId,
        NodeId deviceNodeId,
        bool bumpRevocationEpoch = true,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            if (!persona.Devices.TryGetValue(deviceNodeId, out var device))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            device.IsRevoked = true;
            _deviceNodeToPrincipal.Remove(deviceNodeId);
            if (bumpRevocationEpoch)
            {
                persona.RevocationEpoch++;
            }

            // Rotate IdentityVault epoch root key and re-wrap only for non-revoked devices.
            var newVaultRoot = new byte[LocalVaultGate.VaultRootKeyLength];
            _rng.Fill(newVaultRoot);
            CryptographicOperations.ZeroMemory(persona.VaultRootKey);
            persona.VaultRootKey = newVaultRoot;
            persona.VaultEpoch++;

            NodeId? replacementPrimary = null;
            foreach (var d in persona.Devices.Values)
            {
                if (d.IsRevoked)
                {
                    continue;
                }

                replacementPrimary ??= d.NodeId;
                if (d.KemKeyPair is not null)
                {
                    var wrapped = HybridKemKeyPair.Seal(d.KemKeyPair.X25519PublicKey.Span, d.KemKeyPair.MlKemPublicKey.Span, newVaultRoot);
                    d.VaultKeySlot = new VaultKeySlot(d.NodeId, persona.VaultEpoch, wrapped);
                }
            }

            if (persona.PrimaryDeviceNodeId == deviceNodeId)
            {
                persona.PrimaryDeviceNodeId = replacementPrimary;
            }

            RebuildPersonaManifestLocked(persona);
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Renews a Tier-3 SigningSubkey for an enrolled device; fails closed if the device is revoked or expired.
    /// </summary>
    public IdentityResult<SigningSubkeyCert> RenewSigningSubkey(
        PrincipalId personaId,
        NodeId deviceNodeId,
        ulong signingSubkeyLeaseTicks,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<SigningSubkeyCert>(lockCheck.ErrorCode);
        }

        if (signingSubkeyLeaseTicks == 0)
        {
            return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.InvalidCertChain);
        }

        var now = _clock.NowTicks;
        if (!IdentityWireCodec.TryCheckedAddU64(now, signingSubkeyLeaseTicks, out var signingNotAfter))
        {
            return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.InvalidCertChain);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona) ||
                !persona.Devices.TryGetValue(deviceNodeId, out var device))
            {
                return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.VaultLocked);
            }

            if (device.IsRevoked)
            {
                return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.DeviceRevoked);
            }

            var devCheck = device.DeviceCert.Verify(persona.ActiveRootKey.Algorithm, persona.ActiveRootKey.PublicKey.Span, now, persona.Id);
            if (!devCheck.Succeeded)
            {
                return IdentityResult.Fail<SigningSubkeyCert>(IdentityErrorCodes.InvalidCertChain);
            }

            var newSubkey = SigningKeyPair.Generate(device.DeviceKey.Algorithm);
            var newCert = SigningSubkeyCert.CreateSigned(
                device.DeviceCert,
                device.DeviceKey,
                newSubkey.Algorithm,
                newSubkey.PublicKey.Span,
                now,
                signingNotAfter);

            device.SigningSubkey = newSubkey;
            device.SigningCert = newCert;
            device.HistoricalSigningCerts.Add(newCert);
            return IdentityResult.Ok(newCert);
        }
    }

    /// <summary>
    /// Opcode 0x0205 SignObject: signs a content-addressed SignedRoot inside IdentityService using
    /// the Persona's active Tier-3 SigningSubkey (raw private keys never leave IdentityService).
    /// </summary>
    public IdentityResult<SignedRootArtifact> SignObject(
        PrincipalId personaId,
        ContentHash targetRootHash,
        ReadOnlySpan<ContentHash> previousRootHashes,
        ulong seqEpoch,
        NodeId? deviceNodeId = null,
        uint namespaceTag = 0,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<SignedRootArtifact>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail<SignedRootArtifact>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail<SignedRootArtifact>(IdentityErrorCodes.VaultLocked);
            }

            var signerRes = ResolveActiveSigningKeyLocked(personaId, deviceNodeId, now);
            if (!signerRes.Succeeded)
            {
                return IdentityResult.Fail<SignedRootArtifact>(signerRes.ErrorCode);
            }

            var (signer, devCert, signCert) = signerRes.Value!;
            var signedRoot = HermjollObject.CreateSignedRoot(
                targetRootHash,
                previousRootHashes,
                seqEpoch,
                now,
                signer,
                namespaceTag);

            return IdentityResult.Ok(new SignedRootArtifact(signedRoot, devCert, signCert));
        }
    }

    /// <summary>
    /// Opcode 0x0205 SignPayload: signs an arbitrary domain-separated digest inside IdentityService
    /// (used by PaymentService to sign PriceQuotes and PaymentVouchers without ever touching private keys).
    /// </summary>
    public IdentityResult<SignedPayloadResult> SignPayload(
        PrincipalId principalId,
        ReadOnlySpan<byte> digest,
        NodeId? deviceNodeId = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<SignedPayloadResult>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (_domains.TryGetValue(principalId, out var domain))
            {
                if (domain.VaultOwner != owner)
                {
                    return IdentityResult.Fail<SignedPayloadResult>(IdentityErrorCodes.VaultLocked);
                }

                var sig = domain.ActiveRootKey.Sign(digest);
                return IdentityResult.Ok(new SignedPayloadResult(
                    domain.ActiveRootKey.Algorithm,
                    domain.ActiveRootKey.GetPublicKeyCopy(),
                    sig,
                    DeviceCert: null,
                    SigningCert: null));
            }

            if (!_personas.TryGetValue(principalId, out var persona))
            {
                return IdentityResult.Fail<SignedPayloadResult>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail<SignedPayloadResult>(IdentityErrorCodes.VaultLocked);
            }

            var signerRes = ResolveActiveSigningKeyLocked(principalId, deviceNodeId, now);
            if (!signerRes.Succeeded)
            {
                return IdentityResult.Fail<SignedPayloadResult>(signerRes.ErrorCode);
            }

            var (signer, devCert, signCert) = signerRes.Value!;
            var signature = signer.Sign(digest);
            return IdentityResult.Ok(new SignedPayloadResult(
                signer.Algorithm,
                signer.GetPublicKeyCopy(),
                signature,
                devCert,
                signCert));
        }
    }

    /// <summary>
    /// Opcode 0x0205 MintCapToken: mints an attenuated PQ-signed HCAP CapToken using the Persona's active
    /// Tier-3 SigningSubkey and current revocation_epoch.
    /// </summary>
    public IdentityResult<MintedCapTokenArtifact> MintCapToken(
        PrincipalId issuerPersonaId,
        FlipAddr targetFlipAddr,
        CapPermissions basePerms,
        ulong notAfterTicks,
        OsResourceKind resourceKind,
        CapTokenFlags flags,
        ContentHash initialHolderPubKeyHash,
        ImmutableArray<Caveat> initialCaveats = default,
        NodeId? deviceNodeId = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<MintedCapTokenArtifact>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(issuerPersonaId, out var persona))
            {
                return IdentityResult.Fail<MintedCapTokenArtifact>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail<MintedCapTokenArtifact>(IdentityErrorCodes.VaultLocked);
            }

            var signerRes = ResolveActiveSigningKeyLocked(issuerPersonaId, deviceNodeId, now);
            if (!signerRes.Succeeded)
            {
                return IdentityResult.Fail<MintedCapTokenArtifact>(signerRes.ErrorCode);
            }

            var (signer, devCert, signCert) = signerRes.Value!;
            var tokenRes = CapToken.IssueRoot(
                signer,
                targetFlipAddr,
                basePerms,
                persona.RevocationEpoch,
                notAfterTicks,
                _nextTokenNonce++,
                resourceKind,
                flags,
                initialHolderPubKeyHash,
                initialCaveats);

            if (!tokenRes.Succeeded)
            {
                return IdentityResult.Fail<MintedCapTokenArtifact>(IdentityErrorCodes.InvalidCertChain);
            }

            return IdentityResult.Ok(new MintedCapTokenArtifact(tokenRes.Value!, devCert, signCert));
        }
    }

    /// <summary>
    /// O(1) verification of a 3-tier device certificate chain (Root -> DeviceDelegationCert -> SigningSubkeyCert)
    /// and optionally a signed digest produced by that SigningSubkey.
    /// </summary>
    public IdentityResult VerifyThreeTierChain(
        PrincipalId personaId,
        DeviceDelegationCert deviceCert,
        SigningSubkeyCert signingCert,
        ReadOnlySpan<byte> signedDigest = default,
        ReadOnlySpan<byte> signature = default,
        ulong? nowTicks = null)
    {
        ArgumentNullException.ThrowIfNull(deviceCert);
        ArgumentNullException.ThrowIfNull(signingCert);

        var now = nowTicks ?? _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            var isRevoked = persona.Devices.TryGetValue(deviceCert.DeviceNodeId, out var devState) && devState.IsRevoked;
            var chainRes = SigningSubkeyCert.VerifyThreeTierChain(
                persona.ActiveRootKey.Algorithm,
                persona.ActiveRootKey.PublicKey.Span,
                deviceCert,
                signingCert,
                isRevoked,
                now,
                expectedPrincipalId: personaId);

            if (!chainRes.Succeeded)
            {
                return chainRes;
            }

            if (!signedDigest.IsEmpty)
            {
                if (!SigningKeyPair.Verify(signingCert.SigningSigAlg, signingCert.SigningPublicKey.Span, signedDigest, signature))
                {
                    return IdentityResult.Fail(IdentityErrorCodes.InvalidCertChain);
                }
            }

            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Verifies a signature against any active signing key (Root or non-revoked active Tier-3 SigningSubkey)
    /// belonging to the specified PrincipalId. Used by PaymentService for O(1) PriceQuote &amp; PaymentVoucher verification.
    /// </summary>
    public bool VerifyPrincipalSignature(
        PrincipalId principalId,
        SigAlg sigAlg,
        ReadOnlySpan<byte> digest,
        ReadOnlySpan<byte> signature,
        ulong? nowTicks = null)
    {
        var effectiveTicks = nowTicks ?? _clock.NowTicks;
        lock (_gate)
        {
            if (_domains.TryGetValue(principalId, out var domain))
            {
                return domain.ActiveRootKey.Algorithm == sigAlg &&
                       SigningKeyPair.Verify(sigAlg, domain.ActiveRootKey.PublicKey.Span, digest, signature);
            }

            if (!_personas.TryGetValue(principalId, out var persona))
            {
                return false;
            }

            if (persona.ActiveRootKey.Algorithm == sigAlg &&
                SigningKeyPair.Verify(sigAlg, persona.ActiveRootKey.PublicKey.Span, digest, signature))
            {
                return true;
            }

            foreach (var device in persona.Devices.Values)
            {
                if (device.IsRevoked)
                {
                    continue;
                }

                // DeviceDelegationCert must chain to the Persona's active root key and be valid at effectiveTicks.
                if (device.DeviceCert.IssuedTicks > effectiveTicks ||
                    !device.DeviceCert.Verify(persona.ActiveRootKey.Algorithm, persona.ActiveRootKey.PublicKey.Span, effectiveTicks, persona.Id).Succeeded)
                {
                    continue;
                }

                // Check active and historical non-revoked SigningSubkeyCerts valid at effectiveTicks (supports
                // settling/disputing vouchers issued prior to routine SigningSubkey renewal).
                for (var i = device.HistoricalSigningCerts.Count - 1; i >= 0; i--)
                {
                    var cert = device.HistoricalSigningCerts[i];
                    if (cert.SigningSigAlg == sigAlg &&
                        effectiveTicks >= cert.IssuedTicks &&
                        effectiveTicks <= cert.NotAfterTicks &&
                        SigningKeyPair.Verify(sigAlg, cert.SigningPublicKey.Span, digest, signature))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Opcode 0x0206 Direct Grant: grantor directly issues an attenuated, Membrane-revocable ContactCap/CommentCap.
    /// </summary>
    public IdentityResult<IntroductionGrant> GrantDirectIntroduction(
        PrincipalId grantorId,
        PrincipalId recipientId,
        IntroductionCapKind grantedCaps,
        string namespacePrefix = "/",
        ulong leaseTicks = 86_400_000,
        (uint MaxOps, ulong WindowTicks)? rateLimit = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<IntroductionGrant>(lockCheck.ErrorCode);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(grantorId, out var grantor))
            {
                return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (grantor.VaultOwner != owner)
            {
                return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.VaultLocked);
            }

            return MintIntroductionGrantLocked(
                grantorId,
                recipientId,
                grantedCaps,
                namespacePrefix,
                leaseTicks,
                rateLimit,
                vouchHash: ContentHash.Zero,
                sharedDomainId: PrincipalId.Zero);
        }
    }

    /// <summary>
    /// Opcode 0x0206 Step 1 RequestIntroduction: requester asks a mutual acquaintance (introducer)
    /// to introduce them to target. Requires requester to already be authorized to contact introducer.
    /// </summary>
    public IdentityResult<IntroductionRequest> RequestIntroduction(
        PrincipalId requesterId,
        PrincipalId introducerId,
        PrincipalId targetId,
        string reason,
        IntroductionCapKind requestedCaps = IntroductionCapKind.ContactCap,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<IntroductionRequest>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(requesterId, out var requester) ||
                !_personas.ContainsKey(introducerId) ||
                !_personas.ContainsKey(targetId))
            {
                return IdentityResult.Fail<IntroductionRequest>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (requester.VaultOwner != owner)
            {
                return IdentityResult.Fail<IntroductionRequest>(IdentityErrorCodes.VaultLocked);
            }

            // Requester must already hold ContactCap (or shared-Domain auto-intro) to contact the introducer!
            if (!AuthorizeInteractionLocked(requesterId, introducerId, IntroductionCapKind.ContactCap, namespacePath: null, explicitGrant: null, now).Succeeded)
            {
                return IdentityResult.Fail<IntroductionRequest>(IdentityErrorCodes.IntroductionRequired);
            }

            var signerRes = ResolveActiveSigningKeyLocked(requesterId, requestedDeviceNodeId: null, now);
            if (!signerRes.Succeeded)
            {
                return IdentityResult.Fail<IntroductionRequest>(signerRes.ErrorCode);
            }

            var request = IntroductionRequest.CreateSigned(
                requesterId,
                introducerId,
                targetId,
                reason,
                requestedCaps,
                now,
                signerRes.Value!.Signer);
            return IdentityResult.Ok(request);
        }
    }

    /// <summary>
    /// Opcode 0x0206 Step 2 VouchIntroduction: introducer signs an IntroductionVouch for target.
    /// Requires introducer to already be authorized to contact target; records verified vouch for Zooko-safe provenance.
    /// </summary>
    public IdentityResult<IntroductionVouch> VouchIntroduction(
        IntroductionRequest request,
        string note,
        ulong leaseTicks = 86_400_000,
        PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<IntroductionVouch>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        if (leaseTicks == 0 || !IdentityWireCodec.TryCheckedAddU64(now, leaseTicks, out var vouchNotAfter))
        {
            return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.InvalidCertChain);
        }

        lock (_gate)
        {
            if (!_personas.ContainsKey(request.RequesterId) ||
                !_personas.TryGetValue(request.IntroducerId, out var introducer) ||
                !_personas.TryGetValue(request.TargetId, out var target))
            {
                return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (introducer.VaultOwner != owner)
            {
                return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.VaultLocked);
            }

            if (!VerifyPrincipalSignatureLocked(request.RequesterId, request.SigAlg, request.SignerPublicKey.Span, now))
            {
                return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.InvalidCertChain);
            }

            if (!request.Verify(request.SigAlg, request.SignerPublicKey.Span))
            {
                return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.InvalidCertChain);
            }

            // Introducer must be authorized to contact target!
            if (!AuthorizeInteractionLocked(request.IntroducerId, request.TargetId, IntroductionCapKind.ContactCap, namespacePath: null, explicitGrant: null, now).Succeeded)
            {
                return IdentityResult.Fail<IntroductionVouch>(IdentityErrorCodes.IntroductionRequired);
            }

            var signerRes = ResolveActiveSigningKeyLocked(request.IntroducerId, requestedDeviceNodeId: null, now);
            if (!signerRes.Succeeded)
            {
                return IdentityResult.Fail<IntroductionVouch>(signerRes.ErrorCode);
            }

            var vouch = IntroductionVouch.CreateSigned(
                request.RequesterId,
                request.TargetId,
                request.IntroducerId,
                note,
                request.RequestedCaps,
                now,
                vouchNotAfter,
                signerRes.Value!.Signer);

            // Store verified introduction provenance for target's Zooko-safe DisplayIdentity resolution.
            target.VerifiedVouchesByRequester[request.RequesterId] = vouch;
            return IdentityResult.Ok(vouch);
        }
    }

    /// <summary>
    /// Opcode 0x0206 Step 3 AcceptIntroduction: target verifies the introducer's vouch and mints a revocable ContactCap/CommentCap.
    /// </summary>
    public IdentityResult<IntroductionGrant> AcceptIntroduction(
        IntroductionVouch vouch,
        string namespacePrefix = "/",
        ulong leaseTicks = 86_400_000,
        (uint MaxOps, ulong WindowTicks)? rateLimit = null,
        PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(vouch);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<IntroductionGrant>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.ContainsKey(vouch.RequesterId) ||
                !_personas.ContainsKey(vouch.IntroducerId) ||
                !_personas.TryGetValue(vouch.TargetId, out var target))
            {
                return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (target.VaultOwner != owner)
            {
                return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.VaultLocked);
            }

            if (!VerifyPrincipalSignatureLocked(vouch.IntroducerId, vouch.SigAlg, vouch.IntroducerPublicKey.Span, now) ||
                !vouch.Verify(vouch.SigAlg, vouch.IntroducerPublicKey.Span, now))
            {
                return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.InvalidCertChain);
            }

            return MintIntroductionGrantLocked(
                vouch.TargetId,
                vouch.RequesterId,
                vouch.RequestedCaps,
                namespacePrefix,
                leaseTicks,
                rateLimit,
                vouchHash: vouch.ComputeHash(),
                sharedDomainId: PrincipalId.Zero);
        }
    }

    /// <summary>
    /// Declines a pending introduction vouch, issuing zero capability.
    /// </summary>
    public IdentityResult DeclineIntroduction(IntroductionVouch vouch, PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(vouch);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(vouch.TargetId, out var target))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (target.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            target.VerifiedVouchesByRequester.Remove(vouch.RequesterId);
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Enforces global anti-spam ContactCap authorization: succeeds only via valid ContactCap grant
    /// or shared-Domain AutoIntroPolicy; otherwise fails closed with ERR(IntroductionRequired).
    /// </summary>
    public IdentityResult AuthorizeContact(
        PrincipalId senderId,
        PrincipalId recipientId,
        IntroductionGrant? explicitGrant = null)
    {
        var now = _clock.NowTicks;
        lock (_gate)
        {
            return AuthorizeInteractionLocked(senderId, recipientId, IntroductionCapKind.ContactCap, namespacePath: null, explicitGrant, now);
        }
    }

    /// <summary>
    /// Enforces global anti-abuse CommentCap authorization on a specified NamespacePrefix:
    /// succeeds only via valid CommentCap grant or shared-Domain AutoIntroPolicy; otherwise fails with ERR(IntroductionRequired).
    /// </summary>
    public IdentityResult AuthorizeComment(
        PrincipalId authorId,
        PrincipalId contentOwnerId,
        string namespacePath,
        IntroductionGrant? explicitGrant = null)
    {
        ArgumentNullException.ThrowIfNull(namespacePath);
        var now = _clock.NowTicks;
        lock (_gate)
        {
            return AuthorizeInteractionLocked(authorId, contentOwnerId, IntroductionCapKind.CommentCap, namespacePath, explicitGrant, now);
        }
    }

    /// <summary>
    /// Opcode 0x0207 SetPetname: sets a user-controlled local petname inside viewerId's PetnameBook (Layer 1 highest trust).
    /// </summary>
    public IdentityResult SetPetname(
        PrincipalId viewerId,
        PrincipalId targetPrincipalId,
        string petname,
        PrincipalId? vaultOwner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(petname);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(viewerId, out var viewer))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (viewer.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            if (!_personas.ContainsKey(targetPrincipalId) && !_domains.ContainsKey(targetPrincipalId))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            viewer.PetnameBook[targetPrincipalId] = petname;
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Registers a PQ-signed DomainDirectoryEntry inside domainId (Layer 2 scoped trust).
    /// </summary>
    public IdentityResult<DomainDirectoryEntry> RegisterDomainDirectoryEntry(
        PrincipalId domainId,
        PrincipalId personaId,
        string directoryName,
        PrincipalId? vaultOwner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryName);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<DomainDirectoryEntry>(lockCheck.ErrorCode);
        }

        lock (_gate)
        {
            if (!_domains.TryGetValue(domainId, out var domain) ||
                !_personas.ContainsKey(personaId))
            {
                return IdentityResult.Fail<DomainDirectoryEntry>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (domain.VaultOwner != owner)
            {
                return IdentityResult.Fail<DomainDirectoryEntry>(IdentityErrorCodes.VaultLocked);
            }

            var entry = DomainDirectoryEntry.CreateSigned(domainId, personaId, directoryName, _clock.NowTicks, domain.ActiveRootKey);
            domain.DirectoryByName[directoryName] = entry;
            domain.DirectoryByPersona[personaId] = entry;
            RebuildDomainManifestLocked(domain);
            return IdentityResult.Ok(entry);
        }
    }

    /// <summary>
    /// Updates a Persona's unverified self-claimed display name hint (Layer 4 only — NEVER spoofs local petnames).
    /// </summary>
    public IdentityResult SetSelfClaimName(PrincipalId personaId, string selfClaimName, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            persona.SelfClaimName = selfClaimName;
            return IdentityResult.Ok();
        }
    }

    /// <summary>
    /// Opcode 0x0207 ResolveDisplayIdentity: Zooko-safe O(1) resolution in strict trust order:
    /// 1. Local Petname -> 2. Domain Directory Name -> 3. Verified Introduction Provenance -> 4. Unverified Self-Claim + Fingerprint.
    /// A remote self-claim matching a local petname NEVER masquerades as Layer 1.
    /// </summary>
    public IdentityResult<DisplayIdentity> ResolveDisplayIdentity(PrincipalId viewerId, PrincipalId targetId)
    {
        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(viewerId, out var viewer))
            {
                return IdentityResult.Fail<DisplayIdentity>(IdentityErrorCodes.UnknownPrincipal);
            }

            var targetIsPersona = _personas.TryGetValue(targetId, out var targetPersona);
            var targetIsDomain = _domains.ContainsKey(targetId);
            if (!targetIsPersona && !targetIsDomain)
            {
                return IdentityResult.Fail<DisplayIdentity>(IdentityErrorCodes.UnknownPrincipal);
            }

            var fingerprint = targetId.ToShortFingerprint();

            // Layer 1: Local Petname (highest trust — strictly viewer-controlled).
            if (viewer.PetnameBook.TryGetValue(targetId, out var petname))
            {
                return IdentityResult.Ok(new DisplayIdentity(
                    targetId,
                    DisplayIdentityLayer.LocalPetname,
                    DisplayText: petname,
                    fingerprint,
                    LocalPetname: petname));
            }

            // Layer 2: Signed DomainDirectoryEntry in a Domain the viewer owns/belongs to.
            if (targetIsPersona)
            {
                // Check viewer's owning domain first, then explicit memberships.
                if (TryResolveDomainDirectoryLocked(viewer, viewer.OwnerDomainId, targetId, out var dirIdentity) ||
                    TryResolveFromViewerMembershipsLocked(viewer, targetId, now, out dirIdentity))
                {
                    return IdentityResult.Ok(dirIdentity!);
                }

                // Layer 3: Verified IntroductionVouch from an introducer in viewer's PetnameBook.
                if (viewer.VerifiedVouchesByRequester.TryGetValue(targetId, out var vouch) &&
                    viewer.PetnameBook.TryGetValue(vouch.IntroducerId, out var introducerPetname) &&
                    vouch.NotAfterTicks >= now)
                {
                    var label = string.IsNullOrWhiteSpace(targetPersona!.SelfClaimName)
                        ? fingerprint
                        : targetPersona.SelfClaimName;
                    return IdentityResult.Ok(new DisplayIdentity(
                        targetId,
                        DisplayIdentityLayer.IntroductionProvenance,
                        DisplayText: $"{label} (introduced by {introducerPetname})",
                        fingerprint,
                        IntroducerDisplayName: introducerPetname,
                        SelfClaimName: targetPersona.SelfClaimName));
                }
            }

            // Layer 4: Unverified Self-Claim + Fingerprint (explicitly marked "~name [xxxx-xxxx]").
            var selfClaim = targetIsPersona && !string.IsNullOrWhiteSpace(targetPersona!.SelfClaimName)
                ? targetPersona.SelfClaimName
                : "unknown";
            return IdentityResult.Ok(new DisplayIdentity(
                targetId,
                DisplayIdentityLayer.UnverifiedSelfClaim,
                DisplayText: $"~{selfClaim} [{fingerprint}]",
                fingerprint,
                SelfClaimName: targetIsPersona ? targetPersona!.SelfClaimName : null));
        }
    }

    /// <summary>
    /// Opcode 0x0208 SwitchActivePersona: switches active Persona context for the unlocked vault owner
    /// with strict multi-user vault isolation (fails with ERR(VaultLocked) if locked or owned by another vault).
    /// </summary>
    public IdentityResult SwitchActivePersona(PrincipalId personaId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
            }

            // Multi-user local vault isolation: unlocking Vault A cannot switch into Vault B's Persona.
            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            _activePersonaByVaultOwner[owner] = personaId;
            return IdentityResult.Ok();
        }
    }

    public PrincipalId GetActivePersona(PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        lock (_gate)
        {
            return _activePersonaByVaultOwner.GetValueOrDefault(owner, PrincipalId.Zero);
        }
    }

    /// <summary>
    /// Opcode 0x020A ResetOwnedPersonaKey: owning Domain signs a PersonaKeyResetCert to recover
    /// an owned Persona that lost all its devices. Strictly rejects any non-owning Domain with ERR(InvalidCertChain).
    /// </summary>
    public IdentityResult<PersonaKeyResetCert> ResetOwnedPersonaKey(
        PrincipalId personaId,
        PrincipalId signingDomainId,
        NodeId newDeviceNodeId,
        ulong newDeviceLeaseTicks,
        ulong minDelayTicks = 0,
        SigAlg? newSigAlg = null,
        PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<PersonaKeyResetCert>(lockCheck.ErrorCode);
        }

        if (newDeviceLeaseTicks == 0)
        {
            return IdentityResult.Fail<PersonaKeyResetCert>(IdentityErrorCodes.InvalidCertChain);
        }

        var now = _clock.NowTicks;
        if (!IdentityWireCodec.TryCheckedAddU64(now, newDeviceLeaseTicks, out var newDeviceNotAfter) ||
            !IdentityWireCodec.TryCheckedAddU64(now, minDelayTicks, out _))
        {
            return IdentityResult.Fail<PersonaKeyResetCert>(IdentityErrorCodes.InvalidCertChain);
        }

        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona) ||
                !_domains.TryGetValue(signingDomainId, out var signingDomain))
            {
                return IdentityResult.Fail<PersonaKeyResetCert>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (signingDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<PersonaKeyResetCert>(IdentityErrorCodes.VaultLocked);
            }

            // Negative control: non-owning Domain (even one with MembershipCert) MUST fail with InvalidCertChain!
            if (persona.OwnerDomainId != signingDomainId)
            {
                return IdentityResult.Fail<PersonaKeyResetCert>(IdentityErrorCodes.InvalidCertChain);
            }

            var alg = newSigAlg ?? persona.ActiveRootKey.Algorithm;
            var newRootKey = SigningKeyPair.Generate(alg);
            var newDeviceKey = SigningKeyPair.Generate(alg);
            var newSigningSubkey = SigningKeyPair.Generate(alg);

            var newDeviceCert = DeviceDelegationCert.CreateSigned(
                personaId,
                newDeviceNodeId,
                alg,
                newDeviceKey.PublicKey.Span,
                persona.KeyEpoch + 1,
                now,
                newDeviceNotAfter,
                newRootKey);

            var newSigningCert = SigningSubkeyCert.CreateSigned(
                newDeviceCert,
                newDeviceKey,
                alg,
                newSigningSubkey.PublicKey.Span,
                now,
                newDeviceNotAfter);

            var resetCert = PersonaKeyResetCert.CreateSigned(
                personaId,
                signingDomainId,
                alg,
                newRootKey.PublicKey.Span,
                newDeviceCert,
                minDelayTicks,
                now,
                signingDomain.ActiveRootKey);

            var pending = new PendingPersonaKeyReset(resetCert, newRootKey, newDeviceKey, newSigningSubkey, newSigningCert);
            if (minDelayTicks == 0)
            {
                ApplyPersonaKeyResetLocked(persona, pending);
            }
            else
            {
                persona.PendingKeyReset = pending;
            }

            return IdentityResult.Ok(resetCert);
        }
    }

    /// <summary>
    /// Broadcasts a signed CancelKeyReset using the Persona's prior uncompromised key within min_delay_ticks.
    /// </summary>
    public IdentityResult<CancelKeyReset> CancelOwnedPersonaKeyReset(PrincipalId personaId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<CancelKeyReset>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail<CancelKeyReset>(IdentityErrorCodes.InvalidCertChain);
            }

            if (persona.VaultOwner != owner)
            {
                return IdentityResult.Fail<CancelKeyReset>(IdentityErrorCodes.VaultLocked);
            }

            if (persona.PendingKeyReset is null)
            {
                return IdentityResult.Fail<CancelKeyReset>(IdentityErrorCodes.InvalidCertChain);
            }

            var pending = persona.PendingKeyReset;
            if (!pending.Cert.TryGetEffectiveAtTicks(out var effectiveAt) || now >= effectiveAt)
            {
                return IdentityResult.Fail<CancelKeyReset>(IdentityErrorCodes.InvalidCertChain);
            }

            var cancel = CancelKeyReset.CreateSigned(pending.Cert.ComputeHash(), personaId, now, persona.ActiveRootKey);
            pending.IsCancelled = true;
            persona.PendingKeyReset = null;
            return IdentityResult.Ok(cancel);
        }
    }

    /// <summary>
    /// Finalizes a time-locked PersonaKeyResetCert once min_delay_ticks have elapsed without cancellation.
    /// Fails with ERR(RecoveryThresholdNotMet) while time-lock is still active.
    /// </summary>
    public IdentityResult<PersonaManifest> FinalizeOwnedPersonaKeyReset(PrincipalId personaId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<PersonaManifest>(lockCheck.ErrorCode);
        }

        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!_personas.TryGetValue(personaId, out var persona))
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.InvalidCertChain);
            }

            if (!_domains.TryGetValue(persona.OwnerDomainId, out var ownerDomain))
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (persona.VaultOwner != owner && ownerDomain.VaultOwner != owner)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.VaultLocked);
            }

            if (persona.PendingKeyReset is null || persona.PendingKeyReset.IsCancelled)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.InvalidCertChain);
            }

            var pending = persona.PendingKeyReset;
            if (!pending.Cert.TryGetEffectiveAtTicks(out var effectiveAt) || now < effectiveAt)
            {
                return IdentityResult.Fail<PersonaManifest>(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            var verify = pending.Cert.Verify(
                persona.OwnerDomainId,
                ownerDomain.ActiveRootKey.Algorithm,
                ownerDomain.ActiveRootKey.PublicKey.Span,
                now);
            if (!verify.Succeeded)
            {
                return IdentityResult.Fail<PersonaManifest>(verify.ErrorCode);
            }

            ApplyPersonaKeyResetLocked(persona, pending);
            persona.PendingKeyReset = null;
            return IdentityResult.Ok(persona.Manifest);
        }
    }

    /// <summary>
    /// Configures an M-of-N Shamir + Hybrid KEM (X25519 + ML-KEM-768) guardian RecoveryPolicy
    /// for a Domain or Persona with an optional cancelable time-lock delay.
    /// </summary>
    public IdentityResult<RecoveryPolicy> ConfigureRecoveryPolicy(
        PrincipalId targetPrincipalId,
        int thresholdM,
        IReadOnlyList<(PrincipalId GuardianId, ReadOnlyMemory<byte> X25519Pub, ReadOnlyMemory<byte> MlKemPub)> guardians,
        ulong timeLockDelayTicks = 0,
        PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(guardians);
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return IdentityResult.Fail<RecoveryPolicy>(lockCheck.ErrorCode);
        }

        if (thresholdM < 2 || thresholdM > guardians.Count)
        {
            return IdentityResult.Fail<RecoveryPolicy>(IdentityErrorCodes.RecoveryThresholdNotMet);
        }

        lock (_gate)
        {
            if (_domains.TryGetValue(targetPrincipalId, out var domain))
            {
                if (domain.VaultOwner != owner)
                {
                    return IdentityResult.Fail<RecoveryPolicy>(IdentityErrorCodes.VaultLocked);
                }

                var policy = RecoveryPolicy.Create(targetPrincipalId, domain.RootRecoverySeed, thresholdM, guardians, timeLockDelayTicks, _rng);
                domain.RecoveryPolicy = policy;
                return IdentityResult.Ok(policy);
            }

            if (_personas.TryGetValue(targetPrincipalId, out var persona))
            {
                if (persona.VaultOwner != owner)
                {
                    return IdentityResult.Fail<RecoveryPolicy>(IdentityErrorCodes.VaultLocked);
                }

                var policy = RecoveryPolicy.Create(targetPrincipalId, persona.RootRecoverySeed, thresholdM, guardians, timeLockDelayTicks, _rng);
                persona.RecoveryPolicy = policy;
                return IdentityResult.Ok(policy);
            }

            return IdentityResult.Fail<RecoveryPolicy>(IdentityErrorCodes.UnknownPrincipal);
        }
    }

    /// <summary>
    /// Initiates M-of-N guardian recovery by reconstructing the root seed from guardian shares.
    /// Fewer than M valid shares fails with ERR(RecoveryThresholdNotMet). If timeLockDelayTicks == 0, rotates immediately;
    /// otherwise starts a cancelable time-lock window.
    /// </summary>
    public IdentityResult<RootKeyRotationCert> InitiateGuardianRecovery(
        PrincipalId targetPrincipalId,
        ReadOnlySpan<ShamirShare> guardianShares,
        SigAlg? newSigAlg = null)
    {
        var now = _clock.NowTicks;
        lock (_gate)
        {
            RecoveryPolicy? policy;
            SigAlg currentAlg;
            if (_domains.TryGetValue(targetPrincipalId, out var domain))
            {
                policy = domain.RecoveryPolicy;
                currentAlg = domain.ActiveRootKey.Algorithm;
            }
            else if (_personas.TryGetValue(targetPrincipalId, out var persona))
            {
                policy = persona.RecoveryPolicy;
                currentAlg = persona.ActiveRootKey.Algorithm;
            }
            else
            {
                return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.UnknownPrincipal);
            }

            if (policy is null)
            {
                return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            var seedRes = policy.TryReconstructRootSeed(guardianShares);
            if (!seedRes.Succeeded)
            {
                return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            CryptographicOperations.ZeroMemory(seedRes.Value!);

            if (!IdentityWireCodec.TryCheckedAddU64(now, policy.TimeLockDelayTicks, out var effectiveAfter))
            {
                return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            var alg = newSigAlg ?? currentAlg;
            var newRootKey = SigningKeyPair.Generate(alg);
            var rotId = ContentHash.ComputeSha256(newRootKey.PublicKey.Span);
            var cert = new RootKeyRotationCert(
                rotId,
                targetPrincipalId,
                alg,
                newRootKey.GetPublicKeyCopy(),
                now,
                effectiveAfter,
                IsCancelled: false,
                IsFinalized: policy.TimeLockDelayTicks == 0);

            var pending = new PendingGuardianRotation(cert, newRootKey);
            if (_domains.TryGetValue(targetPrincipalId, out var d))
            {
                if (policy.TimeLockDelayTicks == 0)
                {
                    ApplyDomainRootRotationLocked(d, newRootKey);
                }
                else
                {
                    d.PendingRotation = pending;
                }
            }
            else if (_personas.TryGetValue(targetPrincipalId, out var p))
            {
                if (policy.TimeLockDelayTicks == 0)
                {
                    ApplyPersonaRootRotationLocked(p, newRootKey);
                }
                else
                {
                    p.PendingRotation = pending;
                }
            }

            return IdentityResult.Ok(cert);
        }
    }

    /// <summary>
    /// Cancels a coerced time-locked M-of-N guardian recovery using the live Root Key before EffectiveAfterTicks.
    /// </summary>
    public IdentityResult CancelGuardianRecovery(PrincipalId targetPrincipalId, PrincipalId? vaultOwner = null)
    {
        var owner = ResolveVaultOwner(vaultOwner);
        var lockCheck = EnsureVaultUnlocked(owner);
        if (!lockCheck.Succeeded)
        {
            return lockCheck;
        }

        lock (_gate)
        {
            if (_domains.TryGetValue(targetPrincipalId, out var domain))
            {
                if (domain.VaultOwner != owner)
                {
                    return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
                }

                if (domain.PendingRotation is not null)
                {
                    domain.PendingRotation.Cert = domain.PendingRotation.Cert with { IsCancelled = true };
                    domain.PendingRotation = null;
                    return IdentityResult.Ok();
                }

                return IdentityResult.Fail(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            if (_personas.TryGetValue(targetPrincipalId, out var persona))
            {
                if (persona.VaultOwner != owner)
                {
                    return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
                }

                if (persona.PendingRotation is not null)
                {
                    persona.PendingRotation.Cert = persona.PendingRotation.Cert with { IsCancelled = true };
                    persona.PendingRotation = null;
                    return IdentityResult.Ok();
                }

                return IdentityResult.Fail(IdentityErrorCodes.RecoveryThresholdNotMet);
            }

            return IdentityResult.Fail(IdentityErrorCodes.RecoveryThresholdNotMet);
        }
    }

    /// <summary>
    /// Finalizes a pending time-locked M-of-N guardian recovery once the time-lock delay has elapsed.
    /// Fails with ERR(RecoveryThresholdNotMet) if the time-lock is still active or recovery was cancelled.
    /// </summary>
    public IdentityResult<RootKeyRotationCert> FinalizeGuardianRecovery(PrincipalId targetPrincipalId)
    {
        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (_domains.TryGetValue(targetPrincipalId, out var domain))
            {
                if (domain.PendingRotation is null || domain.PendingRotation.Cert.IsCancelled || now < domain.PendingRotation.Cert.EffectiveAfterTicks)
                {
                    return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.RecoveryThresholdNotMet);
                }

                ApplyDomainRootRotationLocked(domain, domain.PendingRotation.PendingNewRootKey);
                var finalized = domain.PendingRotation.Cert with { IsFinalized = true };
                domain.PendingRotation = null;
                return IdentityResult.Ok(finalized);
            }

            if (_personas.TryGetValue(targetPrincipalId, out var persona))
            {
                if (persona.PendingRotation is null || persona.PendingRotation.Cert.IsCancelled || now < persona.PendingRotation.Cert.EffectiveAfterTicks)
                {
                    return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.RecoveryThresholdNotMet);
                }

                ApplyPersonaRootRotationLocked(persona, persona.PendingRotation.PendingNewRootKey);
                var finalized = persona.PendingRotation.Cert with { IsFinalized = true };
                persona.PendingRotation = null;
                return IdentityResult.Ok(finalized);
            }

            return IdentityResult.Fail<RootKeyRotationCert>(IdentityErrorCodes.UnknownPrincipal);
        }
    }

    public bool TryGetDomainManifest(PrincipalId domainId, out DomainManifest? manifest)
    {
        lock (_gate)
        {
            if (_domains.TryGetValue(domainId, out var rec))
            {
                manifest = rec.Manifest;
                return true;
            }

            manifest = null;
            return false;
        }
    }

    public bool TryGetPersonaManifest(PrincipalId personaId, out PersonaManifest? manifest)
    {
        lock (_gate)
        {
            if (_personas.TryGetValue(personaId, out var rec))
            {
                manifest = rec.Manifest;
                return true;
            }

            manifest = null;
            return false;
        }
    }

    public bool TryGetPrincipalByDeviceNodeId(NodeId deviceNodeId, out PrincipalId principalId)
    {
        lock (_gate)
        {
            if (_deviceNodeToPrincipal.TryGetValue(deviceNodeId, out principalId) &&
                _personas.TryGetValue(principalId, out var persona) &&
                persona.Devices.TryGetValue(deviceNodeId, out var device) &&
                !device.IsRevoked)
            {
                return true;
            }

            principalId = PrincipalId.Zero;
            return false;
        }
    }

    public bool TryGetDeviceInfo(PrincipalId personaId, NodeId deviceNodeId, out EnrolledDeviceInfo? info)
    {
        lock (_gate)
        {
            if (_personas.TryGetValue(personaId, out var p) && p.Devices.TryGetValue(deviceNodeId, out var d))
            {
                info = new EnrolledDeviceInfo(d.NodeId, d.DeviceCert, d.SigningCert, d.VaultKeySlot, d.IsRevoked);
                return true;
            }

            info = null;
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var d in _domains.Values)
            {
                CryptographicOperations.ZeroMemory(d.RootRecoverySeed);
            }

            foreach (var p in _personas.Values)
            {
                CryptographicOperations.ZeroMemory(p.VaultRootKey);
                CryptographicOperations.ZeroMemory(p.RootRecoverySeed);
                foreach (var dev in p.Devices.Values)
                {
                    dev.KemKeyPair?.Dispose();
                }
            }

            _domains.Clear();
            _personas.Clear();
        }

        _vaultGate.Dispose();
    }

    private PrincipalId ResolveVaultOwner(PrincipalId? explicitOwner)
    {
        if (explicitOwner is PrincipalId id && !id.IsZero)
        {
            return id;
        }

        lock (_gate)
        {
            return _defaultVaultOwner;
        }
    }

    private IdentityResult EnsureVaultUnlocked(PrincipalId vaultOwner)
    {
        if (vaultOwner.IsZero)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }

        return _vaultGate.TouchUnlocked(vaultOwner, _clock.NowTicks);
    }

    private IdentityResult<int> ComputeDomainDepthLocked(PrincipalId startDomainId, PrincipalId forbiddenAncestor)
    {
        var depth = 0;
        var cur = startDomainId;
        while (!cur.IsZero)
        {
            if (cur == forbiddenAncestor)
            {
                return IdentityResult.Fail<int>(IdentityErrorCodes.DomainCycle);
            }

            depth++;
            if (depth > SubDomainCert.MaxDomainDepth)
            {
                return IdentityResult.Fail<int>(IdentityErrorCodes.DomainCycle);
            }

            if (!_domains.TryGetValue(cur, out var rec))
            {
                return IdentityResult.Fail<int>(IdentityErrorCodes.UnknownPrincipal);
            }

            cur = rec.ParentDomainId;
        }

        return IdentityResult.Ok(depth);
    }

    private int ComputeMaxSubtreeHeightLocked(PrincipalId rootDomainId)
    {
        var maxChild = 0;
        foreach (var d in _domains.Values)
        {
            if (d.ParentDomainId == rootDomainId)
            {
                var h = ComputeMaxSubtreeHeightLocked(d.Id);
                if (h > maxChild)
                {
                    maxChild = h;
                }
            }
        }

        return 1 + maxChild;
    }

    private IdentityResult<(SigningKeyPair Signer, DeviceDelegationCert? DeviceCert, SigningSubkeyCert? SigningCert)> ResolveActiveSigningKeyLocked(
        PrincipalId personaId,
        NodeId? requestedDeviceNodeId,
        ulong nowTicks)
    {
        if (!_personas.TryGetValue(personaId, out var persona))
        {
            return IdentityResult.Fail<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>(IdentityErrorCodes.UnknownPrincipal);
        }

        if (requestedDeviceNodeId is NodeId reqNode)
        {
            if (!persona.Devices.TryGetValue(reqNode, out var dev))
            {
                return IdentityResult.Fail<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>(IdentityErrorCodes.UnknownPrincipal);
            }

            var check = SigningSubkeyCert.VerifyThreeTierChain(
                persona.ActiveRootKey.Algorithm,
                persona.ActiveRootKey.PublicKey.Span,
                dev.DeviceCert,
                dev.SigningCert,
                dev.IsRevoked,
                nowTicks,
                expectedPrincipalId: persona.Id);
            if (!check.Succeeded)
            {
                return IdentityResult.Fail<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>(check.ErrorCode);
            }

            return IdentityResult.Ok<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>((dev.SigningSubkey, dev.DeviceCert, dev.SigningCert));
        }

        if (persona.PrimaryDeviceNodeId is NodeId primaryNode && persona.Devices.TryGetValue(primaryNode, out var primary))
        {
            var check = SigningSubkeyCert.VerifyThreeTierChain(
                persona.ActiveRootKey.Algorithm,
                persona.ActiveRootKey.PublicKey.Span,
                primary.DeviceCert,
                primary.SigningCert,
                primary.IsRevoked,
                nowTicks,
                expectedPrincipalId: persona.Id);
            if (check.Succeeded)
            {
                return IdentityResult.Ok<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>((primary.SigningSubkey, primary.DeviceCert, primary.SigningCert));
            }
        }

        // Fall back to any other valid non-revoked, non-expired enrolled device if primary expired.
        foreach (var dev in persona.Devices.Values)
        {
            if (persona.PrimaryDeviceNodeId is NodeId pNode && dev.NodeId == pNode)
            {
                continue;
            }

            var check = SigningSubkeyCert.VerifyThreeTierChain(
                persona.ActiveRootKey.Algorithm,
                persona.ActiveRootKey.PublicKey.Span,
                dev.DeviceCert,
                dev.SigningCert,
                dev.IsRevoked,
                nowTicks,
                expectedPrincipalId: persona.Id);
            if (check.Succeeded)
            {
                persona.PrimaryDeviceNodeId = dev.NodeId;
                return IdentityResult.Ok<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>((dev.SigningSubkey, dev.DeviceCert, dev.SigningCert));
            }
        }

        // Fall back to Persona's active root key only when no enrolled devices exist yet.
        if (persona.Devices.Count == 0)
        {
            return IdentityResult.Ok<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>((persona.ActiveRootKey, null, null));
        }

        // All enrolled devices are revoked or expired.
        var anyRevoked = persona.Devices.Values.Any(static d => d.IsRevoked);
        return IdentityResult.Fail<(SigningKeyPair, DeviceDelegationCert?, SigningSubkeyCert?)>(
            anyRevoked ? IdentityErrorCodes.DeviceRevoked : IdentityErrorCodes.InvalidCertChain);
    }

    private bool VerifyPrincipalSignatureLocked(PrincipalId personaId, SigAlg alg, ReadOnlySpan<byte> pubKey, ulong nowTicks)
    {
        if (!_personas.TryGetValue(personaId, out var persona))
        {
            return false;
        }

        if (persona.ActiveRootKey.Algorithm == alg && persona.ActiveRootKey.PublicKey.Span.SequenceEqual(pubKey))
        {
            return true;
        }

        foreach (var dev in persona.Devices.Values)
        {
            if (dev.IsRevoked ||
                !dev.DeviceCert.Verify(persona.ActiveRootKey.Algorithm, persona.ActiveRootKey.PublicKey.Span, nowTicks, persona.Id).Succeeded)
            {
                continue;
            }

            for (var i = dev.HistoricalSigningCerts.Count - 1; i >= 0; i--)
            {
                var cert = dev.HistoricalSigningCerts[i];
                if (nowTicks >= cert.IssuedTicks &&
                    nowTicks <= cert.NotAfterTicks &&
                    cert.SigningSigAlg == alg &&
                    cert.SigningPublicKey.Span.SequenceEqual(pubKey))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private IdentityResult<IntroductionGrant> MintIntroductionGrantLocked(
        PrincipalId grantorId,
        PrincipalId recipientId,
        IntroductionCapKind grantedCaps,
        string namespacePrefix,
        ulong leaseTicks,
        (uint MaxOps, ulong WindowTicks)? rateLimit,
        ContentHash vouchHash,
        PrincipalId sharedDomainId)
    {
        if (grantedCaps == IntroductionCapKind.None)
        {
            return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.IntroductionRequired);
        }

        if (!_personas.TryGetValue(grantorId, out var grantor) ||
            !_personas.TryGetValue(recipientId, out var recipient))
        {
            return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.UnknownPrincipal);
        }

        var now = _clock.NowTicks;
        var signerRes = ResolveActiveSigningKeyLocked(grantorId, requestedDeviceNodeId: null, now);
        if (!signerRes.Succeeded)
        {
            return IdentityResult.Fail<IntroductionGrant>(signerRes.ErrorCode);
        }

        var caveatsBuilder = ImmutableArray.CreateBuilder<Caveat>();
        if (!IdentityWireCodec.TryCheckedAddU64(now, Math.Max(1UL, leaseTicks), out var notAfter))
        {
            return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.InvalidCertChain);
        }

        caveatsBuilder.Add(Caveat.CreateNotAfter(notAfter));
        if ((grantedCaps & IntroductionCapKind.CommentCap) != 0)
        {
            caveatsBuilder.Add(Caveat.CreateNamespacePrefix(string.IsNullOrEmpty(namespacePrefix) ? "/" : namespacePrefix));
        }

        if (rateLimit is (var maxOps, var windowTicks))
        {
            caveatsBuilder.Add(Caveat.CreateRateLimit(maxOps, windowTicks));
        }

        var targetFlip = FlipAddr.Derive(grantor.ActiveRootKey.Algorithm, grantor.ActiveRootKey.PublicKey.Span);
        var holderKeyHash = CapToken.ComputeKeyHash(recipient.ActiveRootKey);
        var tokenRes = CapToken.IssueRoot(
            signerRes.Value!.Signer,
            targetFlip,
            CapPermissions.Send | CapPermissions.Write,
            grantor.RevocationEpoch,
            notAfter,
            _nextTokenNonce++,
            OsResourceKind.Actor,
            CapTokenFlags.MembraneWrapped,
            holderKeyHash,
            caveatsBuilder.ToImmutable());

        if (!tokenRes.Succeeded)
        {
            return IdentityResult.Fail<IntroductionGrant>(IdentityErrorCodes.InvalidCertChain);
        }

        var table = new CapabilityTable();
        var rawHandle = table.Insert(OsCap.FromToken(tokenRes.Value!, $"Intro-{grantorId.ToShortFingerprint()}"));
        var wrapRes = table.WrapInMembrane([rawHandle]);
        var grantId = ContentHash.ComputeSha256(tokenRes.Value!.EncodedBytes.Span);
        var grant = new IntroductionGrant(
            grantId,
            grantorId,
            recipientId,
            grantedCaps,
            string.IsNullOrEmpty(namespacePrefix) ? "/" : namespacePrefix,
            tokenRes.Value!,
            wrapRes.Value.RevokeHandle,
            vouchHash,
            sharedDomainId);

        var tracking = new GrantTrackingRecord(grant, table, wrapRes.Value.WrappedHandles[0]);
        _grantsById[grantId] = tracking;
        var key = (grantorId, recipientId);
        if (!_grantsByPair.TryGetValue(key, out var list))
        {
            list = [];
            _grantsByPair[key] = list;
        }

        list.Add(tracking);
        return IdentityResult.Ok(grant);
    }

    private IdentityResult AuthorizeInteractionLocked(
        PrincipalId senderId,
        PrincipalId recipientId,
        IntroductionCapKind requiredCap,
        string? namespacePath,
        IntroductionGrant? explicitGrant,
        ulong nowTicks)
    {
        if (!_personas.ContainsKey(senderId) || !_personas.TryGetValue(recipientId, out var recipient))
        {
            return IdentityResult.Fail(IdentityErrorCodes.UnknownPrincipal);
        }

        // 1. Explicit grant check.
        if (explicitGrant is not null)
        {
            if (ValidateGrantLocked(explicitGrant, senderId, recipientId, requiredCap, namespacePath, nowTicks))
            {
                return IdentityResult.Ok();
            }

            return IdentityResult.Fail(IdentityErrorCodes.IntroductionRequired);
        }

        // 2. Existing active grants issued by recipient to sender.
        if (_grantsByPair.TryGetValue((recipientId, senderId), out var grants))
        {
            for (var i = grants.Count - 1; i >= 0; i--)
            {
                if (ValidateGrantLocked(grants[i].Grant, senderId, recipientId, requiredCap, namespacePath, nowTicks))
                {
                    return IdentityResult.Ok();
                }
            }
        }

        // 3. Shared-Domain AutoIntroPolicy check (only if recipient allows shared-domain auto-intro).
        if (recipient.ContactPolicy != ContactPolicy.RequireIntroduction)
        {
            var requiredPolicy = requiredCap == IntroductionCapKind.CommentCap
                ? AutoIntroPolicy.AllowMembersToContactAndComment
                : AutoIntroPolicy.AllowMembersToContact;

            if (TryFindSharedDomainLocked(
                    senderId,
                    recipientId,
                    d => d.AutoIntroPolicy >= requiredPolicy,
                    nowTicks,
                    out var sharedDomainId))
            {
                // Auto-mint a scoped ContactCap/CommentCap wrapped in a per-Domain Membrane!
                var minted = MintIntroductionGrantLocked(
                    recipientId,
                    senderId,
                    requiredCap,
                    namespacePath ?? "/",
                    leaseTicks: 3_600_000,
                    rateLimit: null,
                    vouchHash: ContentHash.Zero,
                    sharedDomainId: sharedDomainId);

                if (minted.Succeeded && minted.Value!.RevokeHandle is not null)
                {
                    var domain = _domains[sharedDomainId];
                    RegisterAutoIntroMembraneLocked(domain, senderId, minted.Value.RevokeHandle);
                    RegisterAutoIntroMembraneLocked(domain, recipientId, minted.Value.RevokeHandle);
                    return IdentityResult.Ok();
                }
            }
        }

        return IdentityResult.Fail(IdentityErrorCodes.IntroductionRequired);
    }

    private static void RegisterAutoIntroMembraneLocked(DomainRecord domain, PrincipalId memberId, RevokeHandle revokeHandle)
    {
        if (!domain.AutoIntroMembranesByMember.TryGetValue(memberId, out var handles))
        {
            handles = [];
            domain.AutoIntroMembranesByMember[memberId] = handles;
        }

        handles.Add(revokeHandle);
    }

    private bool ValidateGrantLocked(
        IntroductionGrant grant,
        PrincipalId senderId,
        PrincipalId recipientId,
        IntroductionCapKind requiredCap,
        string? namespacePath,
        ulong nowTicks)
    {
        // Strictly validate against the authoritative stored grant record (never trust caller-supplied fields).
        if (!_grantsById.TryGetValue(grant.GrantId, out var tracking))
        {
            return false;
        }

        var authoritative = tracking.Grant;
        if (!grant.Token.EncodedBytes.Span.SequenceEqual(authoritative.Token.EncodedBytes.Span))
        {
            return false;
        }

        if (authoritative.GrantorId != recipientId || authoritative.RecipientId != senderId)
        {
            return false;
        }

        if ((authoritative.GrantedCaps & requiredCap) == 0)
        {
            return false;
        }

        if (!_personas.TryGetValue(authoritative.GrantorId, out var grantor))
        {
            return false;
        }

        // Enforce Tier-3 revocation_epoch against the grantor's current revocation epoch.
        if (authoritative.Token.Header.RevocationEpoch < grantor.RevocationEpoch)
        {
            return false;
        }

        // For shared-Domain auto-minted grants, re-verify both peers still hold active membership at nowTicks.
        if (!authoritative.SharedDomainId.IsZero)
        {
            var requiredPolicy = requiredCap == IntroductionCapKind.CommentCap
                ? AutoIntroPolicy.AllowMembersToContactAndComment
                : AutoIntroPolicy.AllowMembersToContact;

            if (!_domains.TryGetValue(authoritative.SharedDomainId, out var sharedDomain) ||
                sharedDomain.AutoIntroPolicy < requiredPolicy)
            {
                return false;
            }

            var bothActiveMembers =
                HasActiveMembershipLocked(authoritative.SharedDomainId, senderId, nowTicks) &&
                HasActiveMembershipLocked(authoritative.SharedDomainId, recipientId, nowTicks);
            var bothOwnedByDomain =
                _personas.TryGetValue(senderId, out var senderPersona) &&
                senderPersona.OwnerDomainId == authoritative.SharedDomainId &&
                grantor.OwnerDomainId == authoritative.SharedDomainId;

            if (!bothActiveMembers && !bothOwnedByDomain)
            {
                return false;
            }
        }

        var effectiveNamespace = requiredCap == IntroductionCapKind.CommentCap
            ? namespacePath
            : authoritative.NamespacePrefix;
        var ctx = new CaveatEvaluationContext(ClockTicks: nowTicks, NamespacePath: effectiveNamespace);
        var authErr = tracking.Table.Authorize(tracking.WrappedCapHandle, CapPermissions.Send, ctx);
        return authErr == CapErrorCodes.None;
    }

    private bool HasActiveMembershipLocked(PrincipalId domainId, PrincipalId personaId, ulong nowTicks)
    {
        if (!_domains.TryGetValue(domainId, out var domain) ||
            !_personas.TryGetValue(personaId, out var persona))
        {
            return false;
        }

        if (domain.ActiveMemberships.TryGetValue(personaId, out var cert))
        {
            return cert.Verify(
                domain.ActiveRootKey.Algorithm,
                domain.ActiveRootKey.PublicKey.Span,
                domain.RevocationEpoch,
                domain.RevokedMembershipHashes,
                nowTicks);
        }

        return false;
    }

    private bool TryFindSharedDomainLocked(
        PrincipalId personaA,
        PrincipalId personaB,
        Func<DomainManifest, bool>? domainFilter,
        ulong nowTicks,
        out PrincipalId sharedDomainId)
    {
        sharedDomainId = PrincipalId.Zero;
        if (!_personas.TryGetValue(personaA, out var a) || !_personas.TryGetValue(personaB, out var b))
        {
            return false;
        }

        foreach (var domainId in a.Memberships.Keys)
        {
            if (b.Memberships.ContainsKey(domainId) &&
                HasActiveMembershipLocked(domainId, personaA, nowTicks) &&
                HasActiveMembershipLocked(domainId, personaB, nowTicks) &&
                (domainFilter is null || domainFilter(_domains[domainId].Manifest)))
            {
                sharedDomainId = domainId;
                return true;
            }
        }

        // Also check common owning domain (if both personas are directly owned by the same Domain).
        if (a.OwnerDomainId == b.OwnerDomainId &&
            _domains.TryGetValue(a.OwnerDomainId, out var ownDomain) &&
            (domainFilter is null || domainFilter(ownDomain.Manifest)))
        {
            sharedDomainId = a.OwnerDomainId;
            return true;
        }

        return false;
    }

    private bool TryResolveDomainDirectoryLocked(
        PersonaRecord viewer,
        PrincipalId domainId,
        PrincipalId targetId,
        out DisplayIdentity? result)
    {
        result = null;
        if (!_domains.TryGetValue(domainId, out var domain) ||
            !domain.DirectoryByPersona.TryGetValue(targetId, out var entry))
        {
            return false;
        }

        if (!entry.Verify(domain.ActiveRootKey.Algorithm, domain.ActiveRootKey.PublicKey.Span))
        {
            return false;
        }

        var domainLabel = viewer.PetnameBook.TryGetValue(domainId, out var domPet)
            ? domPet
            : domainId.ToShortFingerprint();

        result = new DisplayIdentity(
            targetId,
            DisplayIdentityLayer.DomainDirectory,
            DisplayText: $"{entry.DirectoryName}@{domainLabel}",
            targetId.ToShortFingerprint(),
            DomainDirectoryName: entry.DirectoryName,
            DomainDisplayLabel: domainLabel);
        return true;
    }

    private bool TryResolveFromViewerMembershipsLocked(
        PersonaRecord viewer,
        PrincipalId targetId,
        ulong nowTicks,
        out DisplayIdentity? result)
    {
        foreach (var domainId in viewer.Memberships.Keys)
        {
            if (HasActiveMembershipLocked(domainId, viewer.Id, nowTicks) &&
                TryResolveDomainDirectoryLocked(viewer, domainId, targetId, out result))
            {
                return true;
            }
        }

        result = null;
        return false;
    }

    private void ApplyPersonaKeyResetLocked(PersonaRecord persona, PendingPersonaKeyReset pending)
    {
        persona.ActiveRootKey = pending.PendingNewRootKey;
        persona.KeyEpoch++;
        persona.RevocationEpoch++;

        // Revoke all old devices and remove their NodeId bindings before enrolling the recovery device.
        RevokeAllDevicesLocked(persona);

        var newVaultRoot = new byte[LocalVaultGate.VaultRootKeyLength];
        _rng.Fill(newVaultRoot);
        CryptographicOperations.ZeroMemory(persona.VaultRootKey);
        persona.VaultRootKey = newVaultRoot;
        persona.VaultEpoch++;

        var kem = HybridKemKeyPair.Generate();
        var wrapped = HybridKemKeyPair.Seal(kem.X25519PublicKey.Span, kem.MlKemPublicKey.Span, newVaultRoot);
        var slot = new VaultKeySlot(pending.Cert.NewDeviceCert.DeviceNodeId, persona.VaultEpoch, wrapped);
        var state = new DeviceKeyState(
            pending.Cert.NewDeviceCert.DeviceNodeId,
            pending.PendingNewDeviceKey,
            pending.Cert.NewDeviceCert,
            pending.PendingNewSigningSubkey,
            pending.PendingNewSigningCert,
            kem,
            slot);

        persona.Devices[state.NodeId] = state;
        persona.PrimaryDeviceNodeId = state.NodeId;
        _deviceNodeToPrincipal[state.NodeId] = persona.Id;
        RebuildPersonaManifestLocked(persona);
    }

    private void ApplyDomainRootRotationLocked(DomainRecord domain, SigningKeyPair newRootKey)
    {
        domain.ActiveRootKey = newRootKey;
        domain.KeyEpoch++;
        domain.RevocationEpoch++;
        RebuildDomainManifestLocked(domain);
    }

    private void ApplyPersonaRootRotationLocked(PersonaRecord persona, SigningKeyPair newRootKey)
    {
        persona.ActiveRootKey = newRootKey;
        persona.KeyEpoch++;
        persona.RevocationEpoch++;
        RevokeAllDevicesLocked(persona);
        RebuildPersonaManifestLocked(persona);
    }

    private void RevokeAllDevicesLocked(PersonaRecord persona)
    {
        foreach (var oldDev in persona.Devices.Values)
        {
            oldDev.IsRevoked = true;
            _deviceNodeToPrincipal.Remove(oldDev.NodeId);
        }

        persona.PrimaryDeviceNodeId = null;
    }

    private void RebuildDomainManifestLocked(DomainRecord domain)
    {
        domain.SeqEpoch++;
        var now = _clock.NowTicks;
        var entries = domain.DirectoryByPersona.Values.ToImmutableArray();
        var revoked = domain.RevokedMembershipHashes.ToImmutableArray();
        var manifest = new DomainManifest(
            domain.Id,
            domain.ParentDomainId,
            domain.SubDomainCert?.ComputeHash() ?? ContentHash.Zero,
            domain.ActiveRootKey.Algorithm,
            domain.ActiveRootKey.GetPublicKeyCopy(),
            domain.KeyEpoch,
            domain.RevocationEpoch,
            domain.AutoIntroPolicy,
            domain.SeqEpoch,
            now,
            entries,
            revoked);

        var signedRoot = HermjollObject.CreateSignedRoot(manifest.ComputeHash(), [domain.SignedRoot.Hash], domain.SeqEpoch, now, domain.ActiveRootKey);
        domain.Manifest = manifest;
        domain.SignedRoot = signedRoot;
    }

    private void RebuildPersonaManifestLocked(PersonaRecord persona, ContentHash ownershipTransferCertHash = default)
    {
        persona.SeqEpoch++;
        var now = _clock.NowTicks;
        var activeDeviceHashes = persona.Devices.Values
            .Where(static d => !d.IsRevoked)
            .Select(static d => d.DeviceCert.ComputeHash())
            .ToImmutableArray();
        var activeMemberHashes = persona.Memberships.Values
            .Select(static m => m.ComputeHash())
            .ToImmutableArray();

        var manifest = new PersonaManifest(
            persona.Id,
            persona.OwnerDomainId,
            persona.ActiveRootKey.Algorithm,
            persona.ActiveRootKey.GetPublicKeyCopy(),
            persona.KeyEpoch,
            persona.RevocationEpoch,
            activeDeviceHashes,
            activeMemberHashes,
            persona.ContactPolicy,
            persona.SeqEpoch,
            now,
            persona.SignedRoot.Hash,
            ownershipTransferCertHash);

        var signedRoot = HermjollObject.CreateSignedRoot(manifest.ComputeHash(), [persona.SignedRoot.Hash], persona.SeqEpoch, now, persona.ActiveRootKey);
        persona.Manifest = manifest;
        persona.SignedRoot = signedRoot;
    }
}
