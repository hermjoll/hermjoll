using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Hermjoll.Network.CacheEngine.Transport;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Hermjoll.OS.IdentityPayments.Identity;

/// <summary>
/// Configurable RFC 9106 Argon2id work parameters stored in the sealed local vault header.
/// </summary>
public readonly record struct Argon2IdParameters(int MemoryKiB, int Iterations, int Parallelism)
{
    public static Argon2IdParameters ProductionDefault { get; } = new(MemoryKiB: 65_536, Iterations: 3, Parallelism: 1);

    public static Argon2IdParameters FastInteractive { get; } = new(MemoryKiB: 1_024, Iterations: 2, Parallelism: 1);

    public bool IsValid =>
        MemoryKiB >= 64 &&
        MemoryKiB >= 8 * Parallelism &&
        MemoryKiB <= 1_048_576 &&
        Iterations >= 1 &&
        Iterations <= 100 &&
        Parallelism >= 1 &&
        Parallelism <= 16;
}

/// <summary>
/// Sealed at-rest container for a local machine's DeviceSubkey secret and IdentityVault root key
/// protected by Argon2id + ChaCha20-Poly1305 AEAD (SPEC-HERMJOLLOS-IDENTITY Section 2.2).
/// </summary>
public sealed class SealedVaultBlob
{
    public const byte CurrentVersion = 0x01;
    public const int SaltLength = 16;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int HeaderLength = 4 + 1 + 1 + PrincipalId.ByteLength + SaltLength + 12 + NonceLength + 4;

    private static ReadOnlySpan<byte> Magic => "HVLT"u8;

    public SealedVaultBlob(
        PrincipalId vaultOwner,
        AuthFactorKind factorKind,
        Argon2IdParameters argon2Parameters,
        byte[] salt,
        byte[] nonce,
        byte[] ciphertext,
        byte[] tag)
    {
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(tag);

        if (salt.Length != SaltLength)
        {
            throw new ArgumentException($"Salt must be {SaltLength} bytes.", nameof(salt));
        }

        if (nonce.Length != NonceLength)
        {
            throw new ArgumentException($"Nonce must be {NonceLength} bytes.", nameof(nonce));
        }

        if (tag.Length != TagLength)
        {
            throw new ArgumentException($"AEAD tag must be {TagLength} bytes.", nameof(tag));
        }

        VaultOwner = vaultOwner;
        FactorKind = factorKind;
        Argon2Parameters = argon2Parameters;
        Salt = salt;
        Nonce = nonce;
        Ciphertext = ciphertext;
        Tag = tag;
    }

    public PrincipalId VaultOwner { get; }

    public AuthFactorKind FactorKind { get; }

    public Argon2IdParameters Argon2Parameters { get; }

    public ReadOnlyMemory<byte> Salt { get; }

    public ReadOnlyMemory<byte> Nonce { get; }

    public ReadOnlyMemory<byte> Ciphertext { get; }

    public ReadOnlyMemory<byte> Tag { get; }

    public byte[] Encode()
    {
        var output = new byte[HeaderLength + Ciphertext.Length + TagLength];
        WriteHeader(output.AsSpan(0, HeaderLength), VaultOwner, FactorKind, Argon2Parameters, Salt.Span, Nonce.Span, Ciphertext.Length);
        Ciphertext.Span.CopyTo(output.AsSpan(HeaderLength, Ciphertext.Length));
        Tag.Span.CopyTo(output.AsSpan(HeaderLength + Ciphertext.Length, TagLength));
        return output;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, [NotNullWhen(true)] out SealedVaultBlob? blob)
    {
        blob = null;
        if (source.Length < HeaderLength + TagLength)
        {
            return false;
        }

        if (!source[0..4].SequenceEqual(Magic) || source[4] != CurrentVersion)
        {
            return false;
        }

        var factorKind = (AuthFactorKind)source[5];
        if (factorKind is not (AuthFactorKind.Passphrase or AuthFactorKind.HardwareToken or AuthFactorKind.BiometricGate))
        {
            return false;
        }

        var owner = PrincipalId.FromBytes(source.Slice(6, PrincipalId.ByteLength));
        var salt = source.Slice(38, SaltLength).ToArray();
        var memoryKiB = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(54, 4));
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(58, 4));
        var parallelism = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(62, 4));
        var argonParams = new Argon2IdParameters(memoryKiB, iterations, parallelism);
        if (!argonParams.IsValid)
        {
            return false;
        }

        var nonce = source.Slice(66, NonceLength).ToArray();
        var ctLen = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(78, 4));
        if (ctLen < 0 || source.Length != HeaderLength + ctLen + TagLength)
        {
            return false;
        }

        var ciphertext = source.Slice(HeaderLength, ctLen).ToArray();
        var tag = source.Slice(HeaderLength + ctLen, TagLength).ToArray();
        blob = new SealedVaultBlob(owner, factorKind, argonParams, salt, nonce, ciphertext, tag);
        return true;
    }

    internal static void WriteHeader(
        Span<byte> destination,
        PrincipalId vaultOwner,
        AuthFactorKind factorKind,
        Argon2IdParameters argon2Parameters,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> nonce,
        int ciphertextLength)
    {
        Magic.CopyTo(destination[0..4]);
        destination[4] = CurrentVersion;
        destination[5] = (byte)factorKind;
        vaultOwner.WriteTo(destination.Slice(6, PrincipalId.ByteLength));
        salt.CopyTo(destination.Slice(38, SaltLength));
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(54, 4), argon2Parameters.MemoryKiB);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(58, 4), argon2Parameters.Iterations);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(62, 4), argon2Parameters.Parallelism);
        nonce.CopyTo(destination.Slice(66, NonceLength));
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(78, 4), ciphertextLength);
    }
}

