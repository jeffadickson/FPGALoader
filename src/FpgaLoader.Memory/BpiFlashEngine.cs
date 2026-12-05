using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Memory;

/// <summary>Common Flash Interface (CFI) geometry decoded for parallel NOR BPI flash (FPL-007).</summary>
public sealed record BpiCfiGeometry(
    ushort PrimaryCommandSet,
    long SizeBytes,
    int WriteBufferBytes,
    IReadOnlyList<(int BlockCount, int BlockSizeBytes)> EraseRegions);

/// <summary>Clean-room Common Flash Interface (CFI) query table decoder for BPI NOR devices.</summary>
public static class BpiFlashEngine
{
    /// <summary>Parses a CFI query response buffer (starting at word offset 0x10 "QRY").</summary>
    public static CommandResult<BpiCfiGeometry> ParseCfiQuery(ReadOnlySpan<byte> cfiBytes)
    {
        if (cfiBytes.Length < 0x30)
            return CommandResult<BpiCfiGeometry>.Fail(CommandError.Validation("cfi_truncated", "CFI table is shorter than 48 bytes."));

        if (cfiBytes[0x10] != (byte)'Q' || cfiBytes[0x11] != (byte)'R' || cfiBytes[0x12] != (byte)'Y')
            return CommandResult<BpiCfiGeometry>.Fail(CommandError.Validation("invalid_cfi_qry", "Missing CFI 'QRY' signature at offset 0x10."));

        ushort cmdSet = (ushort)(cfiBytes[0x13] | (cfiBytes[0x14] << 8));
        byte sizeExp = cfiBytes[0x27];
        if (sizeExp is < 10 or > 32)
            return CommandResult<BpiCfiGeometry>.Fail(CommandError.Validation("invalid_cfi_size", $"Unsupported CFI device size exponent {sizeExp}."));
        long sizeBytes = 1L << sizeExp;

        ushort maxBufExp = (ushort)(cfiBytes[0x2A] | (cfiBytes[0x2B] << 8));
        int writeBufferBytes = maxBufExp > 0 && maxBufExp <= 16 ? (1 << maxBufExp) : 1;

        int regionCount = cfiBytes[0x2C];
        if (regionCount == 0)
            return CommandResult<BpiCfiGeometry>.Fail(CommandError.Validation("invalid_cfi_regions", "CFI table declares zero erase block regions."));
        var regions = new List<(int, int)>(regionCount);
        for (int r = 0; r < regionCount; r++)
        {
            int pos = 0x2D + r * 4;
            if (pos + 4 > cfiBytes.Length)
                return CommandResult<BpiCfiGeometry>.Fail(CommandError.Validation("cfi_region_truncated", "Truncated CFI erase region descriptor."));
            int count = (cfiBytes[pos] | (cfiBytes[pos + 1] << 8)) + 1;
            int sizeUnit = cfiBytes[pos + 2] | (cfiBytes[pos + 3] << 8);
            int blockSize = sizeUnit == 0 ? 128 : sizeUnit * 256;
            regions.Add((count, blockSize));
        }

        return CommandResult<BpiCfiGeometry>.Ok(new BpiCfiGeometry(cmdSet, sizeBytes, writeBufferBytes, regions));
    }
}
