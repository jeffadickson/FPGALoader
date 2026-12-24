using System.Buffers.Binary;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Devices;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class UsbTransportTests
{
    private sealed class FakeUsbEndpointIo : IUsbEndpointIo
    {
        public List<(byte ReqType, byte Req, ushort Value, ushort Index, byte[] Data)> ControlCalls { get; } = [];
        public List<(byte Ep, byte[] Data)> Writes { get; } = [];
        public Queue<CommandResult<byte[]>> Reads { get; } = new();
        public Func<byte, byte, ushort, ushort, Memory<byte>, CommandResult<int>>? ControlHandler { get; set; }
        public Func<byte, ReadOnlyMemory<byte>, CommandResult<int>>? WriteHandler { get; set; }
        public bool Disposed { get; private set; }

        public ValueTask<CommandResult<int>> ControlTransferAsync(
            byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ControlCalls.Add((requestType, request, value, index, data.ToArray()));
            if (ControlHandler is not null)
                return ValueTask.FromResult(ControlHandler(requestType, request, value, index, data));
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<int>> BulkWriteAsync(
            byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add((endpointOut, data.ToArray()));
            if (WriteHandler is not null)
                return ValueTask.FromResult(WriteHandler(endpointOut, data));
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<byte[]>> BulkReadAsync(
            byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Reads.TryDequeue(out var next))
                return ValueTask.FromResult(next);
            return ValueTask.FromResult(CommandResult<byte[]>.Ok([]));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeHidReportIo : IHidReportIo
    {
        public int PacketSize => 64;
        public List<byte[]> ReportsSent { get; } = [];
        public Queue<CommandResult<byte[]>> ReportsReceived { get; } = new();
        public bool Disposed { get; private set; }

        public ValueTask<CommandResult<byte[]>> ExchangeReportAsync(
            ReadOnlyMemory<byte> outputReport, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportsSent.Add(outputReport.ToArray());
            if (ReportsReceived.TryDequeue(out var next))
                return ValueTask.FromResult(next);
            return ValueTask.FromResult(CommandResult<byte[]>.Ok([outputReport.Span[0], 0x00]));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] WrapFtdiPacket(params byte[] payload) => [0x32, 0x60, .. payload];

    [Fact]
    public async Task FtdiMpsseUsbTransport_InitChunkedWriteAndTdoUnpack()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var transport = new FtdiMpsseUsbTransport(usb, "ft2232", channel: 1);

        var badClk = await transport.InitializeAsync(2, CancellationToken.None);
        Assert.True(badClk.IsFailure);
        Assert.Equal("invalid_clock", badClk.Error!.Code);

        var init = await transport.InitializeAsync(6_000_000, CancellationToken.None, highValue: 0x08, highDirection: 0x0B);
        Assert.True(init.IsSuccess);
        Assert.Equal(3, usb.ControlCalls.Count);
        Assert.Single(usb.Writes);

        // Large payload (> 16 KiB) must be split into multiple BulkWriteAsync chunks
        byte[] bigPayload = new byte[20_000];
        Array.Fill(bigPayload, (byte)0xA5);
        var bigBuilder = new JtagBatchBuilder(TapState.RunTestIdle);
        bigBuilder.ShiftDr(bigPayload.Length * 8, bigPayload, captureTdo: false);
        var bigBatch = bigBuilder.Build();
        usb.Writes.Clear();
        var bigRes = await transport.ExecuteBatchAsync(bigBatch, CancellationToken.None);
        Assert.True(bigRes.IsSuccess);
        Assert.True(usb.Writes.Count >= 2);
        Assert.All(usb.Writes, w => Assert.True(w.Data.Length <= 16 * 1024));

        // 13-bit captured shift exercises full byte (0x1B) + 4 partial bits (0x0A -> MSB-aligned 0xA0) + exit bit (0x80)
        var b = new JtagBatchBuilder(TapState.RunTestIdle);
        var handle = b.ShiftDr(13, [0x00, 0x00], captureTdo: true);
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok(WrapFtdiPacket(0x1B, 0xA0, 0x80)));
        var rxRes = await transport.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(rxRes.IsSuccess);
        var sliced = handle.Slice(rxRes.Value!);
        Assert.Equal(0x1B, sliced[0]);
        Assert.Equal(0x1A, sliced[1]); // bits 8..11 = 0xA, bit 12 = 1 => 0x1A
    }

    [Fact]
    public async Task FtdiMpsseSpiTransport_FramesCsAndStripsStatus()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var spi = new FtdiMpsseSpiTransport(usb);

        var badMode = await spi.TransferAsync(new byte[] { 0x9F }, 3, SpiTransferMode.Quad);
        Assert.True(badMode.IsFailure);
        Assert.Equal("spi_mode_unsupported", badMode.Error!.Code);

        var badLen = await spi.TransferAsync(new byte[] { 0x9F }, -1);
        Assert.True(badLen.IsFailure);

        usb.Reads.Enqueue(CommandResult<byte[]>.Ok(WrapFtdiPacket(0xEF, 0x40, 0x16)));
        var jedec = await spi.TransferAsync(new byte[] { 0x9F }, 3);
        Assert.True(jedec.IsSuccess);
        Assert.Equal(new byte[] { 0xEF, 0x40, 0x16 }, jedec.Value);
        Assert.Single(usb.Writes);
        Assert.Equal(0x80, usb.Writes[0].Data[0]); // CS low
        Assert.Equal(0x00, usb.Writes[0].Data[1]);
        Assert.Equal(0x87, usb.Writes[0].Data[^1]); // Send Immediate
    }

    [Fact]
    public async Task Ch347JtagTransport_ClockResetAndShiftRoundTrip()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var ch = new Ch347JtagTransport(usb);

        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0xD0, 0x01, 0x00, 0x00]));
        var clk = await ch.SetClockHzAsync(7_500_000, CancellationToken.None);
        Assert.True(clk.IsSuccess);
        Assert.Equal(7_500_000u, clk.Value);

        Assert.True((await ch.ResetToIdleAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(TapState.RunTestIdle, ch.CurrentState);

        var b = new JtagBatchBuilder(ch.CurrentState);
        var h = b.ShiftDr(10, [0x5A, 0x01], captureTdo: true);
        // 1 full byte response for CmdShiftWriteRead (3-byte header + 1 byte) + 2 bits for CmdBitOpRead (3-byte header + 2 bytes)
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0xD4, 0x01, 0x00, 0x3C]));
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0xD2, 0x02, 0x00, 0x00, 0x01]));
        var res = await ch.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess);
        var tdo = h.Slice(res.Value!);
        Assert.Equal(0x3C, tdo[0]);
        Assert.Equal(0x02, tdo[1]); // exit bit 9 set

        // Short read (0 bytes) produces ch347_short_read error
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([]));
        var shortErr = await ch.SetClockHzAsync(1_000_000, CancellationToken.None);
        Assert.True(shortErr.IsFailure);
        Assert.Equal("ch347_short_read", shortErr.Error!.Code);
    }

    [Fact]
    public async Task DirtyJtagTransport_ClockResetAndBitReversedShift()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var dj = new DirtyJtagTransport(usb);

        Assert.True((await dj.SetClockHzAsync(4_000_000, CancellationToken.None)).IsSuccess);
        Assert.Equal(0x02, usb.Writes[0].Data[0]);
        Assert.True((await dj.ResetToIdleAsync(CancellationToken.None)).IsSuccess);

        var b = new JtagBatchBuilder(dj.CurrentState);
        var h = b.ShiftDr(9, [0xA5, 0x01], captureTdo: true);
        // Wire TDO for 0x3C (00111100) bit-reversed is 0x3C; exit bit 8 high is 0x08 (SigTdo)
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0x3C]));
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0x08]));
        var res = await dj.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess);
        var tdo = h.Slice(res.Value!);
        Assert.Equal(0x3C, tdo[0]);
        Assert.Equal(0x01, tdo[1]);
    }

    [Fact]
    public async Task CmsisDapJtagTransport_HidAndBulkPaths()
    {
        // HID v1 path
        await using (var hid = new FakeHidReportIo())
        await using (var dap = new CmsisDapJtagTransport(hid))
        {
            Assert.True((await dap.SetClockHzAsync(2_000_000, CancellationToken.None)).IsSuccess);
            Assert.True((await dap.ResetToIdleAsync(CancellationToken.None)).IsSuccess);
            var b = new JtagBatchBuilder(dap.CurrentState);
            var h = b.ShiftDr(8, [0x55], captureTdo: true);
            // State move replies auto-OK; 7-bit main shift returns [0x14, 0x00, 0x2A], exit bit returns [0x14, 0x00, 0x01]
            // RunTestIdle -> SelectDr -> CaptureDr -> ShiftDr = 3 TMS steps + 7-bit shift + 1-bit exit
            for (int i = 0; i < 3; i++)
                hid.ReportsReceived.Enqueue(CommandResult<byte[]>.Ok([0x14, 0x00]));
            hid.ReportsReceived.Enqueue(CommandResult<byte[]>.Ok([0x14, 0x00, 0x2A]));
            hid.ReportsReceived.Enqueue(CommandResult<byte[]>.Ok([0x14, 0x00, 0x01]));
            var res = await dap.ExecuteBatchAsync(b.Build(), CancellationToken.None);
            Assert.True(res.IsSuccess);
            Assert.Equal(0xAA, h.Slice(res.Value!)[0]); // 0x2A | (1 << 7)
        }

        // Bulk v2 path with error status
        await using (var usb = new FakeUsbEndpointIo())
        await using (var dap = new CmsisDapJtagTransport(usb))
        {
            usb.Reads.Enqueue(CommandResult<byte[]>.Ok([0x11, 0xFF]));
            var err = await dap.SetClockHzAsync(1_000_000, CancellationToken.None);
            Assert.True(err.IsFailure);
            Assert.Equal("cmsisdap_command_failed", err.Error!.Code);
        }
    }

    [Fact]
    public async Task UsbBlasterJtagTransport_ByteShiftAndFtdiHeaderStripping()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var bl = new UsbBlasterJtagTransport(usb);

        Assert.Equal(6_000_000u, (await bl.SetClockHzAsync(6_000_000, CancellationToken.None)).Value);
        Assert.True((await bl.ResetToIdleAsync(CancellationToken.None)).IsSuccess);

        var b = new JtagBatchBuilder(bl.CurrentState);
        var h = b.ShiftDr(9, [0x12, 0x00], captureTdo: true);
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok(WrapFtdiPacket(0x7E)));
        usb.Reads.Enqueue(CommandResult<byte[]>.Ok(WrapFtdiPacket(0x01)));
        var res = await bl.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess);
        var tdo = h.Slice(res.Value!);
        Assert.Equal(0x7E, tdo[0]);
        Assert.Equal(0x01, tdo[1]);
    }

    [Fact]
    public async Task UsbDfuTransport_DownloadsPollsAndPreservesOutcomeUnknown()
    {
        await using var usb = new FakeUsbEndpointIo();
        await using var dfu = new UsbDfuTransport(usb, interfaceIndex: 0, blockSize: 4);

        // Status sequence: initial idle (2), after block 0 busy (4) -> dnloadIdle (5), after EOF manifest (7) -> idle (2)
        byte[] states = [2, 4, 5, 7, 2];
        int statusIdx = 0;
        usb.ControlHandler = (reqType, req, val, idx, data) =>
        {
            if (req == 3 && data.Length >= 6) // DFU_GETSTATUS
            {
                data.Span[0] = 0x00; // OK
                data.Span[1] = 1;    // 1 ms poll
                data.Span[4] = statusIdx < states.Length ? states[statusIdx++] : (byte)2;
                return CommandResult<int>.Ok(6);
            }
            return CommandResult<int>.Ok(data.Length);
        };

        var ok = await dfu.DownloadAsync(0, new byte[] { 1, 2, 3, 4 }, null, CancellationToken.None);
        Assert.True(ok.IsSuccess);

        // Failure mid-download must return OutcomeUnknown with RecoveryReport
        usb.ControlHandler = (reqType, req, val, idx, data) =>
        {
            if (req == 3 && data.Length >= 6)
            {
                data.Span[0] = 0x00;
                data.Span[4] = 2; // dfuIDLE
                return CommandResult<int>.Ok(6);
            }
            if (req == 1) // DFU_DNLOAD
                return CommandResult<int>.Fail(CommandError.Execution("usb_stall", "Endpoint stalled."));
            return CommandResult<int>.Ok(data.Length);
        };

        var failed = await dfu.DownloadAsync(0, new byte[] { 1, 2, 3, 4 }, null, CancellationToken.None);
        Assert.True(failed.IsFailure);
        Assert.True(failed.Error!.OutcomeUnknown);
        Assert.NotNull(failed.Error.Recovery);
    }

    [Fact]
    public async Task XilinxBscanSpiTransport_FramesPreambleAndReversesRx()
    {
        var capturedBatches = new List<JtagBatch>();
        var fakeJtag = new RecordingJtag(capturedBatches, rxResponseFactory: batch =>
        {
            byte[] outBuf = new byte[batch.ExpectedTdoBufferLength];
            // Place bit-reversed [0xEF, 0x40, 0x16] at bytes [5..8] (after 4-byte header + 1-byte TX 0x9F)
            byte[] jedecWire = [0xEF, 0x40, 0x16];
            BitstreamSimd.ReverseBits(jedecWire, outBuf.AsSpan(5, 3));
            return outBuf;
        });

        await using var bscan = new XilinxBscanSpiTransport(fakeJtag);
        var bad = await bscan.TransferAsync(ReadOnlyMemory<byte>.Empty, 3);
        Assert.True(bad.IsFailure);
        Assert.Equal("xilinx_bscan_spi_frame", bad.Error!.Code);

        var ok = await bscan.TransferAsync(new byte[] { 0x9F }, 3);
        Assert.True(ok.IsSuccess);
        Assert.Equal(new byte[] { 0xEF, 0x40, 0x16 }, ok.Value);

        // Verify header is bit-reversed 0x59A6 + bit length (4*8 = 32 = 0x0020)
        var shiftOp = capturedBatches[0].Ops.Last(o => o.Kind == JtagOpKind.ShiftBits);
        byte[] drWire = capturedBatches[0].TdiAndTmsBuffer.Span.Slice(shiftOp.TdiOffset, 5).ToArray();
        BitstreamSimd.ReverseBitsInPlace(drWire);
        Assert.Equal(0x59A6, BinaryPrimitives.ReadUInt16BigEndian(drWire.AsSpan(0, 2)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16BigEndian(drWire.AsSpan(2, 2)));
        Assert.Equal(0x9F, drWire[4]);
    }

    [Fact]
    public async Task Ecp5Device_ReadsStatusLoadsSramAndReportsOutcomeUnknownOnFault()
    {
        var part = new PartDescriptor("lfe5u-25", "ECP5-25F", "lattice-ecp5", 0x41111043, 0xFFFFFFFF, 8,
            DeviceCapabilities.SramLoad | DeviceCapabilities.ReadRegister | DeviceCapabilities.Reset, null, QualificationLevel.Experimental);

        int batchIdx = 0;
        var fakeJtag = new RecordingJtag([], rxResponseFactory: batch =>
        {
            byte[] outBuf = new byte[batch.ExpectedTdoBufferLength];
            if (outBuf.Length >= 8)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(0, 4), 0x41111043u);
                // batch 0: initial ReadStatus, batch 1: pre-load ReadStatus, batch 2+: post-load ReadStatus (DONE=1)
                uint status = batchIdx++ >= 2 ? 0x0000_0100u : 0x0000_0000u;
                BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(4, 4), status);
            }
            return outBuf;
        });

        var dev = new Ecp5Device(part, fakeJtag);
        var st = await dev.ReadStatusAsync(CancellationToken.None);
        Assert.True(st.IsSuccess);
        Assert.Equal(0x41111043u, st.Value!.IdCode);

        var loaded = await dev.LoadSramAsync(new byte[] { 0xFF, 0x00, 0xAA, 0x55 }, isMsbFirst: true, null, CancellationToken.None);
        Assert.True(loaded.IsSuccess, loaded.Error?.Message);
        Assert.True(loaded.Value!.Verified);
        Assert.Equal(4, loaded.Value.BytesTransferred);

        Assert.True((await dev.ResetAsync(CancellationToken.None)).IsSuccess);

        // Fault during bitstream burst must report OutcomeUnknown
        int callCount = 0;
        var faultingJtag = new RecordingJtag([], _ => [], failWhen: () => ++callCount == 3);
        faultingJtag.DefaultIdCode = 0x41111043u;
        var failDev = new Ecp5Device(part, faultingJtag);
        var failRes = await failDev.LoadSramAsync(new byte[] { 1, 2, 3, 4 }, true, null, CancellationToken.None);
        Assert.True(failRes.IsFailure);
        Assert.True(failRes.Error!.OutcomeUnknown);
        Assert.NotNull(failRes.Error.Recovery);
    }

    private sealed class RecordingJtag(
        List<JtagBatch> batches,
        Func<JtagBatch, byte[]> rxResponseFactory,
        Func<bool>? failWhen = null) : IBatchedJtagTransport
    {
        public uint DefaultIdCode { get; set; }
        public AdapterCapabilities Capabilities { get; } = new("rec", "sim", true, false, false, true, 1000, 10_000_000, QualificationLevel.Simulated);
        public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));

        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
        {
            CurrentState = TapState.RunTestIdle;
            return ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
        }

        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
        {
            batches.Add(batch);
            if (failWhen?.Invoke() == true)
                return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(CommandError.Execution("sim_fault", "Injected batch fault.")));
            byte[] tdo = rxResponseFactory(batch);
            if (DefaultIdCode != 0 && tdo.Length == 0 && batch.ExpectedTdoBufferLength >= 4)
            {
                tdo = new byte[batch.ExpectedTdoBufferLength];
                BinaryPrimitives.WriteUInt32LittleEndian(tdo.AsSpan(0, 4), DefaultIdCode);
            }
            CurrentState = TapState.RunTestIdle;
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdo)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
