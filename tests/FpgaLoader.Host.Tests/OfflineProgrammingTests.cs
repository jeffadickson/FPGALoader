using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using FpgaLoader.Devices;
using FpgaLoader.Cli;
using System.Text.Json;

namespace FpgaLoader.Host.Tests;

/// <summary>FPL-010 through FPL-013. No test requests a physical session.</summary>
[Collection("GlobalLogForge")]
public sealed class OfflineProgrammingTests
{
    private readonly ProgrammerService service = new(simulatedFactory: _ =>
        throw new InvalidOperationException("Preview opened a session."));

    [Theory]
    [InlineData("tangnano20k")]
    [InlineData("tangprimer20k")]
    public async Task QualificationRequiresExplicitMode(string board)
    {
        var conn = new AdapterConnectionOptions(BoardId: board);
        var plan = new PlanCompileRequest("flash.write", conn);
        var registry = service.Registry;
        Task<CommandResult<ProgrammingPlan>> Compile(AdapterConnectionOptions options) =>
            registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>("plan.compile", plan with { Connection = options }, default);
        Assert.Equal("spi_bridge_unavailable", (await Compile(conn)).Error?.Code);
        Assert.Equal("invalid_clock", (await Compile(conn with { FrequencyHz = 2 })).Error?.Code);
        var sim = await Compile(conn with { Simulate = true });
        Assert.Equal(QualificationLevel.Simulated, sim.Value!.Qualification);
        var native = await Compile(conn with { GowinMode011 = true });
        Assert.True(native.IsSuccess, native.Error?.Message);
        Assert.Equal(QualificationLevel.Experimental, native.Value!.Qualification);
        Assert.Equal("gowin/flash.write/ftdi-mpsse-gw2a-011", native.Value.Profile);
        Assert.Equal("spi_bridge_unavailable", (await Compile(conn with { CableId = "ch347", GowinMode011 = true })).Error?.Code);
    }

