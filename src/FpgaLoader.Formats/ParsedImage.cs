using System.Security.Cryptography;

namespace FpgaLoader.Formats;

/// <summary>Recognized bitstream and configuration container formats.</summary>
public enum ImageFormat
{
    /// <summary>Raw binary bitstream (.bin, .rbf).</summary>
    RawBinary = 0,
    /// <summary>Xilinx/AMD .bit container with TLV header and sync word.</summary>
    XilinxBit = 1,
    /// <summary>Gowin ASCII/hex .fs bitstream.</summary>
    GowinFs = 2,
    /// <summary>Intel HEX / Motorola-style .mcs / .hex / .ihex.</summary>
    IntelHex = 3,
    /// <summary>Lattice Semiconductor .bit bitstream.</summary>
    LatticeBit = 4,
    /// <summary>Intel/Altera Programmer Object File (.pof).</summary>
    AlteraPof = 5,
    /// <summary>Serial Vector Format (.svf) JTAG script.</summary>
    Svf = 6,
}

/// <summary>Bit-order convention of a parsed bitstream payload.</summary>
public enum ImageBitOrder
{
    /// <summary>MSB-first as stored in standard Xilinx/raw files before wire reversal.</summary>
    MsbFirst = 0,
    /// <summary>LSB-first ready for standard JTAG TDI shifting.</summary>
    LsbFirst = 1,
}

/// <summary>Contiguous byte segment at an explicit base address.</summary>
public sealed record ImageSegment(uint BaseAddress, byte[] Data);

/// <summary>Immutable result of offline bitstream parsing and validation (FPL-004).</summary>
public sealed record ParsedImage(
    ImageFormat Format,
    string? TargetPartHint,
    uint? ExpectedIdCode,
    ImageBitOrder BitOrder,
    IReadOnlyList<ImageSegment> Segments,
    IReadOnlyDictionary<string, string> Metadata,
    string PayloadSha256,
    ushort? Checksum16 = null)
{
    /// <summary>Total payload bytes across all segments.</summary>
    public long TotalBytes => Segments.Sum(s => (long)s.Data.Length);

    /// <summary>Flattens segments when a single contiguous image is expected (e.g., SRAM load).</summary>
    public byte[] ToContiguousBytes()
    {
        if (Segments.Count == 1)
            return Segments[0].Data;
        var total = checked((int)TotalBytes);
        var buffer = new byte[total];
        int offset = 0;
        foreach (var seg in Segments)
        {
            seg.Data.CopyTo(buffer, offset);
            offset += seg.Data.Length;
        }
        return buffer;
    }

    /// <summary>Computes lowercase hex SHA-256 over one or more segments without extra heap buffers for single segments.</summary>
    public static string ComputeSha256(IReadOnlyList<ImageSegment> segments)
    {
        if (segments.Count == 1)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(segments[0].Data, digest);
            return Convert.ToHexStringLower(digest);
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var seg in segments)
            hasher.AppendData(seg.Data);
        Span<byte> multiDigest = stackalloc byte[32];
        hasher.TryGetHashAndReset(multiDigest, out _);
        return Convert.ToHexStringLower(multiDigest);
    }
}
