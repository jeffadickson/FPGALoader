using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Tui;
using FpgaLoader.Transports.Usb;
using System.Threading.Tasks.Sources;

namespace FpgaLoader.Host.Tests;

/// <summary>FPL-015/025. Descriptor selection, preflight and actual USB clock commands.</summary>
public sealed class JtagClockTests
{
    private sealed class Endpoint(bool managed, bool shortWrite = false, int fault = 0) : IUsbEndpointIo
    {
        public bool AdapterManagedJtagClock => managed;
        public int Controls;
        public byte Output;
        public byte Input;
        public readonly List<ValueTaskSourceOnCompletedFlags> Scheduling = [];
        public GowinSramTests.HostContext? Dispatcher;
        private ValueTask<CommandResult<int>> Complete(int count)
        {
            var result = CommandResult<int>.Ok(count);
            if (Dispatcher is null) return new(result);
            SynchronizationContext.SetSynchronizationContext(Dispatcher);
            return new(new GowinSramTests.DeferredResult<CommandResult<int>>(result, Scheduling), 0);
        }
        public readonly List<byte[]> Writes = [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<int>> ControlTransferAsync(byte type, byte request, ushort value,
            ushort index, Memory<byte> data, int timeout, CancellationToken ct)
        {
            Controls++;
            if (Controls == fault) return new(CommandResult<int>.Fail(CommandError.Execution("control", "injected")));
            return Complete(data.Length);
        }
        public ValueTask<CommandResult<int>> BulkWriteAsync(byte endpoint, ReadOnlyMemory<byte> data,
            int timeout, CancellationToken ct)
        {
            Output = endpoint;
            Writes.Add(data.ToArray());
            if (fault == 4) return new(CommandResult<int>.Fail(CommandError.Execution("bulk", "injected")));
            return Complete(data.Length - (shortWrite ? 1 : 0));
        }
        public ValueTask<CommandResult<byte[]>> BulkReadAsync(byte endpoint, int length, int timeout,
            CancellationToken ct)
        {
            Input = endpoint;
            return new(CommandResult<byte[]>.Fail(CommandError.Execution("read", "injected")));
        }
    }

    [Theory]
    [InlineData(null, 0x85)]
    [InlineData(0x89, 0x89)]
    public async Task ReadFailureUsesSelectedChannelAfterClockSetup(int? address, int expected)
    {
        var io = new Endpoint(false);
        await using var adapter = new FtdiMpsseUsbTransport(io, channel: 3, epIn: (byte?)address);
        Assert.True((await adapter.InitializeAsync(1_000_000, default)).IsSuccess);
        var batch = new JtagBatch([new(JtagOpKind.ShiftBits, TapState.ShiftDr, 8, 0, 0, true, false)], new byte[1], 1);
        var result = await adapter.ExecuteBatchAsync(batch, default);
        Assert.Equal("read", result.Error?.Code);
        Assert.Equal(expected, io.Input);
    }

    [Fact]
    public async Task ClockSetupHonorsChannelAndNeedsNoDispatcher()
    {
        var io = new Endpoint(false) { Dispatcher = new() };
        await using var adapter = new FtdiMpsseUsbTransport(io, channel: 3);
        var caps = adapter.Capabilities;
        Assert.Equal("usb-mpsse", caps.TransportKind);
        Assert.True(caps.SupportsJtag && caps.SupportsDirectSpi && caps.SupportsBatchedScans);
        Assert.False(caps.SupportsDfu);
        Assert.True((await adapter.InitializeAsync(100_000, default, highValue: 1)).IsSuccess);
        Assert.Equal(6, io.Output);
        Assert.Equal(new byte[] { 0x8A, 0x97, 0x8D, 0x85, 0x86, 43, 1, 0x80, 8, 11 }, Assert.Single(io.Writes));
        Assert.True((await adapter.SetClockHzAsync(100_000, default)).IsSuccess);
        Assert.Equal(5, io.Scheduling.Count);
        Assert.Equal(0, io.Dispatcher.Posts);
        var other = new Endpoint(false);
        await using var custom = new FtdiMpsseUsbTransport(other, epOut: 9);
        Assert.True((await custom.InitializeAsync(1_000_000, default)).IsSuccess);
        Assert.Equal(9, other.Output);
    }

    [Fact]
    public void LegacyClockUsesTheDividedSource()
    {
        Assert.Equal(92u, FtdiMpsseCodec.MinimumClockHz(true));
        Assert.Equal(((ushort)5, 1_000_000u), FtdiMpsseCodec.ComputeDivisor(1_000_000, true));
        Assert.Equal(0x8B, FtdiMpsseCodec.BuildInitSequence(5, true)[0]);
    }

    [Fact]
    public void SharedVidPidDoesNotSelectPolicyAlone()
    {
        Assert.False(UsbDiscovery.IsSipeedDebugger(0x403, 0x6010, "FTDI", "Dual RS232-HS", "123"));
        Assert.False(UsbDiscovery.IsSipeedDebugger(0x403, 0x6010, "SIPEED", "Other", null));
        Assert.False(UsbDiscovery.IsSipeedDebugger(0x403, 0x6011, "SIPEED", "JTAG Debugger", "FactoryAIOT Pro"));
        Assert.True(UsbDiscovery.IsSipeedDebugger(0x403, 0x6010, "Sipeed", "JTAG Debugger", null));
        Assert.True(UsbDiscovery.IsSipeedDebugger(0x403, 0x6010, null, null, "FactoryAIOT Pro"));
    }

