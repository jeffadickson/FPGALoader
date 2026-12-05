using System.Runtime.InteropServices;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Transports.FtdiLegacy;

/// <summary>Optional <c>libftdi</c> MPSSE transport backend for A/B differential parity against <c>libusb-1.0</c>.</summary>
public sealed class LibFtdiMpsseTransport : IBatchedJtagTransport
{
    private readonly nint libraryHandle;
    private readonly nint ftdiCtx;
    private readonly FtdiNewDelegate ftdiNew;
    private readonly FtdiSetInterfaceDelegate ftdiSetInterface;
    private readonly FtdiOpenDescDelegate ftdiOpenDesc;
    private readonly FtdiSetLatencyDelegate ftdiSetLatency;
    private readonly FtdiSetBitmodeDelegate ftdiSetBitmode;
    private readonly FtdiWriteDataDelegate ftdiWriteData;
    private readonly FtdiReadDataDelegate ftdiReadData;
    private readonly FtdiCloseDelegate ftdiClose;
    private readonly FtdiFreeDelegate ftdiFree;
    private bool disposed;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint FtdiNewDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FtdiSetInterfaceDelegate(nint ctx, int iface);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FtdiOpenDescDelegate(nint ctx, ushort vid, ushort pid, [MarshalAs(UnmanagedType.LPStr)] string? desc, [MarshalAs(UnmanagedType.LPStr)] string? serial);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FtdiSetLatencyDelegate(nint ctx, byte latency);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FtdiSetBitmodeDelegate(nint ctx, byte bitmask, byte mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate int FtdiWriteDataDelegate(nint ctx, byte* buf, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate int FtdiReadDataDelegate(nint ctx, byte* buf, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FtdiCloseDelegate(nint ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FtdiFreeDelegate(nint ctx);

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    private LibFtdiMpsseTransport(nint libraryHandle, nint ftdiCtx, string adapterName)
    {
        this.libraryHandle = libraryHandle;
        this.ftdiCtx = ftdiCtx;
        ftdiNew = LoadExport<FtdiNewDelegate>("ftdi_new");
        ftdiSetInterface = LoadExport<FtdiSetInterfaceDelegate>("ftdi_set_interface");
        ftdiOpenDesc = LoadExport<FtdiOpenDescDelegate>("ftdi_usb_open_desc");
        ftdiSetLatency = LoadExport<FtdiSetLatencyDelegate>("ftdi_set_latency_timer");
        ftdiSetBitmode = LoadExport<FtdiSetBitmodeDelegate>("ftdi_set_bitmode");
        ftdiWriteData = LoadExport<FtdiWriteDataDelegate>("ftdi_write_data");
        ftdiReadData = LoadExport<FtdiReadDataDelegate>("ftdi_read_data");
        ftdiClose = LoadExport<FtdiCloseDelegate>("ftdi_usb_close");
        ftdiFree = LoadExport<FtdiFreeDelegate>("ftdi_free");
        Capabilities = new AdapterCapabilities(adapterName, "libftdi-mpsse", true, false, false, true, 1_000, 30_000_000, QualificationLevel.ModelVerified);
    }

    private T LoadExport<T>(string symbol) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(libraryHandle, symbol));

    /// <summary>Attempts to load the specified <c>libftdi</c> shared library and open an FTDI MPSSE channel.</summary>
    public static CommandResult<LibFtdiMpsseTransport> Open(
        string libraryPath,
        ushort vid = 0x0403,
        ushort pid = 0x6010,
        int ftdiInterface = 1,
        string? serial = null,
        uint clockHz = 6_000_000)
    {
        if (string.IsNullOrWhiteSpace(libraryPath))
            return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Validation("missing_libftdi_path", "Path to libftdi shared library is required."));

        nint lib = 0;
        try
        {
            lib = NativeLibrary.Load(libraryPath);
            var temp = new LibFtdiMpsseTransport(lib, 0, $"libftdi:{vid:X4}:{pid:X4}");
            nint ctx = temp.ftdiNew();
            if (ctx == 0)
            {
                NativeLibrary.Free(lib);
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_new_failed", "ftdi_new returned null."));
            }

            var instance = new LibFtdiMpsseTransport(lib, ctx, $"libftdi:{vid:X4}:{pid:X4}");
            if (instance.ftdiSetInterface(ctx, ftdiInterface) < 0 ||
                instance.ftdiOpenDesc(ctx, vid, pid, null, serial) < 0)
            {
                instance.ftdiFree(ctx);
                NativeLibrary.Free(lib);
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_open_failed",
                    $"Failed to open FTDI {vid:X4}:{pid:X4} interface {ftdiInterface} via '{libraryPath}'."));
            }

            _ = instance.ftdiSetLatency(ctx, 1);
            _ = instance.ftdiSetBitmode(ctx, 0x00, 0x00);
            _ = instance.ftdiSetBitmode(ctx, 0x0B, 0x02);
            var (div, _) = FtdiMpsseCodec.ComputeDivisor(clockHz);
            byte[] init = FtdiMpsseCodec.BuildInitSequence(div, divideBy5: false);
            var wr = instance.WriteAll(init, CancellationToken.None);
            if (wr.IsFailure)
            {
                instance.DisposeSync();
                return CommandResult<LibFtdiMpsseTransport>.Fail(wr.Error!);
            }

            return CommandResult<LibFtdiMpsseTransport>.Ok(instance);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (lib != 0) NativeLibrary.Free(lib);
            return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("libftdi_load_failed",
                $"Failed to load libftdi from '{libraryPath}': {ex.Message}"));
        }
    }

    private unsafe CommandResult<Unit> WriteAll(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        fixed (byte* ptr = data)
        {
            int sent = 0;
            while (sent < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                int rc = ftdiWriteData(ftdiCtx, ptr + sent, data.Length - sent);
                if (rc <= 0)
                    return CommandResult<Unit>.Fail(CommandError.Execution("libftdi_write_failed", $"ftdi_write_data returned {rc}."));
                sent += rc;
            }
        }
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    private unsafe CommandResult<byte[]> ReadExact(int length, CancellationToken ct)
    {
        byte[] dst = new byte[length];
        int read = 0;
        int idlePolls = 0;
        fixed (byte* ptr = dst)
        {
            while (read < length)
            {
                ct.ThrowIfCancellationRequested();
                int rc = ftdiReadData(ftdiCtx, ptr + read, length - read);
                if (rc < 0)
                    return CommandResult<byte[]>.Fail(CommandError.Execution("libftdi_read_failed", $"ftdi_read_data returned {rc}."));
                if (rc == 0)
                {
                    if (++idlePolls > 5000)
                        return CommandResult<byte[]>.Fail(CommandError.Execution("libftdi_read_timeout", "Timed out waiting for libftdi TDO data."));
                    Thread.Sleep(1);
                    continue;
                }
                read += rc;
                idlePolls = 0;
            }
        }
        return CommandResult<byte[]>.Ok(dst);
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        var (div, actual) = FtdiMpsseCodec.ComputeDivisor(requestedHz);
        var wr = WriteAll([0x8A, 0x86, (byte)(div & 0xFF), (byte)(div >> 8)], cancellationToken);
        return ValueTask.FromResult(wr.IsFailure ? CommandResult<uint>.Fail(wr.Error!) : CommandResult<uint>.Ok(actual));
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        var batch = new JtagBatchBuilder(CurrentState).ResetToIdle().Build();
        var res = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<Unit>.Fail(res.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        var (commands, expectedRx) = FtdiMpsseCodec.EncodeBatch(batch);
        if (commands.Length > 0)
        {
            var wr = WriteAll(commands, cancellationToken);
            if (wr.IsFailure) return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(wr.Error!));
        }

        byte[] rx = [];
        if (expectedRx > 0)
        {
            var rd = ReadExact(expectedRx, cancellationToken);
            if (rd.IsFailure) return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(rd.Error!));
            rx = rd.Value!;
        }

        if (batch.Ops.Count > 0)
        {
            var last = batch.Ops[^1];
            CurrentState = last.Kind == JtagOpKind.ShiftBits && last.ExitShiftOnLastBit
                ? (last.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                : last.TargetState;
        }

        // Rebuild TDO slice buffer (identical semantics to FtdiMpsseUsbTransport)
        byte[] dst = new byte[batch.ExpectedTdoBufferLength];
        int rxPos = 0;
        foreach (var op in batch.Ops)
        {
            if (op.Kind != JtagOpKind.ShiftBits || !op.CaptureTdo || op.BitCount == 0) continue;
            int main = op.ExitShiftOnLastBit ? op.BitCount - 1 : op.BitCount;
            int fullBytes = main / 8;
            int rem = main % 8;
            if (fullBytes > 0 && rxPos + fullBytes <= rx.Length)
            {
                rx.AsSpan(rxPos, fullBytes).CopyTo(dst.AsSpan(op.TdoOffset));
                rxPos += fullBytes;
            }
            if (rem > 0 && rxPos < rx.Length)
                dst[op.TdoOffset + fullBytes] = (byte)(rx[rxPos++] >> (8 - rem));
            if (op.ExitShiftOnLastBit && rxPos < rx.Length && (rx[rxPos++] & 0x80) != 0)
            {
                int idx = op.BitCount - 1;
                dst[op.TdoOffset + (idx >> 3)] |= (byte)(1 << (idx & 7));
            }
        }
        return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(dst)));
    }

    private void DisposeSync()
    {
        if (disposed) return;
        disposed = true;
        if (ftdiCtx != 0)
        {
            _ = ftdiClose(ftdiCtx);
            ftdiFree(ftdiCtx);
        }
        if (libraryHandle != 0)
            NativeLibrary.Free(libraryHandle);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        DisposeSync();
        return ValueTask.CompletedTask;
    }
}
