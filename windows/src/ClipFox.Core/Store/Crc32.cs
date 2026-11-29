using System.Text;

namespace ClipFox.Core;

/// CRC-32 (IEEE 802.3, reflected polynomial 0xEDB88320), zlib-compatible. Port of CRC32.swift.
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// Continues a running checksum: Checksum(b, Checksum(a)) == Checksum(a + b).
    public static uint Checksum(ReadOnlySpan<byte> data, uint seed = 0)
    {
        var crc = ~seed;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// Dedupe key of a clip: CRC over (type UTF-8 bytes + data bytes) of every format, in order. Stored signed.
    public static int ClipCrc(IEnumerable<ClipFormat> formats)
    {
        uint crc = 0;
        foreach (var f in formats)
        {
            crc = Checksum(Encoding.UTF8.GetBytes(f.Type), crc);
            crc = Checksum(f.Data, crc);
        }
        return unchecked((int)crc);
    }
}
