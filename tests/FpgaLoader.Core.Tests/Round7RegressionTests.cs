using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class Round7RegressionTests
{
    private sealed class MockBypassChainTransport : IBatchedJtagTransport
    {
        private int shiftCount;
        public AdapterCapabilities Capabilities { get; } =
            new("mock-chain", "sim", true, false, false, true, 1_000, 10_000_000, QualificationLevel.Simulated);
        public TapState CurrentState { get; private set; } = TapState.TestLogicReset;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct)
        {
            CurrentState = TapState.RunTestIdle;
            return ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
        }

        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            byte[] tdo = new byte[batch.ExpectedTdoBufferLength];
            Array.Fill(tdo, (byte)0xFF);
            foreach (var op in batch.Ops)
            {
                if (op.Kind != JtagOpKind.ShiftBits || !op.CaptureTdo)
                    continue;

                if (shiftCount++ == 0)
                {
                    // DiscoverChain: bit 0 = 0 (BYPASS TAP[0]), bits 1..32 = 0x0100281B (TAP[1]), remaining bits 1 (TDI pull-up)
                    ClearBit(tdo, op.TdoOffset, 0);
                    uint id1 = 0x0100281Bu;
                    for (int b = 0; b < 32; b++)
                        WriteBit(tdo, op.TdoOffset, 1 + b, ((id1 >> b) & 1) != 0);
                }
                else
                {
                    // VerifyChain IR probe: TAP[0] IR=4 (Capture-IR=01 at offset 0), TAP[1] IR=8 (Capture-IR=01 at offset 4), then IrMarker at offset 12
                    WriteBit(tdo, op.TdoOffset, 0, true);
                    WriteBit(tdo, op.TdoOffset, 1, false);
                    WriteBit(tdo, op.TdoOffset, 4, true);
                    WriteBit(tdo, op.TdoOffset, 5, false);
                    const ulong IrMarker = 0x85B18CF947312ADEUL;
                    for (int b = 0; b < 64; b++)
                        WriteBit(tdo, op.TdoOffset, 12 + b, ((IrMarker >> b) & 1) != 0);
                }
                CurrentState = op.ExitShiftOnLastBit ? TapState.Exit1Dr : op.TargetState;
            }
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdo)));
        }

        private static void ClearBit(byte[] buf, int baseOff, int bit) =>
            buf[baseOff + (bit >> 3)] &= (byte)~(1 << (bit & 7));

        private static void WriteBit(byte[] buf, int baseOff, int bit, bool one)
        {
            int idx = baseOff + (bit >> 3);
            byte mask = (byte)(1 << (bit & 7));
            if (one) buf[idx] |= mask;
            else buf[idx] &= (byte)~mask;
        }
    }

    private sealed class RecordingUsbIo : IUsbEndpointIo
    {
        public List<byte[]> Writes { get; } = [];
        public ValueTask<CommandResult<int>> ControlTransferAsync(
            byte rt, byte req, ushort val, ushort idx, Memory<byte> data, int timeoutMs, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        public ValueTask<CommandResult<int>> BulkWriteAsync(
            byte epOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken ct)
        {
            Writes.Add(data.ToArray());
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }
        public ValueTask<CommandResult<byte[]>> BulkReadAsync(
            byte epIn, int maxBytes, int timeoutMs, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<byte[]>.Ok([]));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task JtagChainSelection_VerifyChainAsync_AcceptsPureBypassNeighborTapDeclaredAsZero()
    {
        var chain = new JtagChainSelection(
        [
            new JtagChainDevice(0u, 4, "bypass-neighbor"),
            new JtagChainDevice(0x0100281Bu, 8, "gw2a"),
        ], selectedIndex: 1);

        var transport = new MockBypassChainTransport();
        var verify = await chain.VerifyChainAsync(transport, CancellationToken.None);
        Assert.True(verify.IsSuccess, verify.Error?.Message);
    }

    [Fact]
    public async Task FtdiMpsseSpiTransport_ChunksLargeTxOver64KiB_AndRejectsNegativeRxLen()
    {
        var usb = new RecordingUsbIo();
        await using var spi = new FtdiMpsseSpiTransport(usb);

        var negRes = await spi.TransferAsync(ReadOnlyMemory<byte>.Empty, -1, SpiTransferMode.Single, CancellationToken.None);
        Assert.True(negRes.IsFailure);
        Assert.Equal("invalid_spi_read_length", negRes.Error!.Code);

        byte[] bigTx = new byte[70_000];
        new Random(707).NextBytes(bigTx);
        var okRes = await spi.TransferAsync(bigTx, 0, SpiTransferMode.Single, CancellationToken.None);
        Assert.True(okRes.IsSuccess, okRes.Error?.Message);
        Assert.Single(usb.Writes);

        byte[] frame = usb.Writes[0];
        // Assert CS low (3B) + chunk 1 (3B header + 65536B payload) + chunk 2 (3B header + 4464B payload) + CS high (3B)
        Assert.Equal(3 + (3 + 65536) + (3 + 4464) + 3, frame.Length);
        Assert.Equal((byte)0x11, frame[3]);
        Assert.Equal((byte)0xFF, frame[4]);
        Assert.Equal((byte)0xFF, frame[5]);
        int secondHeader = 3 + 3 + 65536;
        Assert.Equal((byte)0x11, frame[secondHeader]);
        ushort expectedRemMinus1 = 4464 - 1;
        Assert.Equal((byte)(expectedRemMinus1 & 0xFF), frame[secondHeader + 1]);
        Assert.Equal((byte)(expectedRemMinus1 >> 8), frame[secondHeader + 2]);
    }

    [Fact]
    public void SvfParser_RejectsNaNFrequencyAndDuplicateKeywords_AndHandlesSmaskAndMultilineHex()
    {
        var nanRes = SvfParser.Parse("FREQUENCY NaN HZ;");
        Assert.True(nanRes.IsFailure);
        Assert.Equal("invalid_svf_frequency", nanRes.Error!.Code);

        var dupRes = SvfParser.Parse("SIR 8 TDI (AA) TDI (55);");
        Assert.True(dupRes.IsFailure);
        Assert.Equal("duplicate_svf_scan_kw", dupRes.Error!.Code);

        var okRes = SvfParser.Parse("SDR 16 TDI (\n  12\t34 ) SMASK (FFFF);");
        Assert.True(okRes.IsSuccess, okRes.Error?.Message);
        var scan = okRes.Value!.Operations[0].Scan!;
        Assert.Equal([0x34, 0x12], scan.Tdi);
    }

    [Fact]
    public void CatalogOverlay_AndSpiFlashEngine_RejectExtremeFlashQuirkSizesAndOverflowCleanly()
    {
        string badOverlay = """
        {
          "flashQuirks": [
            { "manufacturerId": "0x01", "vendorName": "Evil", "pageSizeBytes": 4, "sectorSizeBytes": 1 }
          ]
        }
        """;
        var res = HardwareCatalog.Default.WithOverlayJson(badOverlay);
        Assert.True(res.IsFailure);
        Assert.Equal("invalid_flash_quirk", res.Error!.Code);

        var hugePageGeom = new SpiFlashGeometry(0xEF, 0x40, 0x18, "Test", "Big",
            long.MaxValue, int.MaxValue, 4096, 0x20, false, Supports4ByteAddressing: true, false, 0);
        var plan = SpiFlashEngine.PlanWrite(hugePageGeom, 0, long.MaxValue, bulkErase: true);
        Assert.True(plan.IsFailure);
        Assert.Equal("flash_plan_overflow", plan.Error!.Code);

        var tinySectorGeom = new SpiFlashGeometry(0xEF, 0x40, 0x18, "Test", "TinySector",
            16 * 1024 * 1024, 256, 1, 0x20, false, Supports4ByteAddressing: false, false, 0);
        var tooManySectors = SpiFlashEngine.PlanWrite(tinySectorGeom, 0, 1024 * 1024, bulkErase: false);
        Assert.True(tooManySectors.IsFailure);
        Assert.Equal("flash_plan_too_large", tooManySectors.Error!.Code);
    }

    [Fact]
    public void CommandResultJson_ThrowsJsonExceptionOnNonBooleanIsSuccess()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<CommandResult<int>>("{\"isSuccess\":123}"));
    }

    [Fact]
    public async Task XvcClientTransport_PoisonsConnectionAfterMidFrameEof()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var s = client.GetStream();
            byte[] buf = new byte[64];
            int n = await s.ReadAsync(buf);
            Assert.StartsWith("getinfo:", Encoding.ASCII.GetString(buf, 0, n));
            await s.WriteAsync("xvcServer_v1.0:1024\n"u8.ToArray());
            await s.FlushAsync();

            // Read settck request, then abruptly close TCP socket without sending 4-byte response
            _ = await s.ReadAsync(buf);
            client.Close();
        });

        var connectRes = await XvcClientTransport.ConnectAsync("127.0.0.1", port, CancellationToken.None);
        Assert.True(connectRes.IsSuccess, connectRes.Error?.Message);
        await using var xvc = connectRes.Value!;

        var firstFail = await xvc.SetClockHzAsync(1_000_000, CancellationToken.None);
        Assert.True(firstFail.IsFailure);
        Assert.Equal("xvc_settck_failed", firstFail.Error!.Code);

        var secondFail = await xvc.SetClockHzAsync(1_000_000, CancellationToken.None);
        Assert.True(secondFail.IsFailure);
        Assert.Equal("xvc_transport_faulted", secondFail.Error!.Code);

        await serverTask;
    }
}