/// <summary>
/// Local machine authentication vault gate implementing SPEC-HERMJOLLOS-IDENTITY Section 2.2.
/// Boots Locked, seals DeviceSubkey and IdentityVault root keys with RFC 9106 Argon2id + ChaCha20-Poly1305 AEAD,
/// supports multi-user vault isolation on the same machine, and zeroizes key material on Lock or idle timeout.
/// </summary>
public sealed class LocalVaultGate : IDisposable
{
    public const int WrappingKeyLength = 32;
    public const int VaultRootKeyLength = 32;

    private static ReadOnlySpan<byte> KdfSaltDomain => "hermjoll:vault-kdf:v1\0"u8;

    private sealed class VaultSlot
    {
        public VaultSlot(SealedVaultBlob sealedBlob, ulong idleTimeoutTicks)
        {
            SealedBlob = sealedBlob;
            IdleTimeoutTicks = idleTimeoutTicks;
        }

        public SealedVaultBlob SealedBlob { get; set; }

        public ulong IdleTimeoutTicks { get; set; }

        public VaultLockState State { get; set; } = VaultLockState.Locked;

        public ulong LastActivityTicks { get; set; }

        public byte[]? DecryptedDeviceSubkey { get; set; }

        public byte[]? DecryptedVaultRootKey { get; set; }

