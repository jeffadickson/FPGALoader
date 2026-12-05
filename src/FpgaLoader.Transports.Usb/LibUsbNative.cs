using System.Runtime.InteropServices;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;

namespace FpgaLoader.Transports.Usb;

/// <summary>NativeAOT-compatible <c>[LibraryImport]</c> interop over <c>libusb-1.0</c>.</summary>
internal static partial class LibUsbNative
{
    private const string LibName = "libusb-1.0";

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public ushort bcdUSB;
        public byte bDeviceClass;
        public byte bDeviceSubClass;
        public byte bDeviceProtocol;
        public byte bMaxPacketSize0;
        public ushort idVendor;
        public ushort idProduct;
        public ushort bcdDevice;
        public byte iManufacturer;
        public byte iProduct;
        public byte iSerialNumber;
        public byte bNumConfigurations;
    }

    [LibraryImport(LibName, EntryPoint = "libusb_init")]
    internal static partial int Init(out nint ctx);

    [LibraryImport(LibName, EntryPoint = "libusb_exit")]
    internal static partial void Exit(nint ctx);

    [LibraryImport(LibName, EntryPoint = "libusb_get_device_list")]
    internal static unsafe partial nint GetDeviceList(nint ctx, out nint* list);

    [LibraryImport(LibName, EntryPoint = "libusb_free_device_list")]
    internal static unsafe partial void FreeDeviceList(nint* list, int unrefDevices);

    [LibraryImport(LibName, EntryPoint = "libusb_get_device_descriptor")]
    internal static partial int GetDeviceDescriptor(nint dev, out DeviceDescriptor desc);

    [LibraryImport(LibName, EntryPoint = "libusb_get_bus_number")]
    internal static partial byte GetBusNumber(nint dev);

    [LibraryImport(LibName, EntryPoint = "libusb_get_device_address")]
    internal static partial byte GetDeviceAddress(nint dev);

    [LibraryImport(LibName, EntryPoint = "libusb_open")]
    internal static partial int Open(nint dev, out nint handle);

    [LibraryImport(LibName, EntryPoint = "libusb_close")]
    internal static partial void Close(nint handle);

    [LibraryImport(LibName, EntryPoint = "libusb_claim_interface")]
    internal static partial int ClaimInterface(nint handle, int interfaceNumber);

    [LibraryImport(LibName, EntryPoint = "libusb_release_interface")]
    internal static partial int ReleaseInterface(nint handle, int interfaceNumber);

    [LibraryImport(LibName, EntryPoint = "libusb_control_transfer")]
    internal static unsafe partial int ControlTransfer(
        nint handle, byte bmRequestType, byte bRequest, ushort wValue, ushort wIndex,
        byte* data, ushort wLength, uint timeout);

    [LibraryImport(LibName, EntryPoint = "libusb_bulk_transfer")]
    internal static unsafe partial int BulkTransfer(
        nint handle, byte endpoint, byte* data, int length, out int transferred, uint timeout);

    [LibraryImport(LibName, EntryPoint = "libusb_get_string_descriptor_ascii")]
    internal static unsafe partial int GetStringDescriptorAscii(
        nint handle, byte descIndex, byte* data, int length);
}

/// <summary>NativeAOT-compatible <c>[LibraryImport]</c> interop over <c>hidapi</c> for CMSIS-DAP v1 HID probes.</summary>
internal static partial class HidApiNative
{
    private const string LibName = "hidapi";

    [LibraryImport(LibName, EntryPoint = "hid_init")]
    internal static partial int Init();

    [LibraryImport(LibName, EntryPoint = "hid_exit")]
    internal static partial int Exit();

    [LibraryImport(LibName, EntryPoint = "hid_open")]
    internal static partial nint Open(ushort vid, ushort pid, [MarshalAs(UnmanagedType.LPWStr)] string? serialNumber);

    [LibraryImport(LibName, EntryPoint = "hid_close")]
    internal static partial void Close(nint dev);

    [LibraryImport(LibName, EntryPoint = "hid_write")]
    internal static unsafe partial int Write(nint dev, byte* data, nuint length);

    [LibraryImport(LibName, EntryPoint = "hid_read_timeout")]
    internal static unsafe partial int ReadTimeout(nint dev, byte* data, nuint length, int milliseconds);
}

