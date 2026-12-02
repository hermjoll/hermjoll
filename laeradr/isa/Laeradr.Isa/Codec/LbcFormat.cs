namespace Laeradr.Isa.Codec;

/// <summary>
/// Fixed-width little-endian binary layout constants for the Laeradr Binary Container (.lbc) v1 format.
/// </summary>
public static class LbcFormat
{
    public const uint CurrentVersion = 1;
    public const uint NoEntryTemplate = 0xFFFF_FFFFu;

    public const int MagicLength = 8;
    public const int FileHeaderSize = 64;
    public const int ImportEntrySize = 44;
    public const int TemplateDirEntrySize = 16;
    public const int TemplateHeaderSize = 64;
    public const int TemplateCanonicalBodyHeaderOffset = 36;
    public const int NodeRecordSize = 16;
    public const int WireRecordSize = 16;
    public const int ActivePairRecordSize = 8;
    public const int ChunkDirEntrySize = 48;
    public const int ChunkAlignment = 64;

    public static ReadOnlySpan<byte> Magic => "LAERADR\0"u8;

    public static ulong AlignUp(ulong value, ulong alignment)
    {
        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }

    public static int AlignUpInt(int value, int alignment)
    {
        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }
}
