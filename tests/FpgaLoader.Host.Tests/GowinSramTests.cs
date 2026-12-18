using FpgaLoader.Catalog;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Transports.Usb;
using FpgaLoader.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Transports.Simulated;
using System.Text;

namespace FpgaLoader.Host.Tests;

/// <summary>FPL-024. Start with DONE already high, as observed on the live Primer.</summary>
public sealed class GowinSramTests
{
    private static GowinDevice Device(IBatchedJtagTransport transport) =>
        new(HardwareCatalog.Default.FindPart("gw2a-18c")!, transport);

    // Observe the actual driver batches independently of the model's acceptance rules.
    private sealed class Recorder : IBatchedJtagTransport
    {
        public readonly SimulatedJtagTransport Model = SimulatedJtagTransport.CreateGowinDock();
        public readonly List<JtagBatch> Batches = [];
        public Action<int>? After;
        public AdapterCapabilities Capabilities => Model.Capabilities;
        public TapState CurrentState => Model.CurrentState;
        public ValueTask DisposeAsync() => Model.DisposeAsync();
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint hz, CancellationToken ct) => Model.SetClockHzAsync(hz, ct);
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct) => Model.ResetToIdleAsync(ct);
        public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            Batches.Add(batch);
            var result = await Model.ExecuteBatchAsync(batch, ct);
            After?.Invoke(Batches.Count);
            return result;
        }
    }

    [Fact]
    public async Task InstructionOrderAndWireOrderAreExplicit()
    {
        await using var recorder = new Recorder();
        var input = new byte[] { 0x96, 0x55, 0xAA, 0xFE, 0x81, 0x33 };
        var result = await Device(recorder).LoadSramAsync(input, false, null, default, 0);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(input, recorder.Model.Taps[0].LastSramPayload);
        var instructions = new List<byte>();
        foreach (var batch in recorder.Batches)
        {
            var ops = batch.Ops.Where(op => op.Kind != JtagOpKind.StateMove).ToArray();
            for (int i = 0; i < ops.Length; i++)
            {
                if (ops[i].TargetState != TapState.ShiftIr) continue;
                instructions.Add(batch.TdiAndTmsBuffer.Span[ops[i].TdiOffset]);
                Assert.Equal(JtagOpKind.IdleClocks, ops[i + 1].Kind);
                Assert.True(ops[i + 1].BitCount >= 3);
            }
        }
        Assert.Equal(new byte[] { 0x11, 0x41, 0x15, 0x05, 0x02, 0x41, 0x3A, 0x02, 0x41,
            0x15, 0x17, 0x3A, 0x02, 0x11, 0x41, 0x13 }, instructions);
        Assert.Contains(recorder.Batches[1].Ops, op => op.Kind == JtagOpKind.IdleClocks && op.BitCount >= 1024);
        Assert.Contains(recorder.Batches[3].Ops, op => op.Kind == JtagOpKind.IdleClocks && op.BitCount >= 128);
    }

    [Fact]
    public async Task CancellationDuringEraseNeverDispatchesPayload()
    {
        using var stop = new CancellationTokenSource();
        await using var recorder = new Recorder { After = n => { if (n == 2) stop.Cancel(); } };
        var result = await Device(recorder).LoadSramAsync(new byte[] { 0x55 }, null, stop.Token);
        Assert.True(result.Error?.OutcomeUnknown);
        Assert.Contains("Cancelled", result.Error!.Message);
        Assert.Equal(2, recorder.Batches.Count);
    }

    [Fact]
    public async Task PreflightFailureIsKnownAndReadOnly()
    {
        await using var recorder = new Recorder();
        recorder.Model.FailOnBatchNumber = 1;
        var result = await Device(recorder).LoadSramAsync(new byte[] { 0x55 }, null, default);
        Assert.False(result.Error?.OutcomeUnknown);
        Assert.Single(recorder.Batches);
    }

    [Theory]
    [InlineData(0x6020, true, false)]
    [InlineData(0x21, false, true)]
    public async Task StatusFlagsAreIndependent(uint bits, bool done, bool crc)
    {
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        transport.Taps[0].StatusRegister = bits;
        var result = await Device(transport).ReadStatusAsync(default);
        Assert.Equal(done, result.Value!.ConfiguredDone);
        Assert.Equal(crc, result.Value.CrcError);
        Assert.Contains("STATUS", result.Value.Summary);
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0x6021)]
    [InlineData(0x6022)]
    [InlineData(0x6024)]
    [InlineData(0x6028)]
    public async Task MissingDoneOrConfigurationErrorRejectsMatchingMarker(uint status)
    {
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        transport.Taps[0].StatusAfterSramShift = status;
        var result = await Device(transport).LoadSramAsync(new byte[] { 0x55 }, true, null, default, 0);
        Assert.Equal("gowin_sram_verify_failed", result.Error?.Code);
        Assert.True(result.Error!.OutcomeUnknown);
    }

    [Fact]
    public void FuzzUserCodeField()
    {
        var random = new Random(20261218);
        for (int i = 0; i < 512; i++)
        {
            uint code = (uint)random.NextInt64(1L << 32);
            string field = $"//UserCode: 0x{code:X8}";
            var valid = GowinFsParser.Parse(Encoding.ASCII.GetBytes(field + "\n11111111\n"));
            Assert.Equal(code, valid.Value!.GowinUserCode);
            var corrupt = field.Insert(random.Next(field.Length - 8, field.Length), "!");
            Assert.True(GowinFsParser.Parse(Encoding.ASCII.GetBytes(corrupt + "\n11111111\n")).IsFailure);
        }
    }

    private sealed class Sink(bool truncate) : IUsbEndpointIo
    {
        public readonly List<byte> Bytes = [];
        public int Calls;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<int>> ControlTransferAsync(byte type, byte request, ushort value,
            ushort index, Memory<byte> data, int timeout, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<CommandResult<byte[]>> BulkReadAsync(byte endpoint, int length, int timeout,
            CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<CommandResult<int>> BulkWriteAsync(byte endpoint, ReadOnlyMemory<byte> data,
            int timeout, CancellationToken ct)
        {
            Assert.InRange(data.Length, 1, 16384);
            Bytes.AddRange(data.Span);
            Calls++;
            return new(CommandResult<int>.Ok(data.Length - (truncate && Calls == 2 ? 1 : 0)));
        }
    }

    // A logical DR scan may span USB writes and byte commands. Decode AN_108
    // independently, including the seven tail bits and the single TMS exit bit.
    [Theory]
    [InlineData(513)]
    [InlineData(514)]
    [InlineData(65537)]
    [InlineData(907418)]
    [InlineData(907418, true)]
    public async Task LongScanRetainsEveryBit(int length, bool truncate = false)
    {
        var data = new byte[length];
        new Random(20261218).NextBytes(data);
        var sink = new Sink(truncate);
        await using var transport = new FtdiMpsseUsbTransport(sink);
        var batch = new JtagBatch([new(JtagOpKind.ShiftBits, TapState.ShiftDr, length * 8, 0, 0, false, true)], data, 0);
        var result = await transport.ExecuteBatchAsync(batch, default);
        if (truncate)
        {
            Assert.Equal("mpsse_short_write", result.Error?.Code);
            Assert.Equal(2, sink.Calls);
            return;
        }
        Assert.True(result.IsSuccess);
        byte[] wire = sink.Bytes.ToArray();
        int i = 0, pos = 0;
        while (pos < length - 1)
        {
            Assert.Equal(0x19, wire[i++]);
            int count = 1 + wire[i++] + 256 * wire[i++];
            Assert.InRange(count, 1, 512);
            Assert.True(wire.AsSpan(i, count).SequenceEqual(data.AsSpan(pos, count)));
            pos += count;
            i += count;
        }
        Assert.Equal(length - 1, pos);
        Assert.Equal(new byte[] { 0x1B, 6, data[^1], 0x4B, 0, (byte)(1 | (data[^1] & 128)) }, wire[i..]);
    }

    [Fact]
    public async Task StaleDoneBlocksStreamEvenWhenUserCodeMatches()
    {
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        var tap = transport.Taps[0];
        tap.IgnoreSramErase = true;
        tap.UserCode = 0xB1C9;
        var result = await Device(transport).LoadSramAsync(new byte[] { 0x96 }, true, null, default, tap.UserCode);
        Assert.Equal("gowin_sram_erase_failed", result.Error?.Code);
        Assert.True(result.Error!.OutcomeUnknown);
        Assert.NotNull(result.Error.Recovery);
        Assert.Empty(tap.LastSramPayload);
    }

    [Theory]
    [InlineData(0xB1C9, true)]
    [InlineData(0xB1C8, false)]
    [InlineData(0x8000B1C9u, false)]
    public async Task MarkerMustMatchAllBits(uint marker, bool matches)
    {
        var parsed = GowinFsParser.Parse("//UserCode: 0x0000B1C9\n10010110\n"u8);
        Assert.Equal(0xB1C9u, parsed.Value!.GowinUserCode);
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        transport.Taps[0].UserCode = marker;
        var result = await Device(transport).LoadSramAsync(new byte[] { 0x96 }, true, null, default, parsed.Value.GowinUserCode);
        Assert.Equal(matches, result.IsSuccess);
        if (matches)
        {
            Assert.True(result.Value!.Verified);
            Assert.Equal(marker, result.Value.ObservedUserCode);
        }
        else Assert.Equal("gowin_sram_verify_failed", result.Error?.Code);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task FailuresAfterDispatchAreUnknown(int batch)
    {
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        transport.FailOnBatchNumber = batch;
        var result = await Device(transport).LoadSramAsync(new byte[] { 0x80 }, true, null, default, 1);
        Assert.True(result.Error?.OutcomeUnknown);
        Assert.Equal("sram.load", result.Error!.Recovery?.Operation);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Recovery!.Guidance));
        Assert.Contains("failed", result.Error.Message);
        if (batch <= 4) Assert.Empty(transport.Taps[0].LastSramPayload);
        else Assert.Equal(new byte[] { 1 }, transport.Taps[0].LastSramPayload);
    }

    [Theory]
    [InlineData("0x123456789")]
    [InlineData("xyz")]
    [InlineData("0x")]
    [InlineData("0x01\n//UserCode: 0x02")]
    public void MalformedUserCodeStopsBeforeAcquisition(string code)
    {
        var image = GowinFsParser.Parse(Encoding.ASCII.GetBytes($"//UserCode: {code}\n10000001\n"));
        Assert.Equal("invalid_gowin_usercode", image.Error?.Code);
    }

    [Fact]
    public async Task StatusAloneCannotVerifyImage()
    {
        await using var transport = SimulatedJtagTransport.CreateGowinDock();
        var result = await Device(transport).LoadSramAsync(new byte[] { 0x96, 0x80 }, null, default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.False(result.Value!.Verified);
        Assert.Equal(new byte[] { 0x69, 0x01 }, transport.Taps[0].LastSramPayload);
    }
}
