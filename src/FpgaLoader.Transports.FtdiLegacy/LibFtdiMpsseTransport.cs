using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Transports.FtdiLegacy;

/// <summary>Optional <c>libftdi</c> MPSSE transport backend for A/B differential parity against <c>libusb-1.0</c>.</summary>
public sealed class LibFtdiMpsseTransport : IBatchedJtagTransport
{
    private nint libraryHandle;
    private nint ftdiCtx;
    private readonly NativeExports exports;
    private int disposed;

    private readonly unsafe struct NativeExports(
        delegate* unmanaged[Cdecl]<nint> ftdiNew,
        delegate* unmanaged[Cdecl]<nint, int, int> ftdiSetInterface,
        delegate* unmanaged[Cdecl]<nint, int, int, byte*, byte*, int> ftdiOpenDesc,
        delegate* unmanaged[Cdecl]<nint, byte, int> ftdiSetLatency,
        delegate* unmanaged[Cdecl]<nint, byte, byte, int> ftdiSetBitmode,
        delegate* unmanaged[Cdecl]<nint, int> ftdiPurge,
        delegate* unmanaged[Cdecl]<nint, byte*, int, int> ftdiWriteData,
        delegate* unmanaged[Cdecl]<nint, byte*, int, int> ftdiReadData,
        delegate* unmanaged[Cdecl]<nint, int> ftdiClose,
        delegate* unmanaged[Cdecl]<nint, void> ftdiFree)
    {
        public readonly delegate* unmanaged[Cdecl]<nint> FtdiNew = ftdiNew;
        public readonly delegate* unmanaged[Cdecl]<nint, int, int> FtdiSetInterface = ftdiSetInterface;
        public readonly delegate* unmanaged[Cdecl]<nint, int, int, byte*, byte*, int> FtdiOpenDesc = ftdiOpenDesc;
        public readonly delegate* unmanaged[Cdecl]<nint, byte, int> FtdiSetLatency = ftdiSetLatency;
        public readonly delegate* unmanaged[Cdecl]<nint, byte, byte, int> FtdiSetBitmode = ftdiSetBitmode;
        public readonly delegate* unmanaged[Cdecl]<nint, int> FtdiPurge = ftdiPurge;
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, int, int> FtdiWriteData = ftdiWriteData;
        public readonly delegate* unmanaged[Cdecl]<nint, byte*, int, int> FtdiReadData = ftdiReadData;
        public readonly delegate* unmanaged[Cdecl]<nint, int> FtdiClose = ftdiClose;
        public readonly delegate* unmanaged[Cdecl]<nint, void> FtdiFree = ftdiFree;

        public static NativeExports Load(nint handle)
        {
            delegate* unmanaged[Cdecl]<nint, int> purge = null;
            if (NativeLibrary.TryGetExport(handle, "ftdi_tcioflush", out nint purgePtr) ||
                NativeLibrary.TryGetExport(handle, "ftdi_usb_purge_buffers", out purgePtr))
            {
                purge = (delegate* unmanaged[Cdecl]<nint, int>)purgePtr;
            }

            return new NativeExports(
                (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(handle, "ftdi_new"),
                (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(handle, "ftdi_set_interface"),
                (delegate* unmanaged[Cdecl]<nint, int, int, byte*, byte*, int>)NativeLibrary.GetExport(handle, "ftdi_usb_open_desc"),
                (delegate* unmanaged[Cdecl]<nint, byte, int>)NativeLibrary.GetExport(handle, "ftdi_set_latency_timer"),
                (delegate* unmanaged[Cdecl]<nint, byte, byte, int>)NativeLibrary.GetExport(handle, "ftdi_set_bitmode"),
                purge,
                (delegate* unmanaged[Cdecl]<nint, byte*, int, int>)NativeLibrary.GetExport(handle, "ftdi_write_data"),
                (delegate* unmanaged[Cdecl]<nint, byte*, int, int>)NativeLibrary.GetExport(handle, "ftdi_read_data"),
                (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(handle, "ftdi_usb_close"),
                (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(handle, "ftdi_free"));
        }
    }

    private static unsafe int OpenWithUtf8Serial(NativeExports exports, nint ctx, ushort vid, ushort pid, string? serial)
    {
        if (string.IsNullOrEmpty(serial))
            return exports.FtdiOpenDesc(ctx, vid, pid, null, null);

        int maxBytes = Encoding.UTF8.GetMaxByteCount(serial.Length) + 1;
        byte[]? rented = maxBytes > 256 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> buf = rented is not null ? rented : stackalloc byte[256];
            int len = Encoding.UTF8.GetBytes(serial, buf);
            buf[len] = 0;
            fixed (byte* pSerial = buf)
                return exports.FtdiOpenDesc(ctx, vid, pid, null, pSerial);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    private LibFtdiMpsseTransport(nint libraryHandle, nint ftdiCtx, NativeExports exports, string adapterName)
    {
        this.libraryHandle = libraryHandle;
        this.ftdiCtx = ftdiCtx;
        this.exports = exports;
        Capabilities = new AdapterCapabilities(adapterName, "libftdi-mpsse", true, false, false, true, 1_000, 30_000_000, QualificationLevel.ModelVerified);
    }

    /// <summary>Finalizer ensuring native <c>libftdi</c> context and library handle are released.</summary>
    ~LibFtdiMpsseTransport() => ReleaseNativeResources(closeUsb: false);

    /// <summary>Attempts to load the specified <c>libftdi</c> shared library and open an FTDI MPSSE channel.</summary>
    public static unsafe CommandResult<LibFtdiMpsseTransport> Open(
        string libraryPath,
        ushort vid = 0x0403,
        ushort pid = 0x6010,
        int ftdiInterface = 1,
        string? serial = null,
        uint clockHz = 6_000_000)
    {
        if (string.IsNullOrWhiteSpace(libraryPath))
            return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Validation("missing_libftdi_path", "Path to libftdi shared library is required."));
        if (clockHz < FtdiMpsseCodec.MinimumClockHz())
            return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz."));

        nint lib = 0;
        nint ctx = 0;
        bool opened = false;
        LibFtdiMpsseTransport? instance = null;
        try
        {
            lib = NativeLibrary.Load(libraryPath);
            var exports = NativeExports.Load(lib);
            ctx = exports.FtdiNew();
            if (ctx == 0)
            {
                NativeLibrary.Free(lib);
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_new_failed", "ftdi_new returned null."));
            }

            if (exports.FtdiSetInterface(ctx, ftdiInterface) < 0 ||
                OpenWithUtf8Serial(exports, ctx, vid, pid, serial) < 0)
            {
                exports.FtdiFree(ctx);
                NativeLibrary.Free(lib);
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_open_failed",
                    $"Failed to open FTDI {vid:X4}:{pid:X4} interface {ftdiInterface} via '{libraryPath}'."));
            }
            opened = true;

            instance = new LibFtdiMpsseTransport(lib, ctx, exports, $"libftdi:{vid:X4}:{pid:X4}");
            if (exports.FtdiSetLatency(ctx, 1) < 0)
            {
                instance.DisposeSync();
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_latency_failed", "ftdi_set_latency_timer failed."));
            }
            if (exports.FtdiSetBitmode(ctx, 0x00, 0x00) < 0 || exports.FtdiSetBitmode(ctx, 0x0B, 0x02) < 0)
            {
                instance.DisposeSync();
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_bitmode_failed", "ftdi_set_bitmode failed configuring MPSSE."));
            }
            if (exports.FtdiPurge != null && exports.FtdiPurge(ctx) < 0)
            {
                instance.DisposeSync();
                return CommandResult<LibFtdiMpsseTransport>.Fail(CommandError.Execution("ftdi_purge_failed", "Failed to purge libftdi RX/TX buffers."));
            }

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
        catch
        {
            if (instance is not null)
            {
                instance.DisposeSync();
            }
            else if (ctx != 0)
            {
                try
                {
                    var cleanupExports = NativeExports.Load(lib);
                    if (opened) _ = cleanupExports.FtdiClose(ctx);
                    cleanupExports.FtdiFree(ctx);
                }
                catch { /* best effort cleanup before rethrow */ }
                if (lib != 0) NativeLibrary.Free(lib);
            }
            else if (lib != 0)
            {
                NativeLibrary.Free(lib);
            }
            throw;
        }
    }

    private unsafe CommandResult<Unit> WriteAll(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0)
            return CommandResult<Unit>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed."));

        fixed (byte* ptr = data)
        {
            int sent = 0;
            while (sent < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                nint ctx = Volatile.Read(ref ftdiCtx);
                if (ctx == 0)
                    return CommandResult<Unit>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed."));
                int rc = exports.FtdiWriteData(ctx, ptr + sent, data.Length - sent);
                GC.KeepAlive(this);
                if (rc <= 0)
                    return CommandResult<Unit>.Fail(CommandError.Execution("libftdi_write_failed", $"ftdi_write_data returned {rc}."));
                sent += rc;
            }
        }
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    private unsafe CommandResult<byte[]> ReadExact(int length, CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0)
            return CommandResult<byte[]>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed."));

        byte[] dst = new byte[length];
        int read = 0;
        int idlePolls = 0;
        fixed (byte* ptr = dst)
        {
            while (read < length)
            {
                ct.ThrowIfCancellationRequested();
                nint ctx = Volatile.Read(ref ftdiCtx);
                if (ctx == 0)
                    return CommandResult<byte[]>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed."));
                int rc = exports.FtdiReadData(ctx, ptr + read, length - read);
                GC.KeepAlive(this);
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
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<uint>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed.")));
        if (requestedHz < FtdiMpsseCodec.MinimumClockHz())
            return ValueTask.FromResult(CommandResult<uint>.Fail(CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz.")));

        var (div, actual) = FtdiMpsseCodec.ComputeDivisor(requestedHz);
        Span<byte> cmd = stackalloc byte[4];
        cmd[0] = 0x8A;
        cmd[1] = 0x86;
        cmd[2] = (byte)(div & 0xFF);
        cmd[3] = (byte)(div >> 8);
        var wr = WriteAll(cmd, cancellationToken);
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
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(CommandError.Execution("libftdi_disposed", "LibFtdiMpsseTransport has been disposed.")));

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

    private unsafe void ReleaseNativeResources(bool closeUsb)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        nint ctx = Interlocked.Exchange(ref ftdiCtx, 0);
        if (ctx != 0)
        {
            if (closeUsb)
                _ = exports.FtdiClose(ctx);
            exports.FtdiFree(ctx);
        }

        nint lib = Interlocked.Exchange(ref libraryHandle, 0);
        if (lib != 0)
            NativeLibrary.Free(lib);
    }

    private void DisposeSync()
    {
        ReleaseNativeResources(closeUsb: true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        DisposeSync();
        return ValueTask.CompletedTask;
    }
}
