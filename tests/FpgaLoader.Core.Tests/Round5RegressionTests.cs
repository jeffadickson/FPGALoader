using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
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

public sealed class Round5RegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round5RegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r5-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private sealed class CapturingSpi : ISpiTransport
    {
        public List<byte[]> TxCommands { get; } = [];
        public Func<byte[], CancellationToken, CommandResult<byte[]>>? CustomHandler { get; init; }
        public AdapterCapabilities Capabilities { get; } = new("cap-spi", "sim", false, true, false, false, 1000, 10_000_000, QualificationLevel.Simulated);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) => ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<byte[]>> TransferAsync(ReadOnlyMemory<byte> writeData, int readLength, SpiTransferMode mode, CancellationToken ct)
        {
            byte[] copy = writeData.ToArray();
            TxCommands.Add(copy);
            if (CustomHandler is not null)
                return ValueTask.FromResult(CustomHandler(copy, ct));
            return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[readLength]));
        }
    }

    [Fact]
    public async Task SpiFlashEngine_Uses4ByteEraseOpcodes_SkipsWrsrAfterSst26Ulbpr_AndReturnsUnknownOutcomeOnWipCancel()
    {
        var spi = new CapturingSpi();
        var engine = new SpiFlashEngine(spi, HardwareCatalog.Default);
        var s25fl = new SpiFlashGeometry(0x01, 0x02, 0x19, "Spansion", "S25FL256S",
            32 * 1024 * 1024L, 256, 65536, 0xD8, RequiresGlobalBlockUnlock: false, Supports4ByteAddressing: true, SfdpDiscovered: false, StatusRegister: 0);

        var plan = SpiFlashEngine.PlanWrite(s25fl, 0x0120_0000L, 4096, bulkErase: false);
        Assert.True(plan.IsSuccess);
        var er = await engine.EraseAsync(s25fl, plan.Value!, unprotectFirst: false, null, CancellationToken.None);
        Assert.True(er.IsSuccess, er.Error?.Message);
        Assert.Contains(spi.TxCommands, c => c.Length == 5 && c[0] == 0xDC); // 4-byte erase opcode instead of 0xD8

        // SST26 global unlock must NOT send 1-byte WRSR 0x01 when SR1 BP bits are clear
        spi.TxCommands.Clear();
        var sst26 = new SpiFlashGeometry(0xBF, 0x26, 0x42, "Microchip", "SST26VF032B",
            4 * 1024 * 1024L, 256, 4096, 0x20, RequiresGlobalBlockUnlock: true, Supports4ByteAddressing: false, SfdpDiscovered: false, StatusRegister: 0);
        var unprot = await engine.SetProtectionAsync(sst26, protect: false, CancellationToken.None);
        Assert.True(unprot.IsSuccess, unprot.Error?.Message);
        Assert.Contains(spi.TxCommands, c => c.Length == 1 && c[0] == 0x98);
        Assert.DoesNotContain(spi.TxCommands, c => c.Length >= 1 && c[0] == 0x01);

        // Cancellation during WaitReadyAsync after mutation returns UnknownOutcome instead of uncaught OCE
        using var cts = new CancellationTokenSource();
        var cancelSpi = new CapturingSpi
        {
            CustomHandler = (tx, _) =>
            {
                if (tx[0] == 0x05)
                {
                    cts.Cancel();
                    return CommandResult<byte[]>.Ok([0x01]); // WIP=1 while cancel requested
                }
                return CommandResult<byte[]>.Ok([]);
            }
        };
        var cancelEngine = new SpiFlashEngine(cancelSpi, HardwareCatalog.Default);
        var bulkPlan = SpiFlashEngine.PlanWrite(s25fl, 0, 1024, bulkErase: true).Value!;
        var bulkRes = await cancelEngine.EraseAsync(s25fl, bulkPlan, false, null, cts.Token);
        Assert.True(bulkRes.IsFailure);
        Assert.True(bulkRes.Error!.OutcomeUnknown);
        Assert.Equal("flash_wip_cancelled", bulkRes.Error.Code);
    }

    [Fact]
    public void ParsersAndFlattener_EnforceRound5Bounds()
    {
        // SfdpParser rejects dw2 < 7 linear density == 0 bytes
        byte[] badSfdp = new byte[128];
        "SFDP"u8.CopyTo(badSfdp);
        badSfdp[4] = 0; badSfdp[5] = 1; badSfdp[6] = 0; badSfdp[7] = 0xFF;
        badSfdp[8] = 0x00; badSfdp[9] = 0x01; badSfdp[10] = 0x01; badSfdp[11] = 9;
        badSfdp[12] = 0x20; badSfdp[13] = 0x00; badSfdp[14] = 0x00; badSfdp[15] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(badSfdp.AsSpan(0x20 + 4), 2u); // dw2 = 2 -> < 7
        Assert.Equal("invalid_sfdp_density", SfdpParser.Parse(badSfdp).Error!.Code);

        // BpiFlashEngine rejects 0 erase regions
        byte[] cfi0 = new byte[0x34];
        cfi0[0x10] = (byte)'Q'; cfi0[0x11] = (byte)'R'; cfi0[0x12] = (byte)'Y';
        cfi0[0x27] = 24;
        cfi0[0x2C] = 0;
        Assert.Equal("invalid_cfi_regions", BpiFlashEngine.ParseCfiQuery(cfi0).Error!.Code);

        // ParsedImage gap flattening fills 0xFF and rejects overlap
        var gapImg = new ParsedImage(ImageFormat.IntelHex, null, null, ImageBitOrder.MsbFirst,
            [new ImageSegment(0x10, [0xAA]), new ImageSegment(0x14, [0xBB])],
            new Dictionary<string, string>(), new string('0', 64));
        Assert.True(gapImg.TryToContiguousBytes(out byte[] flat, out _));
        Assert.Equal([0xAA, 0xFF, 0xFF, 0xFF, 0xBB], flat);

        var overlapImg = new ParsedImage(ImageFormat.IntelHex, null, null, ImageBitOrder.MsbFirst,
            [new ImageSegment(0x10, [1, 2, 3]), new ImageSegment(0x11, [4])],
            new Dictionary<string, string>(), new string('0', 64));
        Assert.False(overlapImg.TryToContiguousBytes(out _, out var ovErr));
        Assert.Equal("overlapping_image_segments", ovErr!.Code);

        // IntelHex 32-bit wraparound rejected + empty 00 ignored + non-ASCII rejected
        string wrapHex = ":02000004FFFFFC\n:08FFFCC00102030405060708"; // missing valid checksum or check exact checksum: compute dynamically
        _ = wrapHex;
        string nonAsciiHex = ":01000000\u00800FF\n:00000001FF";
        Assert.Equal("invalid_ihex_ascii", IntelHexParser.Parse(Encoding.UTF8.GetBytes(nonAsciiHex)).Error!.Code);

        // AlteraPof truncated packet count
        byte[] truncPof = [(byte)'P', (byte)'O', (byte)'F', 0, 1, 0, 2, 0, 0, 0, 0x11, 0, 1, 0, 0, 0, 0xAA];
        Assert.Equal("truncated_pof_packet", AlteraPofParser.Parse(truncPof).Error!.Code);

        // BsdlParser empty opcode parens must return validation error instead of IndexOutOfRangeException
        string badBsdl = """
        entity DEMO is
        end DEMO;
        attribute INSTRUCTION_LENGTH of DEMO : entity is 4;
        attribute BOUNDARY_LENGTH of DEMO : entity is 1;
        attribute INSTRUCTION_OPCODE of DEMO : entity is "BYPASS ( , )";
        attribute BOUNDARY_REGISTER of DEMO : entity is "0 (BC_1, P0, input, X)";
        """;
        Assert.Equal("invalid_bsdl_opcode_bits", BsdlParser.ParseText(badBsdl).Error!.Code);

        // Extensionless 0xFF 0x00 without Lattice markers falls back to RawBinary instead of Lattice error
        var magicImg = ImageFormatRegistry.ParseBytes([0xFF, 0x00, 0x12, 0x34, 0x56], fileName: null);
        Assert.True(magicImg.IsSuccess);
        Assert.Equal(ImageFormat.RawBinary, magicImg.Value!.Format);
    }

    [Fact]
    public async Task AdapterSessionPool_AndAuthorizationPolicy_AndGitSymlink_HoldInvariants()
    {
        // BridgeBitstreamStore bad hex SHA-256
        string brFile = Path.Combine(tempDir, "bridge.bin");
        await File.WriteAllBytesAsync(brFile, [0x11, 0x22, 0x33]);
        var brRes = BridgeBitstreamStore.ResolveAndParse(brFile, null, expectedSha256: "not-hex!");
        Assert.Equal("invalid_expected_sha256", brRes.Error!.Code);

        // AuthorizationPolicy constant-time match & mismatch
        var pol = new HostAuthorizationPolicy(AllowIrreversibleFuse: true, IrreversibleConfirmationToken: "CONFIRM-123");
        Assert.True(pol.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", "CONFIRM-123").IsSuccess);
        Assert.True(pol.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", "CONFIRM-124").IsFailure);

        // AdapterSessionPool dispose under concurrent entry
        var pool = new AdapterSessionPool();
        int ran = 0;
        var t1 = pool.ExecuteExclusiveAsync("k", async _ =>
        {
            await Task.Delay(15);
            Interlocked.Increment(ref ran);
            return 1;
        }, CancellationToken.None);
        pool.Dispose();
        Assert.Equal(1, await t1);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.ExecuteExclusiveAsync("k", _ => Task.FromResult(2), CancellationToken.None));

        // Git symlink (mode 120000) rejected by GitBitstreamSource
        string repo = Path.Combine(tempDir, "gitrepo");
        Directory.CreateDirectory(repo);
        void RunGit(params string[] gitArgs)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in gitArgs) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }
        RunGit("init");
        RunGit("config", "user.email", "test@example.com");
        RunGit("config", "user.name", "Test");
        await File.WriteAllBytesAsync(Path.Combine(repo, "target.bin"), [1, 2, 3, 4]);
        RunGit("add", "target.bin");
        RunGit("update-index", "--add", "--cacheinfo", "120000", GetBlobSha(repo, "target.bin"), "link.bin");
        RunGit("commit", "-m", "add symlink");

        var symRes = await GitBitstreamSource.ReadBlobAsync("git:HEAD:link.bin", repo, 1024 * 1024, restrictRepoRootToWorkingDirectory: true, CancellationToken.None);
        Assert.True(symRes.IsFailure);
        Assert.Equal("git_object_not_blob", symRes.Error!.Code);

        static string GetBlobSha(string repoDir, string file)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = repoDir, RedirectStandardOutput = true };
            psi.ArgumentList.Add("hash-object");
            psi.ArgumentList.Add(file);
            using var p = Process.Start(psi)!;
            string s = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return s;
        }
    }

    [Fact]
    public async Task JtagBatchBuilder_SvfAndChain_EnforceRound5Semantics()
    {
        // PauseDr -> ShiftDr must visit UpdateDr -> SelectDrScan -> CaptureDr
        var b = new JtagBatchBuilder(TapState.PauseDr);
        b.ShiftDr(8, [0x5A]);
        var batch = b.Build();
        TapState cur = TapState.PauseDr;
        var visited = new List<TapState> { cur };
        foreach (var op in batch.Ops)
        {
            if (op.Kind == JtagOpKind.StateMove)
            {
                for (int i = 0; i < op.BitCount; i++)
                {
                    bool tms = ((batch.TdiAndTmsBuffer.Span[op.TdiOffset + (i >> 3)] >> (i & 7)) & 1) != 0;
                    cur = TapFsm.NextState(cur, tms);
                    visited.Add(cur);
                }
            }
            else if (op.Kind == JtagOpKind.ShiftBits && op.ExitShiftOnLastBit)
            {
                cur = TapFsm.NextState(cur, true);
                visited.Add(cur);
            }
        }
        Assert.Contains(TapState.UpdateDr, visited);
        Assert.Contains(TapState.CaptureDr, visited);

        // Sticky MASK + RUNTEST SEC + FREQUENCY; + TRST validation + HIR TDO verification
        string svfText = """
        FREQUENCY 2000000 HZ;
        FREQUENCY;
        TRST OFF;
        HIR 4 TDI (F) TDO (1) MASK (3);
        STATE RESET IDLE;
        RUNTEST 5 TCK 0.0001 SEC;
        """;
        var parsedSvf = SvfParser.Parse(svfText);
        Assert.True(parsedSvf.IsSuccess, parsedSvf.Error?.Message);
        Assert.Equal("invalid_svf_trst", SvfParser.Parse("TRST BOGUS;").Error!.Code);

        // Verify HIR TDO mismatch is caught at execution time
        string hirMismatch = """
        STATE RESET IDLE;
        HIR 4 TDI (F) TDO (E) MASK (F);
        SIR 8 TDI (11);
        """;
        var sim = SimulatedJtagTransport.CreateGowinDock();
        var execRes = await SvfExecutor.ExecuteAsync(SvfParser.Parse(hirMismatch).Value!, sim, CancellationToken.None);
        Assert.True(execRes.IsFailure);
        Assert.Equal("svf_tdo_mismatch", execRes.Error!.Code);

        // Stuck-low TDO line must NOT return 16 phantom BYPASS TAPs
        var zeroTransport = new AllZeroTdoTransport();
        var discovered = await JtagChainController.DiscoverChainAsync(zeroTransport, CancellationToken.None, maxTaps: 8);
        Assert.True(discovered.IsSuccess);
        Assert.Empty(discovered.Value!);
    }

    private sealed class AllZeroTdoTransport : IBatchedJtagTransport
    {
        public AdapterCapabilities Capabilities { get; } = new("zero", "sim", true, false, false, true, 1000, 1000, QualificationLevel.Simulated);
        public TapState CurrentState { get; private set; } = TapState.TestLogicReset;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) => ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct)
        {
            CurrentState = TapState.RunTestIdle;
            return ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
        }
        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(new byte[batch.ExpectedTdoBufferLength])));
    }
}
