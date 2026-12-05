using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class Round6RegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round6RegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r6-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private sealed class CapturingUsbIo : IUsbEndpointIo
    {
        public List<(byte EpOut, byte[] Data)> BulkWrites { get; } = [];
        public Queue<CommandResult<byte[]>> BulkReads { get; } = new();
        public Func<byte, CommandResult<byte[]>>? CustomBulkReadHandler { get; init; }
        public List<byte[]> ControlTransfers { get; } = [];
        public Func<byte, byte, ushort, ushort, Memory<byte>, CommandResult<int>>? CustomControlHandler { get; init; }

        public ValueTask<CommandResult<int>> ControlTransferAsync(
            byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            ControlTransfers.Add([requestType, request, (byte)(value & 0xFF), (byte)(value >> 8)]);
            if (CustomControlHandler is not null)
                return ValueTask.FromResult(CustomControlHandler(requestType, request, value, index, data));
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<int>> BulkWriteAsync(
            byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            BulkWrites.Add((endpointOut, data.ToArray()));
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<byte[]>> BulkReadAsync(
            byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken) =>
            ValueTask.FromResult(BulkReads.Count > 0
                ? BulkReads.Dequeue()
                : CustomBulkReadHandler is not null
                    ? CustomBulkReadHandler(endpointIn)
                    : CommandResult<byte[]>.Ok([]));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedSpi : ISpiTransport
    {
        public Func<byte[], int, CancellationToken, CommandResult<byte[]>> Handler { get; init; } =
            (_, len, _) => CommandResult<byte[]>.Ok(new byte[len]);
        public AdapterCapabilities Capabilities { get; } =
            new("scripted-spi", "sim", false, true, false, false, 1000, 10_000_000, QualificationLevel.Simulated);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<byte[]>> TransferAsync(
            ReadOnlyMemory<byte> writeData, int readLength, SpiTransferMode mode, CancellationToken ct) =>
            ValueTask.FromResult(Handler(writeData.ToArray(), readLength, ct));
    }

    private sealed class FixedJtagTransport : IBatchedJtagTransport
    {
        public byte[] NextTdo { get; set; } = [0x00];
        public AdapterCapabilities Capabilities { get; } =
            new("mock", "mock", true, false, false, true, 1000, 10_000_000, QualificationLevel.Simulated);
        public TapState CurrentState => TapState.RunTestIdle;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] tdo = new byte[batch.ExpectedTdoBufferLength];
            NextTdo.AsSpan(0, Math.Min(NextTdo.Length, tdo.Length)).CopyTo(tdo);
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdo)));
        }
    }

    [Fact]
    public void BitstreamSimd_TryPackAsciiBitsBytes_MatchesScalarAndRejectsInvalidIndexAcrossLengths()
    {
        var rng = new Random(60601);
        foreach (int bitLen in new[] { 0, 8, 16, 24, 32, 48, 64, 136 })
        {
            byte[] ascii = new byte[bitLen];
            byte[] expected = new byte[bitLen / 8];
            for (int i = 0; i < bitLen; i++)
            {
                int bit = rng.Next(2);
                ascii[i] = (byte)('0' + bit);
                if (bit == 1)
                    expected[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            }

            byte[] actual = new byte[bitLen / 8];
            Assert.True(BitstreamSimd.TryPackAsciiBits(ascii, actual, out int invalidIdx));
            Assert.Equal(-1, invalidIdx);
            Assert.Equal(expected, actual);

            if (bitLen > 0)
            {
                int badPos = bitLen - 1;
                ascii[badPos] = (byte)'2';
                Assert.False(BitstreamSimd.TryPackAsciiBits(ascii, actual, out int reportedBad));
                Assert.Equal(badPos, reportedBad);

                if (bitLen >= 32)
                {
                    ascii[badPos] = (byte)'1';
                    ascii[17] = (byte)'x';
                    Assert.False(BitstreamSimd.TryPackAsciiBits(ascii, actual, out int midBad));
                    Assert.Equal(17, midBad);
                }
            }
        }
    }

    [Fact]
    public async Task FtdiMpsseUsbTransport_UsesChannelIndexedDefaultEndpoints()
    {
        var usb = new CapturingUsbIo();
        await using var chB = new FtdiMpsseUsbTransport(usb, "ft2232-b", channel: 2);
        var init = await chB.InitializeAsync(6_000_000, CancellationToken.None);
        Assert.True(init.IsSuccess, init.Error?.Message);
        Assert.Single(usb.BulkWrites);
        Assert.Equal((byte)0x04, usb.BulkWrites[0].EpOut); // Channel B OUT endpoint = 0x04 (not 0x02)
    }

    [Fact]
    public async Task Ch347_SplitsShiftsAbove507Bytes_AndCmsisDapRejectsShortTdo()
    {
        // CH347 >507 byte shift
        var usb = new CapturingUsbIo();
        var ch347 = new Ch347JtagTransport(usb);
        byte[] payload = new byte[600];
        new Random(42).NextBytes(payload);
        var b1 = new JtagBatchBuilder(TapState.RunTestIdle);
        b1.ShiftDr(600 * 8, payload, captureTdo: false);
        var batch = b1.Build();
        var chRes = await ch347.ExecuteBatchAsync(batch, CancellationToken.None);
        Assert.True(chRes.IsSuccess, chRes.Error?.Message);
        Assert.Equal(2, usb.BulkWrites.Count(w => w.Data[0] == 0xD3));
        Assert.True(usb.BulkWrites.All(w => w.Data.Length <= 510));

        // CMSIS-DAP short TDO response must fail instead of silent zero padding
        var dapUsb = new CapturingUsbIo
        {
            CustomBulkReadHandler = _ => CommandResult<byte[]>.Ok([0x14, 0x00]) // OK header, missing TDO capture payload
        };
        var dap = new CmsisDapJtagTransport(dapUsb);
        var b2 = new JtagBatchBuilder(TapState.RunTestIdle);
        b2.ShiftDr(16, [0xAA, 0x55], captureTdo: true, endState: TapState.PauseDr);
        var shiftRead = b2.Build();
        var dapRes = await dap.ExecuteBatchAsync(shiftRead, CancellationToken.None);
        Assert.True(dapRes.IsFailure);
        Assert.Equal("cmsisdap_short_tdo_response", dapRes.Error!.Code);
    }

    [Fact]
    public async Task UsbDfuTransport_RejectsOversizedPayload_AndMarksPostMutationPollFailureUnknownOutcome()
    {
        var usb = new CapturingUsbIo();
        await using var dfu = new UsbDfuTransport(usb, interfaceIndex: 0, blockSize: 16);

        // Exceeding 65535 * 16 bytes is caught before any USB transfers
        byte[] oversized = new byte[(ushort.MaxValue * 16) + 1];
        var overRes = await dfu.DownloadAsync(0, oversized, null, CancellationToken.None);
        Assert.True(overRes.IsFailure);
        Assert.Equal("dfu_payload_too_large", overRes.Error!.Code);
        Assert.Empty(usb.ControlTransfers);

        // Post-mutation DFU_GETSTATUS failure becomes OutcomeUnknown
        int call = 0;
        var faultUsb = new CapturingUsbIo
        {
            CustomControlHandler = (_, req, _, _, data) =>
            {
                if (req == 3) // DFU_GETSTATUS
                {
                    call++;
                    if (call == 1)
                    {
                        data.Span.Clear();
                        data.Span[4] = 2; // dfuIDLE
                        return CommandResult<int>.Ok(6);
                    }
                    return CommandResult<int>.Fail(CommandError.Execution("usb_stall", "Disconnected mid-poll"));
                }
                return CommandResult<int>.Ok(data.Length);
            }
        };
        await using var dfu2 = new UsbDfuTransport(faultUsb, interfaceIndex: 0, blockSize: 16);
        var res = await dfu2.DownloadAsync(0, new byte[8], null, CancellationToken.None);
        Assert.True(res.IsFailure);
        Assert.True(res.Error!.OutcomeUnknown);
        Assert.NotNull(res.Error.Recovery);
    }

    [Fact]
    public async Task SvfExecutor_ReturnsOutcomeUnknownOnTdoMismatchAndMidScriptCancel()
    {
        var svf = SvfParser.Parse("SIR 8 TDI (AA) TDO (FF) MASK (FF);\nSIR 8 TDI (55);").Value!;
        var mock = new FixedJtagTransport { NextTdo = [0x00] };
        var res = await SvfExecutor.ExecuteAsync(svf, mock, CancellationToken.None);
        Assert.True(res.IsFailure);
        Assert.True(res.Error!.OutcomeUnknown);
        Assert.Equal("svf_tdo_mismatch", res.Error.Code);
        Assert.Contains("line 1", res.Error.Message);
        Assert.NotNull(res.Error.Recovery);

        // Mid-script cancellation after step 1 is also OutcomeUnknown
        using var cts = new CancellationTokenSource();
        var cancelTransport = new CancelAfterFirstBatchJtag(cts);
        var twoStep = SvfParser.Parse("SIR 8 TDI (AA);\nSIR 8 TDI (55);").Value!;
        var cancelRes = await SvfExecutor.ExecuteAsync(twoStep, cancelTransport, cts.Token);
        Assert.True(cancelRes.IsFailure);
        Assert.True(cancelRes.Error!.OutcomeUnknown);
        Assert.Equal("svf_cancelled", cancelRes.Error.Code);
    }

    private sealed class CancelAfterFirstBatchJtag(CancellationTokenSource cts) : IBatchedJtagTransport
    {
        private int batches;
        public AdapterCapabilities Capabilities { get; } =
            new("mock", "mock", true, false, false, true, 1000, 10_000_000, QualificationLevel.Simulated);
        public TapState CurrentState => TapState.RunTestIdle;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++batches == 1)
                cts.Cancel();
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(
                new JtagBatchResult(new byte[batch.ExpectedTdoBufferLength])));
        }
    }

    [Fact]
    public async Task SpiFlashEngine_ReturnsUnknownOutcomeWhenCancelledAfterUnprotect()
    {
        using var cts = new CancellationTokenSource();
        bool unprotectWrsrDone = false;
        var spi = new ScriptedSpi
        {
            Handler = (tx, len, ct) =>
            {
                if (tx[0] == 0x01)
                    unprotectWrsrDone = true;
                else if (tx[0] == 0x06 && unprotectWrsrDone) // WREN of EraseAsync after SetProtectionAsync completed
                    cts.Cancel();
                else if (tx[0] == 0x20 && unprotectWrsrDone)
                    ct.ThrowIfCancellationRequested();
                return CommandResult<byte[]>.Ok(new byte[len]);
            }
        };
        var engine = new SpiFlashEngine(spi, HardwareCatalog.Default);
        var geom = new SpiFlashGeometry(0xEF, 0x40, 0x18, "Winbond", "W25Q128",
            16 * 1024 * 1024, 256, 4096, 0x20, false, false, false, StatusRegister: 0x1C);
        var plan = SpiFlashEngine.PlanWrite(geom, 0, 256, bulkErase: false).Value!;
        var res = await engine.EraseAsync(geom, plan, unprotectFirst: true, null, cts.Token);
        Assert.True(res.IsFailure);
        Assert.True(res.Error!.OutcomeUnknown);
        Assert.Equal("flash_erase_cancelled", res.Error.Code);
    }

    [Fact]
    public void GitBitstreamSource_RejectsEscapingAlternatesFileInGitDir()
    {
        string repo = Path.Combine(tempDir, "repo");
        string outside = Path.Combine(tempDir, "outside-git");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(outside);

        RunGit(repo, "init");
        RunGit(repo, "config user.email test@example.com");
        RunGit(repo, "config user.name TestUser");
        File.WriteAllBytes(Path.Combine(repo, "top.bin"), [0xDE, 0xAD, 0xBE, 0xEF]);
        RunGit(repo, "add top.bin");
        RunGit(repo, "commit -m init");

        // Escape via .git/objects/info/alternates pointing outside repo root
        string infoDir = Path.Combine(repo, ".git", "objects", "info");
        Directory.CreateDirectory(infoDir);
        File.WriteAllText(Path.Combine(infoDir, "alternates"), "../../../outside-git\n");

        var res = GitBitstreamSource.ReadBlob("git:HEAD:top.bin", repo, 1024 * 1024, restrictRepoRootToWorkingDirectory: true);
        Assert.True(res.IsFailure);
        Assert.Equal("git_repo_outside_workspace", res.Error!.Code);
    }

    private static void RunGit(string cwd, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
    }
}
