using System.Text.Json;
using System.Text.Json.Serialization;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.Host;

/// <summary>
/// Persisted cryptographic signing key pair stored in a machine's local disk directory.
/// </summary>
public sealed record PersistedKeyPair(
    SigAlg Algorithm,
    string PublicKeyBase64,
    string PrivateKeyBase64)
{
    public static PersistedKeyPair FromKeyPair(SigningKeyPair keyPair)
    {
        ArgumentNullException.ThrowIfNull(keyPair);
        return new PersistedKeyPair(
            keyPair.Algorithm,
            Convert.ToBase64String(keyPair.GetPublicKeyCopy()),
            Convert.ToBase64String(keyPair.GetPrivateKeyCopy()));
    }

    public SigningKeyPair ToKeyPair()
    {
        var pub = Convert.FromBase64String(PublicKeyBase64);
        var priv = Convert.FromBase64String(PrivateKeyBase64);
        return SigningKeyPair.FromKeyBytes(Algorithm, pub, priv);
    }
}

/// <summary>
/// Serializable representation of a peer message or signed <c>"HJOB"</c> note entry in the machine's journal feed.
/// </summary>
public sealed record PersistedPeerFeedEntry(
    DateTimeOffset TimestampUtc,
    string SenderName,
    bool IsOutbound,
    bool IsSignedNote,
    string Title,
    string Body,
    string? ObjectHashHex)
{
    public static PersistedPeerFeedEntry FromEntry(PeerFeedEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new PersistedPeerFeedEntry(
            entry.TimestampUtc,
            entry.SenderName,
            entry.IsOutbound,
            entry.IsSignedNote,
            entry.Title,
            entry.Body,
            entry.ObjectHash?.ToString());
    }

    public PeerFeedEntry ToEntry()
    {
        ContentHash? hash = !string.IsNullOrWhiteSpace(ObjectHashHex) && ContentHash.TryParseHex(ObjectHashHex, out var parsed)
            ? parsed
            : null;
        return new PeerFeedEntry(TimestampUtc, SenderName, IsOutbound, IsSignedNote, Title, Body, hash);
    }
}

/// <summary>
/// Serializable metadata for an additional user Persona created within the Personal Domain.
/// </summary>
public sealed record PersistedPersonaEntry(
    string PersonaIdHex,
    string DomainIdHex,
    string Petname,
    string DomainLabel,
    long InitialBalanceMicroJoules);

/// <summary>
/// Persistent disk-only state manifest for a single Hermjoll machine (<c>machine.json</c> + <c>vault.hvl</c>
/// alongside <c>t2/</c>, <c>roots.hsrj</c>, and <c>delta.hdlt</c>). Volatile chip SRAM and RAM are NEVER
/// serialized — restarting from this manifest performs a genuine cold boot into fresh silicon/microkernel state.
/// </summary>
public sealed record MachineDiskState(
    int Version,
    string MachineName,
    string DomainLabel,
    int LastListenPort,
    string VaultOwnerHex,
    string DefaultDomainIdHex,
    string DefaultPersonaIdHex,
    PersistedKeyPair FlipIdentity,
    PersistedKeyPair BootRootKey,
    ulong BootCount,
    ulong BootRollbackEpoch,
    ulong SignedNoteEpoch,
    string? ActiveGallerySnapshotHashHex,
    ulong SystemStatusCompartmentId,
    ulong GuideCompartmentId,
    ulong JournalCompartmentId,
    ulong ContactsCompartmentId,
    ulong LiveCodeCompartmentId,
    ThemeKind ThemeKind,
    IReadOnlyList<string> PinnedHashHexes,
    IReadOnlyList<string> SavedPeerEndPoints,
    IReadOnlyList<PersistedPeerFeedEntry> PeerFeed,
    string LastVerdandiSource,
    string LastVerdandiResultSummary,
    string? MachineDomainIdHex = null,
    string? SecondaryPersonaIdHex = null,
    ulong PersonaPickerCompartmentId = 0,
    IReadOnlyList<PersistedPersonaEntry>? AdditionalPersonas = null)
{
    public const int CurrentVersion = 1;
    public const string ManifestFileName = "machine.json";
    public const string VaultFileName = "vault.hvl";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string GetManifestPath(string dataDirectory) =>
        Path.Combine(dataDirectory, ManifestFileName);

    public static string GetVaultPath(string dataDirectory) =>
        Path.Combine(dataDirectory, VaultFileName);

    public static bool TryLoad(string dataDirectory, out MachineDiskState? state, out SealedVaultBlob? sealedVault)
    {
        state = null;
        sealedVault = null;

        if (string.IsNullOrWhiteSpace(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            return false;
        }

        var manifestPath = GetManifestPath(dataDirectory);
        var vaultPath = GetVaultPath(dataDirectory);
        if (!File.Exists(manifestPath) || !File.Exists(vaultPath))
        {
            return false;
        }

        var vaultBytes = File.ReadAllBytes(vaultPath);
        if (!SealedVaultBlob.TryDecode(vaultBytes, out var decodedVault) || decodedVault is null)
        {
            return false;
        }

        var json = File.ReadAllText(manifestPath);
        var loaded = JsonSerializer.Deserialize<MachineDiskState>(json, JsonOptions);
        if (loaded is null || loaded.Version != CurrentVersion)
        {
            return false;
        }

        state = loaded;
        sealedVault = decodedVault;
        return true;
    }

    public static void SaveAtomic(string dataDirectory, MachineDiskState state, SealedVaultBlob? sealedVault = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(state);

        Directory.CreateDirectory(dataDirectory);

        if (sealedVault is not null)
        {
            WriteAtomicBytes(GetVaultPath(dataDirectory), sealedVault.Encode());
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        WriteAtomicBytes(GetManifestPath(dataDirectory), jsonBytes);
    }

    private static void WriteAtomicBytes(string targetPath, byte[] bytes)
    {
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best-effort temp file cleanup.
                }
            }
        }
    }
}
