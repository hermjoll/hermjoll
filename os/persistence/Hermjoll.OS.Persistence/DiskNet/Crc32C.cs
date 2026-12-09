namespace Hermjoll.OS.Persistence.DiskNet;

/// <summary>
/// Allocation-free IEEE/RFC 3720 Castagnoli CRC-32C checksum (polynomial 0x82F63B78)
/// for checksummed append-only "HDLT" delta journals and durable "HSRJ" SignedRoot journals.
/// </summary>
public static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        var table = Table;
        for (var i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }
}
