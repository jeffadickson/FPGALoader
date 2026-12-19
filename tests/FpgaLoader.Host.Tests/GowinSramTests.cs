using FpgaLoader.Catalog;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Transports.Usb;
using FpgaLoader.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Transports.Simulated;
using System.Text;
using System.Threading.Tasks.Sources;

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
        public bool MissingEdit;
        public int SuspendBatch;
        public bool InspectScheduling;
        public readonly HostContext Dispatcher = new();
        public readonly List<ValueTaskSourceOnCompletedFlags> Scheduling = [];
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AdapterCapabilities Capabilities => Model.Capabilities;
        public TapState CurrentState => Model.CurrentState;
        public ValueTask DisposeAsync() => Model.DisposeAsync();
        public ValueTask<CommandResult<uint>> SetClockHzAsync(uint hz, CancellationToken ct) => Model.SetClockHzAsync(hz, ct);
        public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken ct) => Model.ResetToIdleAsync(ct);
        public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken ct)
        {
            if (!InspectScheduling) return RecordAsync(batch, ct);
            // The model completes inline. Present an incomplete operation to the driver
            // for each scan, even on a thread with no current synchronization context.
            var completed = RecordAsync(batch, ct);
            Assert.True(completed.IsCompletedSuccessfully);
            // The preceding scan can resume on a pool thread. Exercise an actual
            // dispatcher at each new await, including those after the erase delay.
            SynchronizationContext.SetSynchronizationContext(Dispatcher);
            return new(new DeferredResult<CommandResult<JtagBatchResult>>(completed.Result, Scheduling), 0);
        }

        private async ValueTask<CommandResult<JtagBatchResult>> RecordAsync(JtagBatch batch, CancellationToken ct)
        {
            Batches.Add(batch);
            var result = await Model.ExecuteBatchAsync(batch, ct);
            if (MissingEdit && Batches.Count == 2) result.Value!.TdoBuffer[0] &= 0x7f;
            if (Batches.Count == SuspendBatch) await Resume.Task.ConfigureAwait(false);
            After?.Invoke(Batches.Count);
            return result;
        }
    }

    internal sealed class DeferredResult<T>(T result, List<ValueTaskSourceOnCompletedFlags> flags)
        : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> source = new() { RunContinuationsAsynchronously = true };
        public T GetResult(short token) => source.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags options)
        {
            flags.Add(options);
            source.OnCompleted(continuation, state, token, options);
            source.SetResult(result);
        }
    }

    [Fact]
    public async Task AllSixScansCanResumeWithoutTheUiScheduler()
    {
        await using var recorder = new Recorder { InspectScheduling = true };
        var result = await Device(recorder).LoadSramAsync(new byte[] { 0x55 }, true, null, default, 0);
        Assert.True(result.IsSuccess);
        Assert.Equal(6, recorder.Scheduling.Count);
        Assert.Equal(0, recorder.Dispatcher.Posts);
        Assert.All(recorder.Scheduling, flags => Assert.False(flags.HasFlag(ValueTaskSourceOnCompletedFlags.UseSchedulingContext)));
    }

    private sealed class ProgressLog : IProgress<ProgrammingProgress>
    {
        public readonly List<OperationPhase> Phases = [];
        public Action? Verifying;
        public void Report(ProgrammingProgress item)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Message));
            Phases.Add(item.Phase);
            if (item.Phase == OperationPhase.Verifying) Verifying?.Invoke();
        }
    }

    // Model a mapped region too large to describe with a single JTAG bit count.
    private sealed class Oversized : System.Buffers.MemoryManager<byte>
    {
        public Memory<byte> Region => CreateMemory(int.MaxValue / 8 + 1);
        public Memory<byte> LargestRepresentable => CreateMemory(int.MaxValue / 8);
        public override Span<byte> GetSpan() => throw new InvalidOperationException("Payload accessed before validation");
        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    [Fact]
    public async Task OversizedScanRejectedBeforePreflight()
    {
        using var memory = new Oversized();
        await using var recorder = new Recorder();
        var result = await Device(recorder).LoadSramAsync(memory.Region, null, default);
        Assert.Equal("gowin_scan_size", result.Error?.Code);
        Assert.Contains("Int32", result.Error!.Message);
        Assert.Empty(recorder.Batches);
        // Stop the legal boundary at identity preflight without materializing 256 MiB.
        recorder.Model.FailOnBatchNumber = 1;
        var boundary = await Device(recorder).LoadSramAsync(memory.LargestRepresentable, null, default);
        Assert.Equal("simulated_transport_fault", boundary.Error?.Code);
        Assert.Single(recorder.Batches);
    }

    [Fact]
    public async Task InstructionOrderAndWireOrderAreExplicit()
    {
        await using var recorder = new Recorder();
        var input = new byte[] { 0x96, 0x55, 0xAA, 0xFE, 0x81, 0x33 };
        var progress = new ProgressLog();
        var result = await Device(recorder).LoadSramAsync(input, false, progress, default, 0);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(new[] { OperationPhase.Connecting, OperationPhase.Writing, OperationPhase.Verifying }, progress.Phases);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input)), result.Value!.PayloadSha256);
        var write = recorder.Batches[3].Ops.Where(op => op.Kind != JtagOpKind.StateMove).ToList();
        int data = write.FindIndex(op => op.TargetState == TapState.ShiftDr);
        Assert.True(data >= 0);
        Assert.False(write[data].CaptureTdo);
        Assert.Equal(JtagOpKind.IdleClocks, write[data + 1].Kind);
        Assert.True(write[data + 1].BitCount >= 3);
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
    public async Task MissingEditBlocksPayloadEvenIfDoneIsLow()
    {
        await using var recorder = new Recorder { MissingEdit = true };
        var result = await Device(recorder).LoadSramAsync(new byte[] { 0x55 }, null, default);
        Assert.Equal("gowin_sram_erase_failed", result.Error?.Code);
        Assert.Contains("Payload withheld", result.Error!.Message);
        Assert.Empty(recorder.Model.Taps[0].LastSramPayload);
    }

    [Fact]
    public async Task CancellationAfterPreflightIsKnown()
    {
        using var stop = new CancellationTokenSource();
        await using var recorder = new Recorder { After = _ => stop.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Device(recorder).LoadSramAsync(new byte[] { 0x55 }, null, stop.Token).AsTask());
        Assert.Single(recorder.Batches);
    }

    // Count posts rather than blocking a caller thread to probe for deadlock.
    internal sealed class HostContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref Posts);
            base.Post(d, state);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SuspendedPreflightAndEraseDoNotDependOnHostMessagePump(int suspend)
    {
        await using var recorder = new Recorder { SuspendBatch = suspend };
        var host = new HostContext();
        var prior = SynchronizationContext.Current;
        Task<CommandResult<FpgaLoader.Abstractions.Devices.SramLoadReceipt>> pending;
        try
        {
            SynchronizationContext.SetSynchronizationContext(host);
            pending = Device(recorder).LoadSramAsync(new byte[] { 0x55 }, null, default).AsTask();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prior);
            recorder.Resume.TrySetResult();
        }
        Assert.True((await pending).IsSuccess);
        Assert.Equal(0, host.Posts);
    }

    [Fact]
    public async Task VerificationDoesNotCaptureAContextInstalledByTheProgressCallback()
    {
        // A callback can install a dispatcher on the worker. Keep the final status
        // read pending until that worker yields and restores its original context.
        var host = new HostContext();
        await using var recorder = new Recorder { SuspendBatch = 5 };
        var release = new AsyncLocal<bool>(change =>
        {
            if (change.ThreadContextChanged && change.PreviousValue && !change.CurrentValue)
                recorder.Resume.TrySetResult();
        });
        var progress = new ProgressLog { Verifying = () =>
        {
            release.Value = true;
            SynchronizationContext.SetSynchronizationContext(host);
        }};
        var result = await Device(recorder).LoadSramAsync(new byte[] { 0x55 }, progress, default)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsSuccess);
        Assert.Equal(0, host.Posts);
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
        Assert.Contains($"STATUS=0x{status:X8}", result.Error!.Message);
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
        else
        {
            Assert.Equal("gowin_sram_verify_failed", result.Error?.Code);
            Assert.Contains($"read 0x{marker:X8}", result.Error!.Message);
        }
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
        Assert.Equal(batch <= 3 ? "gowin_sram_erase_failed" : batch == 4 ? "gowin_sram_write_failed" : "gowin_sram_verify_failed",
            result.Error!.Code);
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
