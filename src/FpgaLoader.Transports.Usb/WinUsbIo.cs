using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using Microsoft.Win32.SafeHandles;

namespace FpgaLoader.Transports.Usb;

/// <summary>Owns a single WinUSB interface and its overlapped file, in that release order.</summary>
internal sealed unsafe partial class WinUsbIo : IUsbEndpointIo, IDisposable
{
    public string BackendId => "winusb";
    public bool AdapterManagedJtagClock { get; internal set; }
    private readonly SafeFileHandle file;
    private nint handle;
    private readonly Lock gate = new();

    private WinUsbIo(SafeFileHandle file, nint handle) => (this.file, this.handle) = (file, handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_Initialize(SafeFileHandle file, out nint usb);
    [LibraryImport("winusb.dll")]
    private static partial int WinUsb_Free(nint usb);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_GetDescriptor(nint usb, byte type, byte index, ushort language, byte* buffer, uint size, out uint count);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_SetPipePolicy(nint usb, byte pipe, uint policy, uint size, int* value);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_ReadPipe(nint usb, byte pipe, byte* buffer, uint size, out uint count, nint overlapped);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_WritePipe(nint usb, byte pipe, byte* buffer, uint size, out uint count, nint overlapped);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_ControlTransfer(nint usb, Setup packet, byte* data, uint size, out uint count, nint overlapped);
    [LibraryImport("winusb.dll", SetLastError = true)]
    private static partial int WinUsb_SetCurrentAlternateSetting(nint usb, byte setting);

    // WINUSB_SETUP_PACKET is passed by value, exactly eight bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Setup
    {
        internal byte Type, Request;
        internal ushort Value, Index, Length;
    }

    private static CommandError Failure(string operation) =>
        CommandError.Execution("winusb_io_failed", $"{operation} failed (Win32 {Marshal.GetLastPInvokeError()}).");

    internal static CommandResult<WinUsbIo> Connect(string path)
    {
        // GENERIC_READ | GENERIC_WRITE, shared read/write, OPEN_EXISTING, FILE_FLAG_OVERLAPPED.
        var file = CreateFile(path, 0xc0000000, 3, 0, 3, 0x40000000, 0);
        bool owned = false;
        try
        {
            if (file.IsInvalid) return CommandResult<WinUsbIo>.Fail(Failure("CreateFile"));
            if (WinUsb_Initialize(file, out var usb) == 0) return CommandResult<WinUsbIo>.Fail(Failure("WinUsb_Initialize"));
            owned = true;
            return CommandResult<WinUsbIo>.Ok(new(file, usb));
        }
        finally { if (!owned) file.Dispose(); }
    }

    // Called only during discovery, before the handle escapes to a session.
    internal (string? Manufacturer, string? Product, string? Serial) Identity(ushort vid, ushort pid)
    {
        byte* descriptor = stackalloc byte[256];
        if (WinUsb_GetDescriptor(handle, 1, 0, 0, descriptor, 18, out uint size) == 0 || size != 18 ||
            descriptor[8] + 256 * descriptor[9] != vid || descriptor[10] + 256 * descriptor[11] != pid)
            return default;
        byte m = descriptor[14], p = descriptor[15], s = descriptor[16];
        if (WinUsb_GetDescriptor(handle, 3, 0, 0, descriptor, 256, out size) == 0 || size < 4) return default;
        ushort language = (ushort)(descriptor[2] | descriptor[3] << 8);
        return (Read(m), Read(p), Read(s));

        string? Read(byte index)
        {
            byte* raw = stackalloc byte[256];
            return index != 0 && WinUsb_GetDescriptor(handle, 3, index, language, raw, 256, out uint n) != 0 && n <= 256
                ? DecodeString(new ReadOnlySpan<byte>(raw, (int)n)) : null;
        }
    }

    internal static string? DecodeString(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < 4 || descriptor[1] != 3 || descriptor[0] < 4 ||
            descriptor[0] > descriptor.Length || (descriptor[0] & 1) != 0) return null;
        var text = descriptor[2..descriptor[0]];
        for (int i = 0; i < text.Length; i += 2)
        {
            ushort value = BinaryPrimitives.ReadUInt16LittleEndian(text[i..]);
            if (value == 0) { text = text[..i]; break; }
            if (value is < 32 or > 126) return null;
        }
        return text.IsEmpty ? null : Encoding.Unicode.GetString(text);
    }

