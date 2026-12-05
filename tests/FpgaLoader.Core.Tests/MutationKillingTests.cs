using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Simulated;

namespace FpgaLoader.Core.Tests;

public sealed class MutationKillingTests : IDisposable
{
    private readonly string tempDir;

    public MutationKillingTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-mutkill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    [Fact]
    public void BridgeBitstreamStore_CoversMissingTraversalHashMismatchAndSuccessPaths()
    {
        // Missing explicit & null default
        Assert.True(BridgeBitstreamStore.ResolveAndParse(null, null).IsFailure);

        // Missing file
        Assert.Equal("bridge_not_found",
            BridgeBitstreamStore.ResolveAndParse(Path.Combine(tempDir, "missing.bit"), null).Error!.Code);

        // Traversal via defaultBridgeFileName inside FPGALOADER_SOJ_DIR
        string sojDir = Path.Combine(tempDir, "soj");
        Directory.CreateDirectory(sojDir);
        string? prevEnv = Environment.GetEnvironmentVariable("FPGALOADER_SOJ_DIR");
        try
        {
            Environment.SetEnvironmentVariable("FPGALOADER_SOJ_DIR", sojDir);
            Assert.Equal("invalid_bridge_path",
                BridgeBitstreamStore.ResolveAndParse(null, "../escape.bin").Error!.Code);

            string validBridge = Path.Combine(sojDir, "bridge.bin");
            byte[] payload = [0xAA, 0x99, 0x55, 0x66, 0x10, 0x20, 0x30, 0x40];
            File.WriteAllBytes(validBridge, payload);

            var badHash = BridgeBitstreamStore.ResolveAndParse(null, "bridge.bin", expectedSha256: new string('f', 64));
            Assert.True(badHash.IsFailure);
            Assert.Equal("bridge_hash_mismatch", badHash.Error!.Code);

            var ok = BridgeBitstreamStore.ResolveAndParse(null, "bridge.bin");
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            var okPinned = BridgeBitstreamStore.ResolveAndParse(null, "bridge.bin", expectedSha256: ok.Value!.PayloadSha256);
            Assert.True(okPinned.IsSuccess, okPinned.Error?.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FPGALOADER_SOJ_DIR", prevEnv);
        }
    }

    [Fact]
    public void BpiFlashEngine_CfiValidationBoundaries_KillOffByOneAndMagicMutants()
    {
        // Too short (< 0x30)
        Assert.True(BpiFlashEngine.ParseCfiQuery(new byte[0x2F]).IsFailure);

        byte[] valid = new byte[0x31];
        valid[0x10] = (byte)'Q';
        valid[0x11] = (byte)'R';
        valid[0x12] = (byte)'Y';
        valid[0x13] = 0x01; // Intel command set
        valid[0x14] = 0x02;
        valid[0x27] = 24;   // 1 << 24 = 16 MiB
        valid[0x2C] = 1;    // 1 erase block region
        valid[0x2D] = 0xFF; // 256 blocks
        valid[0x2F] = 0x01; // 64 KiB block size
        var parsedValid = BpiFlashEngine.ParseCfiQuery(valid);
        Assert.True(parsedValid.IsSuccess);
        Assert.Equal(1L << 24, parsedValid.Value!.SizeBytes);
        Assert.Equal((ushort)0x0201, parsedValid.Value.PrimaryCommandSet);

        // Corrupt Q, R, Y individually
        foreach (int idx in new[] { 0x10, 0x11, 0x12 })
        {
            byte[] bad = [.. valid];
            bad[idx] = (byte)'X';
            Assert.True(BpiFlashEngine.ParseCfiQuery(bad).IsFailure);
        }

        // Size exponent bounds: 9 (<10) invalid, 10 valid, 32 valid, 33 (>32) invalid
        byte[] s9 = [.. valid]; s9[0x27] = 9;
        Assert.True(BpiFlashEngine.ParseCfiQuery(s9).IsFailure);
        byte[] s10 = [.. valid]; s10[0x27] = 10;
        Assert.Equal(1024L, BpiFlashEngine.ParseCfiQuery(s10).Value!.SizeBytes);
        byte[] s32 = [.. valid]; s32[0x27] = 32;
        Assert.Equal(1L << 32, BpiFlashEngine.ParseCfiQuery(s32).Value!.SizeBytes);
        byte[] s33 = [.. valid]; s33[0x27] = 33;
        Assert.True(BpiFlashEngine.ParseCfiQuery(s33).IsFailure);
    }

    [Fact]
    public void SfdpParser_HandlesMultiParameterHeadersAndInvalidTables()
    {
        Assert.True(SfdpParser.Parse(new byte[15]).IsFailure);
        byte[] badMagic = new byte[16];
        Assert.True(SfdpParser.Parse(badMagic).IsFailure);

        // Build SFDP with 2 parameter headers: header[0] = vendor (0xEF), header[1] = BFPT (0x00 LSB=0, MSB=0xFF)
        byte[] table = new byte[128];
        Encoding.ASCII.GetBytes("SFDP", table);
        table[4] = 0x00; // minor
        table[5] = 0x01; // major
        table[6] = 1;    // nph = 1 => 2 headers (0..1)
        table[7] = 0xFF;

        // Header 0 at offset 8: non-BFPT id=0xAA
        table[8] = 0xAA; table[9] = 0x00; table[10] = 0x01; table[11] = 2; table[12] = 0x70;
        // Header 1 at offset 16: BFPT idLSB=0x00, idMSB=0xFF, lenDwords=9, ptr=0x20
        table[16] = 0x00; table[17] = 0x00; table[18] = 0x01; table[19] = 9;
        table[20] = 0x20; table[21] = 0x00; table[22] = 0x00; table[23] = 0xFF;

        // BFPT at 0x20: dword[0]=4B flags(0b01) + sector 4K (4096) opcode 0x20; dword[1]=high-density 0x8000_001B (128 MiB -> 2^27 bits? 1<<(0x1B - 3))
        uint dw0 = (0b01u << 17) | (0x20u << 8) | 0xE5u;
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0x20), dw0);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0x24), 0x03FF_FFFFu); // 64 Mbit = 8 MiB
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0x20 + 7 * 4), 0x0000_000Cu); // 4K opcode 0x20 etc.

        var parsed = SfdpParser.Parse(table);
        Assert.True(parsed.IsSuccess, parsed.Error?.Message);
        Assert.Equal(8L * 1024 * 1024, parsed.Value!.SizeBytes);
        Assert.True(parsed.Value.Supports4ByteAddressing);
    }

    [Fact]
    public async Task SpiFlashEngine_RejectsFloatingBusJedecPatternsAndBoundsErrors()
    {
        foreach (byte[] badId in new[]
        {
            new byte[] { 0xFF, 0xFF, 0xFF },
            new byte[] { 0x00, 0x00, 0x00 },
        })
        {
            var eng = new SpiFlashEngine(new StaticJedecSpi(badId), HardwareCatalog.Default);
            var det = await eng.DetectAsync(CancellationToken.None);
            Assert.True(det.IsFailure);
        }

        // Valid W25Q32 simulated flash error & bounds checks
        var flash = new SimulatedSpiFlash(sizeBytes: 64 * 1024);
        var validEng = new SpiFlashEngine(flash, HardwareCatalog.Default);
        var geom = (await validEng.DetectAsync(CancellationToken.None)).Value!;
        Assert.True((await validEng.ReadAsync(geom, -1, 16, null, CancellationToken.None)).IsFailure);
        Assert.True((await validEng.ReadAsync(geom, geom.SizeBytes, 16, null, CancellationToken.None)).IsFailure);
    }

    [Fact]
    public async Task JtagChainSelection_ThreeTapNonUniformIr_AndSvfExecutorTdoMismatch_KillMutants()
    {
        // 3 TAPs BEFORE/AFTER selectedIdx=2 kills .Sum() -> .Max() mutant on Take(selectedIndex)!
        JtagChainDevice[] taps =
        [
            new(0x1111_1111, 8, "tap0"),
            new(0x2222_2222, 6, "tap1"),
            new(0x0000_481B, 8, "tap2-selected"),
        ];
        var chain = new JtagChainSelection(taps, selectedIndex: 2);
        Assert.Equal(22, chain.TotalIrBits);
        byte[] irPacked = chain.PackInstruction(0x11); // selected opcode 0x11 at bit offset 14
        Assert.Equal(3, irPacked.Length);
        // Bit offset 14 = byte 1 bit 6 -> (0x11 << 6) across byte 1 & byte 2, with trailing 1s in 0..13 (0xFF, 0x3F | 0x40 = 0x7F...)
        Assert.Equal((byte)0xFF, irPacked[0]);
        Assert.NotEqual(1, irPacked[0]);

        // Data Pack / Unpack with non-byte-aligned 13-bit width (13 + 2 BYPASS = 15 bits = 2 bytes)
        byte[] packedData = chain.PackData(13, new byte[] { 0xA5, 0x1F });
        Assert.Equal(2, packedData.Length);
        byte[] wireTdo = [0b1001_0100, 0b0111_1110]; // shifted left by 2 TDO bypass bits
        byte[] unpackedData = chain.UnpackData(13, wireTdo);
        Assert.Equal(2, unpackedData.Length);

        // Bounds errors & ParseMiscDevice errors
        Assert.Throws<ArgumentOutOfRangeException>(() => new JtagChainSelection(taps, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JtagChainSelection(taps, 3));
        Assert.True(JtagChainSelection.ParseMiscDevice("nocomma").IsFailure);
        Assert.True(JtagChainSelection.ParseMiscDevice("0xZZ,8").IsFailure);
        Assert.True(JtagChainSelection.ParseMiscDevice("0x1234,1").IsFailure);
        Assert.True(JtagChainSelection.ParseMiscDevice("0x1234,65").IsFailure);

        // TracingJtagTransport + SvfExecutor with STATE RESET + TDO check + failure OutcomeUnknown
        var sw = new StringWriter();
        var sim = SimulatedJtagTransport.CreateGowinDock();
        await using (var tracer = new TracingJtagTransport(sim, sw, "trace-test", ownsWriter: false))
        {
            var goodSvf = SvfParser.Parse("""
                TRST OFF;
                ENDIR IDLE;
                ENDDR IDLE;
                STATE RESET;
                SIR 8 TDI (11);
                SDR 32 TDI (00000000) TDO (0000081B) MASK (FFFFFFFF);
                RUNTEST IDLE 4 TCK ENDSTATE IDLE;
                """);
            Assert.True(goodSvf.IsSuccess, goodSvf.Error?.Message);
            var execOk = await SvfExecutor.ExecuteAsync(goodSvf.Value!, tracer, CancellationToken.None);
            Assert.True(execOk.IsSuccess, execOk.Error?.Message);

            // Failure after SIR -> must return OutcomeUnknown on op index > 0
            var badSvf = SvfParser.Parse("""
                SIR 8 TDI (11);
                SDR 32 TDI (00000000) TDO (FFFFFFFF) MASK (FFFFFFFF);
                """);
            var execFail = await SvfExecutor.ExecuteAsync(badSvf.Value!, tracer, CancellationToken.None);
            Assert.True(execFail.IsFailure);
            Assert.Equal("svf_tdo_mismatch", execFail.Error!.Code);
        }
        string jsonl = sw.ToString();
        Assert.Contains("\"op\":\"batch\"", jsonl);
        Assert.Contains("\"tdiSha256\"", jsonl);
        Assert.Contains("\"tdoSha256\"", jsonl);
    }

    [Fact]
    public void FormatParsersAndRegistry_CoverGzipErrorsExplicitTypesAndMultiSegmentImages()
    {
        // Multi-segment ParsedImage
        var multi = new ParsedImage(
            ImageFormat.IntelHex, null, null, ImageBitOrder.MsbFirst,
            [new(0, [1, 2]), new(0x10, [3, 4])],
            new Dictionary<string, string>(),
            ParsedImage.ComputeSha256([new(0, [1, 2]), new(0x10, [3, 4])]));
        Assert.Equal(4, multi.TotalBytes);
        byte[] flattened = multi.ToContiguousBytes();
        Assert.Equal(0x12, flattened.Length);
        Assert.Equal((byte)1, flattened[0]);
        Assert.Equal((byte)2, flattened[1]);
        Assert.All(flattened[2..0x10], b => Assert.Equal((byte)0xFF, b));
        Assert.Equal((byte)3, flattened[0x10]);
        Assert.Equal((byte)4, flattened[0x11]);

        // ImageFormatRegistry error paths
        Assert.Equal("empty_image", ImageFormatRegistry.ParseBytes([], "a.bin").Error!.Code);
        Assert.Equal("invalid_limit", ImageFormatRegistry.ParseBytes([1], "a.bin", maxBytes: 0).Error!.Code);
        Assert.Equal("image_not_found", ImageFormatRegistry.ParseFile(Path.Combine(tempDir, "missing.bin")).Error!.Code);
        var corruptGz = ImageFormatRegistry.ParseBytes(
            [0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0x07, 0x00], "bad.bin.gz");
        Assert.True(corruptGz.IsFailure);
        Assert.Equal("corrupt_gzip", corruptGz.Error!.Code);
        Assert.Equal("unknown_file_type", ImageFormatRegistry.ParseBytes([1, 2], "a.dat", "nope").Error!.Code);

        // Gzip bomb limit enforcement
        using var gzMs = new MemoryStream();
        using (var gz = new GZipStream(gzMs, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(new byte[1024]);
        Assert.Equal("decompressed_image_too_large",
            ImageFormatRegistry.ParseBytes(gzMs.ToArray(), "bomb.bin.gz", maxBytes: 128).Error!.Code);

        // AlteraPofParser invalid, truncated packet & missing 0x0011 packet
        Assert.Equal("invalid_pof_header", AlteraPofParser.Parse([0x00, 0x01]).Error!.Code);
        Assert.Equal("truncated_pof_packet",
            AlteraPofParser.Parse([(byte)'P', (byte)'O', (byte)'F', 0, 1, 0, 1, 0, 0, 0, 0x11, 0]).Error!.Code);
        Assert.Equal("missing_pof_data",
            AlteraPofParser.Parse([(byte)'P', (byte)'O', (byte)'F', 0, 1, 0, 0, 0, 0, 0, 0, 0]).Error!.Code);
    }

    private sealed class StaticJedecSpi(byte[] jedec) : ISpiTransport
    {
        public AdapterCapabilities Capabilities { get; } = new("stub", "stub", false, true, false, false, 1000, 1000, QualificationLevel.Simulated);
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint maxHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(maxHz));
        public ValueTask<CommandResult<byte[]>> TransferAsync(ReadOnlyMemory<byte> txData, int rxLength, SpiTransferMode mode, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<byte[]>.Ok(rxLength == jedec.Length ? jedec : new byte[rxLength]));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
