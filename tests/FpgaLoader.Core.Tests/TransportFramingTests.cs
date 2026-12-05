using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class TransportFramingTests
{
    private sealed class MockUsbIo : IUsbEndpointIo
    {
        public List<byte[]> BulkWrites { get; } = [];
        public Queue<byte[]> BulkReads { get; } = new();
        public List<(byte Request, ushort Value, ushort Index, int Len)> ControlCalls { get; } = [];
        public byte DfuState { get; set; } = 2; // dfuIDLE
        public byte DfuStatusCode { get; set; }
        public Queue<byte[]>? DfuStatusScript { get; set; }

        public ValueTask<CommandResult<int>> ControlTransferAsync(
            byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            ControlCalls.Add((request, value, index, data.Length));
            if (request == 1) // DFU_DNLOAD
            {
                DfuState = data.Length > 0 ? (byte)5 : (byte)6; // dfuDNLOAD-IDLE vs dfuMANIFEST-SYNC
            }
            else if (request == 4) // DFU_CLRSTATUS
            {
                DfuStatusCode = 0;
                DfuState = 2; // dfuIDLE
            }
            else if (request == 3 && data.Length >= 6) // DFU_GETSTATUS
            {
                if (DfuStatusScript is { Count: > 0 })
                {
                    byte[] next = DfuStatusScript.Dequeue();
                    next.AsSpan(0, Math.Min(next.Length, data.Length)).CopyTo(data.Span);
                    return ValueTask.FromResult(CommandResult<int>.Ok(Math.Min(next.Length, data.Length)));
                }
                data.Span.Clear();
                data.Span[0] = DfuStatusCode;
                data.Span[1] = 1; // 1 ms poll timeout
                data.Span[4] = DfuState;
                if (DfuState == 6) DfuState = 2; // transition dfuMANIFEST-SYNC -> dfuIDLE
            }
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<int>> BulkWriteAsync(
            byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            BulkWrites.Add(data.ToArray());
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<byte[]>> BulkReadAsync(
            byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandResult<byte[]>.Ok(BulkReads.Count > 0 ? BulkReads.Dequeue() : Array.Empty<byte>()));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void FtdiMpsseDivisor_NeverExceedsRequestedClockCeiling_Across1000Trials()
    {
        var rng = new Random(18418);
        for (int i = 0; i < 1000; i++)
        {
            uint req = (uint)rng.Next(1_000, 30_000_001);
            var (div, actual) = FtdiMpsseCodec.ComputeDivisor(req, divideBy5: false);
            Assert.True(actual <= req, $"Requested {req} Hz, got {actual} Hz (div {div}).");
            Assert.True(actual > 0);
        }
    }

    [Fact]
    public async Task FtdiMpsseUsbTransport_FramesAndUnpacksPartialAndFullBytes()
    {
        await using var usb = new MockUsbIo();
        await using var mpsse = new FtdiMpsseUsbTransport(usb);
        Assert.True((await mpsse.InitializeAsync(6_000_000, CancellationToken.None)).IsSuccess);

        // Shift 10 bits with capture + Exit1: 8-bit byte + 1 bit + 1 TMS exit bit
        var builder = new JtagBatchBuilder(TapState.RunTestIdle);
        var handle = builder.ShiftIr(10, [0x15, 0x02], captureTdo: true);

        // FTDI returns 2-byte modem status [0x32, 0x60] + 1 byte (0xAA) + 1 partial bit at bit7 (0x80) + 1 TMS bit at bit7 (0x00)
        usb.BulkReads.Enqueue([0x32, 0x60, 0xAA, 0x80, 0x00]);
        var res = await mpsse.ExecuteBatchAsync(builder.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess);
        Assert.Equal(0x1AAUL, handle.ReadUInt64(res.Value!));
    }

    [Fact]
    public async Task Ch347CmsisDirtyJtagAndDfu_ProduceValidProtocolFrames()
    {
        var chClock = Ch347JtagTransport.BuildClockFrame(15_000_000, out uint actualCh);
        Assert.Equal(15_000_000u, actualCh);
        Assert.Equal(0xD0, chClock[0]);

        var dapSeq = CmsisDapJtagTransport.BuildJtagSequenceFrame(8, tmsHigh: false, captureTdo: true, [0x55]);
        Assert.Equal(0x14, dapSeq[0]);
        Assert.Equal(0x88, dapSeq[2]); // 8 cycles | captureTdo(0x80)

        var dirtyFreq = DirtyJtagTransport.BuildSetFreqPacket(6_000_000);
        Assert.Equal([0x02, 0x17, 0x70], dirtyFreq); // 6000 kHz = 0x1770

        await using var usb = new MockUsbIo();
        await using var dfu = new UsbDfuTransport(usb, blockSize: 4);
        var dl = await dfu.DownloadAsync(altSetting: 1, new byte[] { 1, 2, 3, 4, 5 }, null, CancellationToken.None);
        Assert.True(dl.IsSuccess);
        Assert.Contains(usb.ControlCalls, c => c.Request == 0x0B && c.Value == 1); // SET_INTERFACE
        Assert.Contains(usb.ControlCalls, c => c.Request == 1 && c.Len == 0);    // Zero-len DNLOAD EOF
    }

    [Fact]
    public async Task XvcServerAndClient_LoopbackDiscoversSimulatedTapIdCode()
    {
        await using var sim = SimulatedJtagTransport.CreateGowinDock();
        await using var server = new XvcServerHost(sim);
        server.Start();

        var clientRes = await XvcClientTransport.ConnectAsync("127.0.0.1", server.Port, CancellationToken.None);
        Assert.True(clientRes.IsSuccess);
        await using var client = clientRes.Value!;

        var clk = await client.SetClockHzAsync(10_000_000, CancellationToken.None);
        Assert.True(clk.IsSuccess);

        var chain = await JtagChainController.DiscoverChainAsync(client, CancellationToken.None);
        Assert.True(chain.IsSuccess);
        Assert.Single(chain.Value!);
        Assert.Equal(0x0000081Bu, chain.Value![0].IdCode);
    }
}