/// <summary>
/// Discovers USB programmers matching <see cref="HardwareCatalog"/> via <c>libusb-1.0</c> and opens
/// <see cref="IUsbEndpointIo"/> handles (FPL-008).
/// </summary>
public static class UsbDeviceEnumerator
{
    /// <summary>Scans local USB buses via <c>libusb-1.0</c> without opening exclusive driver interfaces.</summary>
    public static unsafe CommandResult<IReadOnlyList<UsbDeviceInfo>> ScanUsb(HardwareCatalog? catalog = null)
    {
        catalog ??= HardwareCatalog.Default;
        nint ctx = 0;
        nint* list = null;
        try
        {
            int rc = LibUsbNative.Init(out ctx);
            if (rc < 0)
                return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(CommandError.Execution("libusb_init_failed", $"libusb_init failed ({rc})."));

            nint count = LibUsbNative.GetDeviceList(ctx, out list);
            if (count < 0)
                return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(CommandError.Execution("libusb_list_failed", $"libusb_get_device_list failed ({count})."));

            var results = new List<UsbDeviceInfo>();
            for (nint i = 0; i < count; i++)
            {
                nint dev = list[i];
                if (LibUsbNative.GetDeviceDescriptor(dev, out var desc) != 0)
                    continue;

                var matches = catalog.FindCablesByUsbId(desc.idVendor, desc.idProduct);
                if (matches.Count == 0)
                    continue;

                byte bus = LibUsbNative.GetBusNumber(dev);
                byte addr = LibUsbNative.GetDeviceAddress(dev);
                string? mfg = null, prod = null, serial = null;
                if (LibUsbNative.Open(dev, out nint handle) == 0)
                {
                    try
                    {
                        mfg = ReadString(handle, desc.iManufacturer);
                        prod = ReadString(handle, desc.iProduct);
                        serial = ReadString(handle, desc.iSerialNumber);
                    }
                    finally
                    {
                        LibUsbNative.Close(handle);
                    }
                }

                results.Add(new UsbDeviceInfo(
                    desc.idVendor,
                    desc.idProduct,
                    bus,
                    addr,
                    mfg,
                    prod,
                    serial,
                    matches[0].Id));
            }
            return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Ok(results);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(CommandError.Execution("libusb_missing",
                $"Native libusb-1.0 library could not be loaded: {ex.Message}"));
        }
        finally
        {
            if (list != null)
                LibUsbNative.FreeDeviceList(list, 1);
            if (ctx != 0)
                LibUsbNative.Exit(ctx);
        }
    }