        public void LockAndZeroize()
        {
            if (DecryptedDeviceSubkey is not null)
            {
                CryptographicOperations.ZeroMemory(DecryptedDeviceSubkey);
                DecryptedDeviceSubkey = null;
            }

            if (DecryptedVaultRootKey is not null)
            {
                CryptographicOperations.ZeroMemory(DecryptedVaultRootKey);
                DecryptedVaultRootKey = null;
            }

            State = VaultLockState.Locked;
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<PrincipalId, VaultSlot> _vaults = [];
    private readonly INetworkRng _rng;
    private bool _disposed;

    public LocalVaultGate(INetworkRng? rng = null)
    {
        _rng = rng ?? CryptoNetworkRng.Instance;
    }

    /// <summary>
    /// Seals a user's DeviceSubkey secret and 32-byte IdentityVault root key at rest using Argon2id + ChaCha20-Poly1305.
    /// Newly sealed vaults ALWAYS start in the Locked state until explicitly unlocked.
    /// </summary>
    public SealedVaultBlob SealVault(
        PrincipalId vaultOwner,
        ReadOnlySpan<byte> passphrase,
        ReadOnlySpan<byte> deviceSubkeySecret,
        ReadOnlySpan<byte> vaultRootKey,
        Argon2IdParameters? parameters = null,
        ulong idleTimeoutTicks = 0)
    {
        if (passphrase.IsEmpty)
        {
            throw new ArgumentException("Passphrase cannot be empty.", nameof(passphrase));
        }

        if (deviceSubkeySecret.IsEmpty)
        {
            throw new ArgumentException("DeviceSubkey secret cannot be empty.", nameof(deviceSubkeySecret));
        }

        if (vaultRootKey.Length != VaultRootKeyLength)
        {
            throw new ArgumentException($"Vault root key must be {VaultRootKeyLength} bytes.", nameof(vaultRootKey));
        }

        var argonParams = parameters ?? Argon2IdParameters.ProductionDefault;
        if (!argonParams.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Invalid Argon2id parameters.");
        }

        var salt = new byte[SealedVaultBlob.SaltLength];
        var nonce = new byte[SealedVaultBlob.NonceLength];
        _rng.Fill(salt);
        _rng.Fill(nonce);

        // Plaintext layout: [device_len: u32 LE][device_secret][vault_root_key: 32B].
        var plaintext = new byte[4 + deviceSubkeySecret.Length + VaultRootKeyLength];
        var wrappingKey = new byte[WrappingKeyLength];
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(plaintext.AsSpan(0, 4), (uint)deviceSubkeySecret.Length);
            deviceSubkeySecret.CopyTo(plaintext.AsSpan(4, deviceSubkeySecret.Length));
            vaultRootKey.CopyTo(plaintext.AsSpan(4 + deviceSubkeySecret.Length, VaultRootKeyLength));

            DeriveWrappingKeyArgon2Id(passphrase, salt, argonParams, wrappingKey);

            var aad = new byte[SealedVaultBlob.HeaderLength];
            SealedVaultBlob.WriteHeader(aad, vaultOwner, AuthFactorKind.Passphrase, argonParams, salt, nonce, plaintext.Length);

            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[SealedVaultBlob.TagLength];
            using (var aead = new ChaCha20Poly1305(wrappingKey))
            {
                aead.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            }

            var blob = new SealedVaultBlob(vaultOwner, AuthFactorKind.Passphrase, argonParams, salt, nonce, ciphertext, tag);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_vaults.TryGetValue(vaultOwner, out var existing))
                {
                    existing.LockAndZeroize();
                    existing.SealedBlob = blob;
                    existing.IdleTimeoutTicks = idleTimeoutTicks;
                }
                else
                {
                    _vaults[vaultOwner] = new VaultSlot(blob, idleTimeoutTicks);
                }
            }

            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(wrappingKey);
        }
    }

    /// <summary>
    /// Installs a previously serialized SealedVaultBlob in Locked state (simulating machine reboot).
    /// </summary>
    public void InstallSealedVault(SealedVaultBlob blob, ulong idleTimeoutTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(blob);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_vaults.TryGetValue(blob.VaultOwner, out var existing))
            {
                existing.LockAndZeroize();
                existing.SealedBlob = blob;
                existing.IdleTimeoutTicks = idleTimeoutTicks;
            }
            else
            {
                _vaults[blob.VaultOwner] = new VaultSlot(blob, idleTimeoutTicks);
            }
        }
    }

    /// <summary>
    /// Unlocks a single local user's vault without exposing any other user's vault on the same machine.
    /// </summary>
    public IdentityResult Unlock(
        PrincipalId vaultOwner,
        AuthFactorKind factorKind,
        ReadOnlySpan<byte> credential,
        ulong nowTicks = 0)
    {
        if (factorKind != AuthFactorKind.Passphrase || credential.IsEmpty)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }

        SealedVaultBlob blob;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_vaults.TryGetValue(vaultOwner, out var slot))
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            blob = slot.SealedBlob;
        }

        if (blob.FactorKind != factorKind)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }

        var wrappingKey = new byte[WrappingKeyLength];
        var plaintext = new byte[blob.Ciphertext.Length];
        try
        {
            DeriveWrappingKeyArgon2Id(credential, blob.Salt.Span, blob.Argon2Parameters, wrappingKey);

            var aad = new byte[SealedVaultBlob.HeaderLength];
            SealedVaultBlob.WriteHeader(
                aad,
                blob.VaultOwner,
                blob.FactorKind,
                blob.Argon2Parameters,
                blob.Salt.Span,
                blob.Nonce.Span,
                blob.Ciphertext.Length);

            using (var aead = new ChaCha20Poly1305(wrappingKey))
            {
                aead.Decrypt(blob.Nonce.Span, blob.Ciphertext.Span, blob.Tag.Span, plaintext, aad);
            }

            if (plaintext.Length < 4 + VaultRootKeyLength)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            var devLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(plaintext.AsSpan(0, 4));
            if (devLen <= 0 || plaintext.Length != 4 + devLen + VaultRootKeyLength)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            var deviceSecret = plaintext.AsSpan(4, devLen).ToArray();
            var vaultRoot = plaintext.AsSpan(4 + devLen, VaultRootKeyLength).ToArray();

            lock (_gate)
            {
                if (_disposed || !_vaults.TryGetValue(vaultOwner, out var slot) || !ReferenceEquals(slot.SealedBlob, blob))
                {
                    CryptographicOperations.ZeroMemory(deviceSecret);
                    CryptographicOperations.ZeroMemory(vaultRoot);
                    return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
                }

                slot.LockAndZeroize();
                slot.DecryptedDeviceSubkey = deviceSecret;
                slot.DecryptedVaultRootKey = vaultRoot;
                slot.State = VaultLockState.Unlocked;
                slot.LastActivityTicks = nowTicks;
            }

            return IdentityResult.Ok();
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Transitions the specified user's vault back to Locked and zeroizes all decrypted key material.
    /// </summary>
    public bool Lock(PrincipalId vaultOwner)
    {
        lock (_gate)
        {
            if (!_vaults.TryGetValue(vaultOwner, out var slot))
            {
                return false;
            }

            slot.LockAndZeroize();
            return true;
        }
    }

    /// <summary>
    /// Locks and zeroizes every vault installed on this machine.
    /// </summary>
    public void LockAll()
    {
        lock (_gate)
        {
            foreach (var slot in _vaults.Values)
            {
                slot.LockAndZeroize();
            }
        }
    }

    public VaultLockState GetState(PrincipalId vaultOwner, ulong nowTicks = 0)
    {
        lock (_gate)
        {
            if (!_vaults.TryGetValue(vaultOwner, out var slot))
            {
                return VaultLockState.Locked;
            }

            EnforceIdleTimeoutLocked(slot, nowTicks);
            return slot.State;
        }
    }

    public bool IsUnlocked(PrincipalId vaultOwner, ulong nowTicks = 0) =>
        GetState(vaultOwner, nowTicks) == VaultLockState.Unlocked;

    public bool HasVault(PrincipalId vaultOwner)
    {
        lock (_gate)
        {
            return _vaults.ContainsKey(vaultOwner);
        }
    }

    /// <summary>
    /// Validates that the target vault is unlocked (enforcing idle timeout) and updates activity timestamp
    /// without ever exposing raw decrypted key bytes outside the gate.
    /// </summary>
    internal IdentityResult TouchUnlocked(PrincipalId vaultOwner, ulong nowTicks)
    {
        lock (_gate)
        {
            if (_disposed || !_vaults.TryGetValue(vaultOwner, out var slot))
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            EnforceIdleTimeoutLocked(slot, nowTicks);
            if (slot.State != VaultLockState.Unlocked)
            {
                return IdentityResult.Fail(IdentityErrorCodes.VaultLocked);
            }

            if (nowTicks >= slot.LastActivityTicks)
            {
                slot.LastActivityTicks = nowTicks;
            }

            return IdentityResult.Ok();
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
            foreach (var slot in _vaults.Values)
            {
                slot.LockAndZeroize();
            }

            _vaults.Clear();
        }
    }

    private static void EnforceIdleTimeoutLocked(VaultSlot slot, ulong nowTicks)
    {
        if (slot.State == VaultLockState.Unlocked &&
            slot.IdleTimeoutTicks > 0 &&
            nowTicks > slot.LastActivityTicks &&
            (nowTicks - slot.LastActivityTicks) > slot.IdleTimeoutTicks)
        {
            slot.LockAndZeroize();
        }
    }

    private static void DeriveWrappingKeyArgon2Id(
        ReadOnlySpan<byte> passphrase,
        ReadOnlySpan<byte> salt,
        Argon2IdParameters argonParams,
        Span<byte> destination)
    {
        // Domain-separate the per-device 16-byte salt before RFC 9106 Argon2id derivation.
        var domainSalt = new byte[KdfSaltDomain.Length + salt.Length];
        KdfSaltDomain.CopyTo(domainSalt);
        salt.CopyTo(domainSalt.AsSpan(KdfSaltDomain.Length));

        var builder = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(domainSalt)
            .WithMemoryAsKB(argonParams.MemoryKiB)
            .WithIterations(argonParams.Iterations)
            .WithParallelism(argonParams.Parallelism);

        var generator = new Argon2BytesGenerator();
        generator.Init(builder.Build());

        var passBytes = passphrase.ToArray();
        var derived = new byte[destination.Length];
        try
        {
            generator.GenerateBytes(passBytes, derived, 0, derived.Length);
            derived.CopyTo(destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passBytes);
            CryptographicOperations.ZeroMemory(derived);
        }
    }
}