    // A synchronous WinUSB call completes before unpinning. Serialize timeout policy
    // changes with the transfer and disposal. Never repeat short or failed writes.
    private CommandError? Prepare(byte pipe, int timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (handle == 0) return CommandError.Execution("usb_disposed", "USB interface closed.");
        if (timeout < 0) return CommandError.Validation("invalid_timeout", "Negative USB timeout.");
        return WinUsb_SetPipePolicy(handle, pipe, 3, sizeof(int), &timeout) == 0 ? Failure("PIPE_TRANSFER_TIMEOUT") : null;
    }

    public ValueTask<CommandResult<int>> ControlTransferAsync(byte requestType, byte request, ushort value, ushort index,
        Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (data.Length > 4096) return new(CommandResult<int>.Fail(CommandError.Validation("winusb_control_size", "WinUSB control transfers are limited to 4096 bytes.")));
            if (Prepare(0, timeoutMs, cancellationToken) is { } error) return new(CommandResult<int>.Fail(error));
            if (requestType == 1 && request == 11 && data.IsEmpty && value <= byte.MaxValue)
                return new(WinUsb_SetCurrentAlternateSetting(handle, (byte)value) != 0
                    ? CommandResult<int>.Ok(0) : CommandResult<int>.Fail(Failure("SET_INTERFACE")));
            var packet = new Setup { Type = requestType, Request = request, Value = value, Index = index, Length = (ushort)data.Length };
            fixed (byte* ptr = data.Span)
            {
                if (WinUsb_ControlTransfer(handle, packet, ptr, (uint)data.Length, out uint n, 0) == 0)
                    return new(CommandResult<int>.Fail(Failure("Control transfer")));
                return new(Completion(data.Length, n, (requestType & 128) != 0));
            }
        }
    }

    internal static CommandResult<int> Completion(int requested, uint actual, bool input) =>
        actual <= requested && (input || requested == actual) ? CommandResult<int>.Ok((int)actual)
            : CommandResult<int>.Fail(CommandError.Execution("winusb_length", $"Transferred {actual} of {requested} bytes."));

    public ValueTask<CommandResult<int>> BulkWriteAsync(byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (Prepare(endpointOut, timeoutMs, cancellationToken) is { } error) return new(CommandResult<int>.Fail(error));
            if (data.IsEmpty) return new(CommandResult<int>.Ok(0));
            fixed (byte* ptr = data.Span)
                return new(WinUsb_WritePipe(handle, endpointOut, ptr, (uint)data.Length, out uint n, 0) != 0
                    ? Completion(data.Length, n, false) : CommandResult<int>.Fail(Failure("Bulk OUT")));
        }
    }

    public ValueTask<CommandResult<byte[]>> BulkReadAsync(byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (maxBytes <= 0) return new(CommandResult<byte[]>.Fail(CommandError.Validation("invalid_read", "Expected positive read length.")));
            if (Prepare(endpointIn, timeoutMs, cancellationToken) is { } error) return new(CommandResult<byte[]>.Fail(error));
            var data = new byte[maxBytes];
            fixed (byte* ptr = data)
            {
                if (WinUsb_ReadPipe(handle, endpointIn, ptr, (uint)maxBytes, out uint n, 0) == 0)
                    return new(CommandResult<byte[]>.Fail(Failure("Bulk IN")));
                return new(Completion(maxBytes, n, true).Map(length => length == maxBytes ? data : data[..length]));
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (handle != 0) WinUsb_Free(handle);
            handle = 0;
            file.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
