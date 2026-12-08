using System.Diagnostics.CodeAnalysis;

namespace Hermjoll.Network.CacheEngine.Store;

/// <summary>
/// Normative object kinds in the Hermjoll immutable Merkle DAG.
/// </summary>
public enum ObjectKind
{
    None = 0,
    RawLeaf = 0x01,
    MerkleBranch = 0x02,
    StructNode = 0x03,
    CodeBundle = 0x04,
    RegionImage = 0x05,
    SignedRoot = 0x06,
}

/// <summary>
/// Supported content-hash digest algorithms.
/// </summary>
public enum HashAlg
{
    None = 0,
    Sha256 = 0x01,
    Blake3 = 0x02,
    Sha384 = 0x03,
}

/// <summary>
/// Bit flags stored in the 32-byte canonical HermjollObject header.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-NETWORK-CONTENT-ADDRESSING name.")]
public enum ObjectFlags
{
    None = 0,
    Encrypted = 1 << 0,
    CompressedZstd = 1 << 1,
}

/// <summary>
/// Post-quantum agile signature algorithms for SignedRoot, NodeId, FlipAddr, and StorageReceipt.
/// </summary>
public enum SigAlg
{
    None = 0,
    Ed25519 = 0x0001,
    MlDsa65 = 0x0002,
    HybridEd25519MlDsa65 = 0x0003,
    SlhDsaSha2128s = 0x0004,
}

/// <summary>
/// AEAD cipher identifiers for ciphertext-addressed objects.
/// </summary>
public enum CipherId
{
    None = 0,
    ChaCha20Poly1305 = 0x01,
    Aes256Gcm = 0x02,
}

/// <summary>
/// Encryption key derivation mode for ciphertext-addressed objects.
/// </summary>
public enum KeyMode
{
    Random = 0x00,
    Convergent = 0x01,
}

/// <summary>
/// Normative chunking profile identifiers stored in MerkleBranch.SchemaOrCodecTag.
/// </summary>
public enum ChunkerProfile
{
    None = 0,
    Fixed4KiB = 0x0001,
    FastCdc = 0x0002,
}

/// <summary>
/// Structured error codes raised by content-addressing and store operations.
/// </summary>
public enum StoreErrorCode
{
    None = 0,
    InvalidEnvelope = 1,
    HashMismatch = 2,
    DecryptionFailed = 3,
    InvalidSignature = 4,
    NotFound = 5,
    HeightLimitExceeded = 6,
    UnsupportedAlgorithm = 7,
}

/// <summary>
/// Exception thrown on canonical object validation, hashing, encryption, or store failures.
/// </summary>
public sealed class StoreException : Exception
{
    public StoreException()
        : base("A content-store error occurred.")
    {
        ErrorCode = StoreErrorCode.InvalidEnvelope;
    }

    public StoreException(string message)
        : base(message)
    {
        ErrorCode = StoreErrorCode.InvalidEnvelope;
    }

    public StoreException(string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = StoreErrorCode.InvalidEnvelope;
    }

    public StoreException(StoreErrorCode errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public StoreException(StoreErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public StoreErrorCode ErrorCode { get; }
}