    [Fact]
    public async Task ExplicitCeilingFailsBeforeAnyUsbTransfer()
    {
        var io = new Endpoint(true);
        await using var adapter = new FtdiMpsseUsbTransport(io);
        Assert.Equal("jtag_clock_uncontrolled", (await adapter.InitializeAsync(1_000_000, default)).Error?.Code);
        Assert.Contains("--freq", (await adapter.InitializeAsync(1_000_000, default)).Error!.Message);
        Assert.Equal(0, io.Controls);
        Assert.Empty(io.Writes);
        Assert.True((await adapter.InitializeAsync(null, default)).IsSuccess);
        Assert.Equal(3, io.Controls);
        foreach (uint hz in new uint[] { 0, 458, 100_000, 6_000_000, uint.MaxValue })
            Assert.Equal("jtag_clock_uncontrolled", (await adapter.SetClockHzAsync(hz, default)).Error?.Code);
        Assert.Equal(new byte[] { 0x85, 0x80, 8, 11 }, Assert.Single(io.Writes));
    }

    [Fact]
    public async Task ProgrammableClockEmitsLittleEndianCeilingDivisor()
    {
        var io = new Endpoint(false);
        await using var adapter = new FtdiMpsseUsbTransport(io);
        Assert.Contains("458", (await adapter.InitializeAsync(null, default)).Error!.Message);
        Assert.Contains("458", (await adapter.SetClockHzAsync(457, default)).Error!.Message);
        Assert.True((await adapter.InitializeAsync(1_000_000, default)).IsSuccess);
        Assert.Equal(new byte[] { 0x8A, 0x97, 0x8D, 0x85, 0x86, 29, 0, 0x80, 8, 11 }, Assert.Single(io.Writes));
        var random = new Random(20261219);
        for (int i = 0; i < 1024; i++)
        {
            uint hz = (uint)random.Next(458, 30_000_001);
            var result = await adapter.SetClockHzAsync(hz, default);
            uint ticks = (uint)Math.Ceiling(30_000_000m / hz);
            Assert.Equal(30_000_000u / ticks, result.Value);
            Assert.Equal(new byte[] { 0x8A, 0x86, (byte)(ticks - 1), (byte)((ticks - 1) >> 8) }, io.Writes[^1]);
        }
        Assert.Equal(100_000u, (await adapter.SetClockHzAsync(100_000, default)).Value);
        Assert.Equal(new byte[] { 0x8A, 0x86, 0x2B, 1 }, io.Writes[^1]);
    }

    [Fact]
    public async Task InvalidDivisorsNeverReachTheWire()
    {
        var io = new Endpoint(false);
        await using var adapter = new FtdiMpsseUsbTransport(io);
        foreach (uint invalid in new uint[] { 0, 1, 457 })
        {
            Assert.Equal("invalid_clock", (await adapter.InitializeAsync(invalid, default)).Error?.Code);
            Assert.Equal("invalid_clock", (await adapter.SetClockHzAsync(invalid, default)).Error?.Code);
        }
        Assert.Empty(io.Writes);
        Assert.Equal(0, io.Controls);
        Assert.True((await adapter.InitializeAsync(458, default, 8, 11, 8, 11)).IsSuccess);
        Assert.Equal(new byte[] { 0x82, 8, 11 }, io.Writes.Single()[^3..]);
        Assert.True((await adapter.SetClockHzAsync(458, default)).IsSuccess);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task InitializationStopsAtFirstFailure(int fault)
    {
        var io = new Endpoint(false, fault: fault);
        await using var adapter = new FtdiMpsseUsbTransport(io);
        var result = await adapter.InitializeAsync(1_000_000, default);
        Assert.Equal(fault == 4 ? "bulk" : "control", result.Error?.Code);
        Assert.Equal(fault, io.Controls + io.Writes.Count);
        if (fault == 4) Assert.Equal("bulk", (await adapter.SetClockHzAsync(1_000_000, default)).Error?.Code);
    }

    [Fact]
    public async Task ShortCommandsDoNotReportSuccess()
    {
        await using var adapter = new FtdiMpsseUsbTransport(new Endpoint(false, true));
        Assert.Equal("mpsse_short_write", (await adapter.InitializeAsync(1_000_000, default)).Error?.Code);
        Assert.Equal("mpsse_short_write", (await adapter.SetClockHzAsync(1_000_000, default)).Error?.Code);
        Assert.Contains("initialization", (await adapter.InitializeAsync(1_000_000, default)).Error!.Message);
        Assert.Contains("divisor", (await adapter.SetClockHzAsync(1_000_000, default)).Error!.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1000000u)]
    public async Task OfflinePlanCannotAttestPhysicalTiming(uint? ceiling)
    {
        var result = await new ProgrammerService().Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new("sram.load", new(BoardId: "tangprimer20k", FrequencyHz: ceiling)), default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(ceiling, result.Value!.RequestedClockHz);
        Assert.Null(result.Value.EffectiveClockHz);
        Assert.Contains(ceiling.HasValue ? "pending adapter" : "TCK unknown", result.Value.Summary);
        using var state = new FpgaTuiState { ActiveTab = TuiTab.Operations, LastPlan = result.Value };
        var frame = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.ReadOnlyOnly, 110, 30, false);
        Assert.Contains(ceiling.HasValue ? "requested <= 1000000 Hz" : "TCK unknown", string.Join('\n', frame.Lines));
    }
}
