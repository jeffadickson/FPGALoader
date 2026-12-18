using System.Security.Cryptography;
using FpgaLoader.Abstractions.Commands;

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
    /// <summary>Optional declared Gowin device marker. This is not a digest of the payload.</summary>
    public uint? GowinUserCode { get; init; }

    /// <summary>Total payload bytes across all segments.</summary>
    public long TotalBytes
    {
        get
        {
            long sum = 0;
            foreach (var seg in Segments)
                sum += seg.Data.Length;
            return sum;
        }
    }

    /// <summary>Flattens segments into a contiguous byte image, validating overlaps and span limits.</summary>
    public bool TryToContiguousBytes(out byte[] bytes, out CommandError? error, long maxBytes = 64L * 1024 * 1024)
    {
        if (Segments.Count == 0)
        {
            bytes = [];
            error = null;
            return true;
        }

        if (Segments.Count == 1)
        {
            bytes = Segments[0].Data;
            error = null;
            return true;
        }

        var sorted = Segments.OrderBy(s => s.BaseAddress).ToArray();
        ulong minBase = sorted[0].BaseAddress;
        ulong maxEnd = minBase;
        for (int i = 0; i < sorted.Length; i++)
        {
            ulong start = sorted[i].BaseAddress;
            ulong end = start + (ulong)sorted[i].Data.Length;
            if (i > 0)
            {
                ulong prevEnd = sorted[i - 1].BaseAddress + (ulong)sorted[i - 1].Data.Length;
                if (start < prevEnd)
                {
                    bytes = [];
                    error = CommandError.Validation("overlapping_image_segments",
                        $"Image segment at 0x{start:X} overlaps preceding segment ending at 0x{prevEnd:X}.");
                    return false;
                }
            }
            if (end > maxEnd)
                maxEnd = end;
        }

        ulong span = maxEnd - minBase;
        if (span > (ulong)maxBytes || span > int.MaxValue)
        {
            bytes = [];
            error = CommandError.Validation("image_span_too_large",
                $"Flattened multi-segment span ({span} bytes) exceeds bounded limit {maxBytes} bytes.");
            return false;
        }

        byte[] buffer = new byte[(int)span];
        ulong cursor = minBase;
        foreach (var seg in sorted)
        {
            if (seg.BaseAddress > cursor)
                buffer.AsSpan((int)(cursor - minBase), (int)(seg.BaseAddress - cursor)).Fill(0xFF);
            int dstOffset = (int)(seg.BaseAddress - minBase);
            seg.Data.CopyTo(buffer, dstOffset);
            cursor = (ulong)seg.BaseAddress + (ulong)seg.Data.Length;
        }

        bytes = buffer;
        error = null;
        return true;
    }

    /// <summary>Flattens segments when a single contiguous image is expected (e.g., SRAM load).</summary>
    public byte[] ToContiguousBytes()
    {
        if (!TryToContiguousBytes(out byte[] bytes, out CommandError? error))
            throw new InvalidOperationException(error!.Message);
        return bytes;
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