    [Fact]
    public async Task PreviewsNeverClaimExecution()
    {
        var conn = new AdapterConnectionOptions(BoardId: "tangnano20k", Simulate: true);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            var flash = await service.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
                "flash.write", new(conn, path, "bin", Verify: true, DryRun: true), default);
            Assert.True(flash.IsSuccess, flash.Error?.Message);
            Assert.True(flash.Value!.DryRun);
            Assert.True(flash.Value.VerificationRequested);
            Assert.False(flash.Value.Verified);
            Assert.Null(flash.Value.Geometry);
            Assert.Equal(3, flash.Value.PlannedBytes);
            Assert.Equal(0, flash.Value.BytesWritten);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(0, await ModernCli.RunAsync(
                ["flash", "write", path, "--file-type", "bin", "--simulate", "--verify", "--dry-run", "--json"],
                service, stdout, stderr));
            using var json = JsonDocument.Parse(stdout.ToString());
            var value = json.RootElement.GetProperty("value");
            Assert.True(value.GetProperty("dryRun").GetBoolean());
            Assert.False(value.GetProperty("verified").GetBoolean());
            Assert.Equal(0, value.GetProperty("bytesWritten").GetInt64());
            Assert.Equal(3, value.GetProperty("plannedBytes").GetInt64());
            var sram = await service.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
                "sram.load", new(conn, path, "bin", DryRun: true), default);
            Assert.True(sram.Value!.DryRun);
            Assert.Equal(3, sram.Value.PlannedBytes);
            Assert.Equal(0, sram.Value.BytesTransferred);
            Assert.Null(sram.Value.StatusRegister);
            Assert.Null(sram.Value.IdCode);
            var overflow = await service.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
                "plan.compile", new("flash.write", conn, path, "bin", long.MaxValue - 1), default);
            Assert.Equal("offset_overflow", overflow.Error?.Code);
            await File.WriteAllTextAsync(path, "STATE RESET;\n");
            var svf = await service.Registry.ExecuteAsync<SvfRunRequest, SvfRunReceipt>(
                "svf.run", new(conn, path, DryRun: true), default);
            Assert.True(svf.IsSuccess, svf.Error?.Message);
            Assert.True(svf.Value!.DryRun);
            Assert.Equal(0, svf.Value.OperationsExecuted);
            Assert.True(svf.Value.PlannedOperations > 0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExhaustiveDfuFlagParity()
    {
        var conn = new AdapterConnectionOptions(Simulate: true, UseDfu: true);
        for (int bits = 0; bits < 16; ++bits)
        {
            var req = new FlashWriteRequest(conn, "unread.bin", Offset: bits & 1,
                Verify: (bits & 2) != 0, BulkErase: (bits & 4) != 0, UnprotectFirst: (bits & 8) != 0, DryRun: true);
            var plan = await service.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
                "plan.compile", new("flash.write", conn, FlashOffset: req.Offset, Verify: req.Verify,
                    BulkErase: req.BulkErase, UnprotectFirst: req.UnprotectFirst), default);
            Assert.Equal(bits == 0 ? "dfu_simulation_unsupported" : "dfu_flag_unsupported", plan.Error?.Code);
            foreach (bool preview in new[] { true, false })
            {
                var write = await service.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
                    "flash.write", req with { DryRun = preview }, default);
                Assert.Equal(plan.Error?.Code, write.Error?.Code);
            }
        }
    }

    [Fact]
    public async Task ForwardingMatchesTn653AndRejectsMalformedFrames()
    {
        var tap = new RecordingTap();
        await using var spi = new Gw2aSpiTransport(tap);
        Assert.Equal("gw2a-011", spi.Capabilities.TransportKind);
        Assert.False(spi.Capabilities.SupportsDirectSpi);
        Assert.False(spi.Capabilities.SupportsJtag);
        Assert.Equal(QualificationLevel.Experimental, spi.Capabilities.Qualification);
        Assert.Equal(1_000_000u, (await spi.SetClockHzAsync(1_000_000, default)).Value);
        Assert.True((await spi.TransferAsync(new byte[] { 6 }, 0)).IsSuccess);
        var batch = tap.Last!;
        Assert.Equal(0, batch.ExpectedTdoBufferLength);
        var shift = Assert.Single(batch.Ops, op => op.Kind == JtagOpKind.ShiftBits);
        Assert.Equal(8, shift.BitCount);
        Assert.Equal(0x60, batch.TdiAndTmsBuffer.Span[shift.TdiOffset]);
        Assert.Equal(TapState.PauseDr, batch.Ops[0].TargetState);
        Assert.Equal(TapState.RunTestIdle, batch.Ops[^1].TargetState);
        tap.Response = [0, 0xF7, 2, 0x18];
        var read = await spi.TransferAsync(new byte[] { 0x9F }, 3);
        Assert.Equal(new byte[] { 0xEF, 0x40, 0x18 }, read.Value);
        var malformed = await spi.TransferAsync(new byte[] { 5 }, 1);
        Assert.Equal("gw2a_spi_short_read", malformed.Error?.Code);
        Assert.NotEmpty(malformed.Error!.Message);
        Assert.True((await spi.TransferAsync(new byte[1 << 20], 0)).IsSuccess);
        batch = tap.Last!;
        var empty = await spi.TransferAsync(default, 1);
        Assert.Equal("gw2a_spi_frame", empty.Error?.Code);
        Assert.NotEmpty(empty.Error!.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            spi.TransferAsync(new byte[] { 6 }, 0, cancellationToken: new CancellationToken(true)).AsTask());
        Assert.True((await spi.TransferAsync(new byte[] { 5 }, int.MaxValue)).IsFailure);
        Assert.True((await spi.TransferAsync(new byte[] { 5 }, -1)).IsFailure);
        Assert.True((await spi.TransferAsync(new byte[] { 5 }, 1, SpiTransferMode.Quad)).IsFailure);
        Assert.Same(batch, tap.Last);
        tap.Fault = CommandError.Execution("disconnected", "Lost adapter");
        int before = tap.Calls;
        Assert.Same(tap.Fault, (await spi.TransferAsync(new byte[] { 6 }, 0)).Error);
        Assert.Equal(before + 1, tap.Calls);
    }

    [Fact]
    public async Task RandomFramesMatchIndependentBitOrderOracle()
    {
        var random = new Random(653011);
        var tap = new RecordingTap();
        await using var spi = new Gw2aSpiTransport(tap);
        for (int sample = 0; sample < 256; ++sample)
        {
            var data = new byte[random.Next(1, 513)];
            random.NextBytes(data);
            Assert.True((await spi.TransferAsync(data, 0)).IsSuccess);
            var batch = tap.Last!;
            var shift = Assert.Single(batch.Ops, op => op.Kind == JtagOpKind.ShiftBits);
            for (int bit = 0; bit < 8 * data.Length; bit++)
            {
                int expected = (data[bit / 8] >> (7 - bit % 8)) & 1;
                int actual = (batch.TdiAndTmsBuffer.Span[shift.TdiOffset + bit / 8] >> (bit % 8)) & 1;
                Assert.Equal(expected, actual);
            }
        }
    }

    private sealed class RecordingTap : IBatchedJtagTransport
    {
        internal JtagBatch? Last { get; private set; }
        internal byte[] Response { get; set; } = [];
        internal CommandError? Fault { get; set; }
        internal int Calls { get; private set; }
        public AdapterCapabilities Capabilities => new("fake", "test", true, true, false, true, 1, 1000000, QualificationLevel.Simulated);
        public TapState CurrentState => TapState.RunTestIdle;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            Last = batch;
            ++Calls;
            if (Fault is not null) return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(Fault));
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new(Response)));
        }
    }
}
