using System.Buffers.Binary;
using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Memory;

/// <summary>Erase opcode and block size entry parsed from a JESD216 SFDP Basic Flash Parameter Table.</summary>
public sealed record SfdpEraseType(int SizeBytes, byte Opcode);

/// <summary>Geometry and addressing capability extracted from a JESD216 SFDP table (FPL-007).</summary>
public sealed record SfdpParameters(
    byte MajorRevision,
    byte MinorRevision,
    long SizeBytes,
    int PageSizeBytes,
    bool Supports3ByteAddressing,
    bool Supports4ByteAddressing,
    IReadOnlyList<SfdpEraseType> EraseTypes);

/// <summary>Clean-room JEDEC JESD216 SFDP binary table parser.</summary>
public static class SfdpParser
{
    /// <summary>Expected 4-byte SFDP signature ("SFDP", little-endian 0x50444653).</summary>
    public const uint Signature = 0x50444653u;

    /// <summary>Parses a complete SFDP image starting at SFDP byte offset 0.</summary>
    public static CommandResult<SfdpParameters> Parse(ReadOnlySpan<byte> sfdp)
    {
        if (sfdp.Length < 16)
            return CommandResult<SfdpParameters>.Fail(CommandError.Validation("sfdp_truncated", "SFDP header requires at least 16 bytes."));

        uint sig = BinaryPrimitives.ReadUInt32LittleEndian(sfdp[..4]);
        if (sig != Signature)
            return CommandResult<SfdpParameters>.Fail(CommandError.Validation("invalid_sfdp_signature",
                $"Invalid SFDP signature 0x{sig:X8}; expected 0x{Signature:X8}."));

        byte minor = sfdp[4];
        byte major = sfdp[5];
        int nph = sfdp[6] + 1;

        for (int i = 0; i < nph; i++)
        {
            int hdrOffset = 8 + i * 8;
            if (hdrOffset + 8 > sfdp.Length)
                break;

            byte paramIdLsb = sfdp[hdrOffset];
            byte tableDwords = sfdp[hdrOffset + 3];
            int tableOffset = sfdp[hdrOffset + 4] | (sfdp[hdrOffset + 5] << 8) | (sfdp[hdrOffset + 6] << 16);
            byte paramIdMsb = sfdp[hdrOffset + 7];

            // Basic Flash Parameter Table: ID LSB=0x00, MSB=0xFF (JEDEC standard)
            if (paramIdLsb == 0x00 && paramIdMsb == 0xFF)
                return ParseBasicFlashParameterTable(major, minor, sfdp, tableOffset, tableDwords);
        }

        return CommandResult<SfdpParameters>.Fail(CommandError.Validation("missing_sfdp_bfpt",
            "SFDP table does not contain a Basic Flash Parameter Table."));
    }

    private static CommandResult<SfdpParameters> ParseBasicFlashParameterTable(
        byte major, byte minor, ReadOnlySpan<byte> sfdp, int offset, int dwordCount)
    {
        if (dwordCount < 9 || offset < 0 || offset + dwordCount * 4 > sfdp.Length)
            return CommandResult<SfdpParameters>.Fail(CommandError.Validation("truncated_sfdp_bfpt",
                "SFDP Basic Flash Parameter Table is truncated."));

        uint dw1 = BinaryPrimitives.ReadUInt32LittleEndian(sfdp.Slice(offset + 0, 4));
        uint dw2 = BinaryPrimitives.ReadUInt32LittleEndian(sfdp.Slice(offset + 4, 4));
        uint dw8 = BinaryPrimitives.ReadUInt32LittleEndian(sfdp.Slice(offset + 28, 4));
        uint dw9 = BinaryPrimitives.ReadUInt32LittleEndian(sfdp.Slice(offset + 32, 4));

        long sizeBytes;
        if ((dw2 & 0x8000_0000u) == 0)
        {
            if (dw2 < 7)
                return CommandResult<SfdpParameters>.Fail(CommandError.Validation("invalid_sfdp_density", "SFDP linear density is smaller than 1 byte."));
            sizeBytes = ((long)dw2 + 1L) / 8L;
        }
        else
        {
            int exp = (int)(dw2 & 0x7FFF_FFFFu);
            if (exp is < 3 or > 48)
                return CommandResult<SfdpParameters>.Fail(CommandError.Validation("invalid_sfdp_density", "SFDP density exponent out of range."));
            sizeBytes = (1L << (exp - 3));
        }

        uint addrMode = (dw1 >> 17) & 0x3u;
        bool supports3B = addrMode is 0 or 1;
        bool supports4B = addrMode is 1 or 2;

        var eraseTypes = new List<SfdpEraseType>();
        AddEraseType(eraseTypes, (ushort)(dw8 & 0xFFFF));
        AddEraseType(eraseTypes, (ushort)((dw8 >> 16) & 0xFFFF));
        AddEraseType(eraseTypes, (ushort)(dw9 & 0xFFFF));
        AddEraseType(eraseTypes, (ushort)((dw9 >> 16) & 0xFFFF));

        if (eraseTypes.Count == 0 && ((dw1 & 0x3) == 1))
        {
            byte opcode4k = (byte)((dw1 >> 8) & 0xFF);
            if (opcode4k is not (0x00 or 0xFF))
                eraseTypes.Add(new SfdpEraseType(4096, opcode4k));
        }

        int pageSize = 256;
        if (dwordCount >= 11)
        {
            uint dw11 = BinaryPrimitives.ReadUInt32LittleEndian(sfdp.Slice(offset + 40, 4));
            int shift = (int)((dw11 >> 4) & 0xF);
            if (shift is >= 4 and <= 12)
                pageSize = 1 << shift;
        }

        return CommandResult<SfdpParameters>.Ok(new SfdpParameters(
            major, minor, sizeBytes, pageSize, supports3B, supports4B,
            eraseTypes.OrderBy(e => e.SizeBytes).ToArray()));
    }

    private static void AddEraseType(List<SfdpEraseType> list, ushort packed)
    {
        int n = packed & 0xFF;
        byte opcode = (byte)(packed >> 8);
        if (n is >= 8 and <= 24 && opcode is not (0x00 or 0xFF))
            list.Add(new SfdpEraseType(1 << n, opcode));
    }
}