    /// <summary>Opens a <c>libusb-1.0</c> device handle for the specified VID/PID and optional serial/bus/address filters.</summary>
    public static unsafe CommandResult<IUsbEndpointIo> OpenUsbDevice(
        ushort vid,
        ushort pid,
        int interfaceNumber,
        string? serial = null,
        byte? busNumber = null,
        byte? deviceAddress = null)
    {
        nint ctx = 0;
        nint* list = null;
        try
        {
            int rc = LibUsbNative.Init(out ctx);
            if (rc < 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("libusb_init_failed", $"libusb_init failed ({rc})."));

            nint count = LibUsbNative.GetDeviceList(ctx, out list);
            var candidates = new List<nint>();
            for (nint i = 0; i < count; i++)
            {
                nint dev = list[i];
                if (LibUsbNative.GetDeviceDescriptor(dev, out var desc) != 0)
                    continue;
                if (desc.idVendor != vid || desc.idProduct != pid)
                    continue;
                if (busNumber.HasValue && LibUsbNative.GetBusNumber(dev) != busNumber.Value)
                    continue;
                if (deviceAddress.HasValue && LibUsbNative.GetDeviceAddress(dev) != deviceAddress.Value)
                    continue;
                candidates.Add(dev);
            }

            if (candidates.Count == 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_device_not_found",
                    $"No USB device matching {vid:X4}:{pid:X4} was found."));

            foreach (nint dev in candidates)
            {
                if (LibUsbNative.Open(dev, out nint handle) != 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(serial))
                {
                    LibUsbNative.GetDeviceDescriptor(dev, out var desc);
                    string? devSerial = ReadString(handle, desc.iSerialNumber);
                    if (!string.Equals(devSerial, serial, StringComparison.Ordinal))
                    {
                        LibUsbNative.Close(handle);
                        continue;
                    }
                }
                else if (candidates.Count > 1)
                {
                    LibUsbNative.Close(handle);
                    return CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("ambiguous_usb_device",
                        $"Multiple devices match {vid:X4}:{pid:X4}; supply --ftdi-serial or --busdev-num."));
                }

                int claimRc = LibUsbNative.ClaimInterface(handle, interfaceNumber);
                if (claimRc != 0)
                {
                    LibUsbNative.Close(handle);
                    return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_claim_failed",
                        $"Failed to claim USB interface {interfaceNumber} ({claimRc}). Check WinUSB/udev permissions."));
                }

                nint ownedCtx = ctx;
                ctx = 0; // transferred to LibUsbEndpointIo
                return CommandResult<IUsbEndpointIo>.Ok(new LibUsbEndpointIo(ownedCtx, handle, interfaceNumber));
            }

            return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_open_failed",
                $"Found matching {vid:X4}:{pid:X4} device(s), but none matched serial '{serial}' or could be opened."));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("libusb_missing",
                $"Native libusb-1.0 library could not be loaded: {ex.Message}"));
        }
        finally
        {
            if (list != null)
                LibUsbNative.FreeDeviceList(list, 1);
            if (ctx != 0)
                LibUsbNative.Exit(ctx);
        }
    }

    private static unsafe string? ReadString(nint handle, byte index)
    {
        if (index == 0) return null;
        byte* buf = stackalloc byte[256];
        int len = LibUsbNative.GetStringDescriptorAscii(handle, index, buf, 256);
        return len > 0 ? Encoding.ASCII.GetString(buf, len) : null;
    }
}

internal sealed class LibUsbEndpointIo : IUsbEndpointIo
{
    private nint ctx;
    private nint handle;
    private readonly int interfaceNumber;

    public LibUsbEndpointIo(nint ctx, nint handle, int interfaceNumber)
    {
        this.ctx = ctx;
        this.handle = handle;
        this.interfaceNumber = interfaceNumber;
    }

    public unsafe ValueTask<CommandResult<int>> ControlTransferAsync(
        byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        fixed (byte* ptr = data.Span)
        {
            int rc = LibUsbNative.ControlTransfer(handle, requestType, request, value, index, ptr, (ushort)data.Length, (uint)timeoutMs);
            return ValueTask.FromResult(rc >= 0
                ? CommandResult<int>.Ok(rc)
                : CommandResult<int>.Fail(CommandError.Execution("usb_control_failed", $"libusb control transfer failed ({rc}).")));
        }
    }

    public unsafe ValueTask<CommandResult<int>> BulkWriteAsync(
        byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        fixed (byte* ptr = data.Span)
        {
            int rc = LibUsbNative.BulkTransfer(handle, endpointOut, ptr, data.Length, out int transferred, (uint)timeoutMs);
            return ValueTask.FromResult(rc == 0
                ? CommandResult<int>.Ok(transferred)
                : CommandResult<int>.Fail(CommandError.Execution("usb_bulk_write_failed", $"libusb bulk write failed ({rc}).")));
        }
    }

    public unsafe ValueTask<CommandResult<byte[]>> BulkReadAsync(
        byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] buf = new byte[maxBytes];
        fixed (byte* ptr = buf)
        {
            int rc = LibUsbNative.BulkTransfer(handle, endpointIn, ptr, maxBytes, out int transferred, (uint)timeoutMs);
            if (rc != 0)
                return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("usb_bulk_read_failed", $"libusb bulk read failed ({rc}).")));
            return ValueTask.FromResult(CommandResult<byte[]>.Ok(transferred == buf.Length ? buf : buf[..transferred]));
        }
    }

    public ValueTask DisposeAsync()
    {
        if (handle != 0)
        {
            _ = LibUsbNative.ReleaseInterface(handle, interfaceNumber);
            LibUsbNative.Close(handle);
            handle = 0;
        }
        if (ctx != 0)
        {
            LibUsbNative.Exit(ctx);
            ctx = 0;
        }
        return ValueTask.CompletedTask;
    }
}
