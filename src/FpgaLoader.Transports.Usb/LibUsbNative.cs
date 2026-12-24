using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;

namespace FpgaLoader.Transports.Usb;

internal static class NativeLibResolver
{
    // The type initializer serializes concurrent first use by USB and HID.
    static NativeLibResolver()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeLibResolver).Assembly, Resolve);
    }

    public static void EnsureRegistered() { }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName == "libusb-1.0" && OperatingSystem.IsWindows())
        {
            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var standard))
                return standard;
            // Use only known installations. Do not alter PATH or search the working tree.
            foreach (var path in UsbDiscovery.SuiteLibraries(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
                if (NativeLibrary.TryLoad(path, out var installed)) return installed;
            throw new DllNotFoundException("Install a matching libusb-1.0.dll next to the application or make it available on PATH.");
        }
        ReadOnlySpan<string> candidates = libraryName switch
        {
            "libusb-1.0" when OperatingSystem.IsLinux() => ["libusb-1.0.so.0", "libusb-1.0.so", "libusb-1.0"],
            "libusb-1.0" when OperatingSystem.IsMacOS() => ["libusb-1.0.0.dylib", "libusb-1.0.dylib", "/opt/homebrew/lib/libusb-1.0.dylib", "/usr/local/lib/libusb-1.0.dylib"],
            "hidapi" when OperatingSystem.IsLinux() => ["libhidapi-hidraw.so.0", "libhidapi-libusb.so.0", "libhidapi.so.0", "hidapi"],
            "hidapi" when OperatingSystem.IsMacOS() => ["libhidapi.0.dylib", "libhidapi.dylib", "/opt/homebrew/lib/libhidapi.dylib", "/usr/local/lib/libhidapi.dylib"],
            _ => [libraryName]
        };

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out nint handle))
                return handle;
        }
        return 0;
    }
}

/// <summary>NativeAOT-compatible <c>[LibraryImport]</c> interop over <c>libusb-1.0</c>.</summary>
internal static partial class LibUsbNative
{
    private const string LibName = "libusb-1.0";

    static LibUsbNative() => NativeLibResolver.EnsureRegistered();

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

    static HidApiNative() => NativeLibResolver.EnsureRegistered();

    [LibraryImport(LibName, EntryPoint = "hid_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Init();

    [LibraryImport(LibName, EntryPoint = "hid_exit")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Exit();

    [LibraryImport(LibName, EntryPoint = "hid_open")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial nint OpenRaw(ushort vid, ushort pid, void* serialNumber);

    internal static unsafe nint Open(ushort vid, ushort pid, string? serialNumber)
    {
        if (serialNumber is null)
            return OpenRaw(vid, pid, null);

        if (OperatingSystem.IsWindows())
        {
            fixed (char* ptr = serialNumber)
                return OpenRaw(vid, pid, ptr);
        }

        // POSIX/macOS LP64 wchar_t is 32-bit UTF-32
        byte[] utf32 = Encoding.UTF32.GetBytes(serialNumber + "\0");
        fixed (byte* ptr = utf32)
            return OpenRaw(vid, pid, ptr);
    }

    [LibraryImport(LibName, EntryPoint = "hid_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void Close(nint dev);

    [LibraryImport(LibName, EntryPoint = "hid_write")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int Write(nint dev, byte* data, nuint length);

    [LibraryImport(LibName, EntryPoint = "hid_read_timeout")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial int ReadTimeout(nint dev, byte* data, nuint length, int milliseconds);
}

/// <summary>Portable Adapter for libusb. The endpoint owns the claimed interface and context.</summary>
internal sealed class LibUsbBackend : IUsbBackend
{
    public string Id => "libusb";
    public unsafe CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog)
    {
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
                    UsbDiscovery.Match(matches, desc.idVendor, desc.idProduct, mfg, prod)) { Backend = "libusb" });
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

    public CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request) =>
        OpenLibUsb(request.VendorId, request.ProductId, request.InterfaceNumber, request.Serial,
            request.BusNumber, request.DeviceAddress);

    private static unsafe CommandResult<IUsbEndpointIo> OpenLibUsb(
        ushort vid, ushort pid, int interfaceNumber, string? serial, byte? busNumber, byte? deviceAddress)
    {
        nint ctx = 0;
        nint* list = null;
        try
        {
            int rc = LibUsbNative.Init(out ctx);
            if (rc < 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("libusb_init_failed", $"libusb_init failed ({rc})."));

            nint count = LibUsbNative.GetDeviceList(ctx, out list);
            if (count < 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("libusb_device_list_failed", $"libusb_get_device_list failed ({count})."));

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

            // Different physical devices may expose the same serial prefix. Resolve
            // all candidates before claiming an interface, then recheck at open.
            static string? ProbeSerial(nint dev)
            {
                if (LibUsbNative.Open(dev, out var probe) != 0) return null;
                try
                {
                    return LibUsbNative.GetDeviceDescriptor(dev, out var descriptor) == 0
                        ? ReadString(probe, descriptor.iSerialNumber) : null;
                }
                finally { LibUsbNative.Close(probe); }
            }
            if (UsbDiscovery.IsAmbiguous(candidates, serial, ProbeSerial))
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("ambiguous_usb_device",
                    $"Multiple possible devices match {vid:X4}:{pid:X4}. Specify --bus and --dev."));

            foreach (nint dev in candidates)
            {
                if (LibUsbNative.Open(dev, out nint handle) != 0)
                    continue;
                bool managed = false;
                if (!string.IsNullOrWhiteSpace(serial) || (vid == 0x0403 && pid == 0x6010))
                {
                    LibUsbNative.GetDeviceDescriptor(dev, out var desc);
                    string? devSerial = ReadString(handle, desc.iSerialNumber);
                    managed = UsbDiscovery.IsSipeedDebugger(vid, pid, ReadString(handle, desc.iManufacturer),
                        ReadString(handle, desc.iProduct), devSerial);
                    if (!string.IsNullOrWhiteSpace(serial) && !string.Equals(devSerial, serial, StringComparison.Ordinal))
                    {
                        LibUsbNative.Close(handle);
                        continue;
                    }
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
                return CommandResult<IUsbEndpointIo>.Ok(new LibUsbEndpointIo(ownedCtx, handle, interfaceNumber)
                    { AdapterManagedJtagClock = managed });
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
        return UsbDiscovery.Decode(new ReadOnlySpan<byte>(buf, 256), len);
    }
}

internal sealed class LibUsbEndpointIo : IUsbEndpointIo
{
    public string BackendId => "libusb";
    public bool AdapterManagedJtagClock { get; init; }
    private nint ctx;
    private nint handle;
    private readonly int interfaceNumber;
    private int disposed;

    public LibUsbEndpointIo(nint ctx, nint handle, int interfaceNumber)
    {
        this.ctx = ctx;
        this.handle = handle;
        this.interfaceNumber = interfaceNumber;
    }

    ~LibUsbEndpointIo() => ReleaseUnmanaged();

    private void ReleaseUnmanaged()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        nint h = Interlocked.Exchange(ref handle, 0);
        if (h != 0)
        {
            _ = LibUsbNative.ReleaseInterface(h, interfaceNumber);
            LibUsbNative.Close(h);
        }

        nint c = Interlocked.Exchange(ref ctx, 0);
        if (c != 0)
            LibUsbNative.Exit(c);
    }

    public unsafe ValueTask<CommandResult<int>> ControlTransferAsync(
        byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<int>.Fail(CommandError.Execution("usb_disposed", "USB endpoint handle has been disposed.")));
        if (data.Length > ushort.MaxValue)
            return ValueTask.FromResult(CommandResult<int>.Fail(CommandError.Validation("usb_control_too_large", $"USB control payload length {data.Length} exceeds {ushort.MaxValue}.")));

        nint h = Volatile.Read(ref handle);
        fixed (byte* ptr = data.Span)
        {
            int rc = LibUsbNative.ControlTransfer(h, requestType, request, value, index, ptr, (ushort)data.Length, (uint)Math.Max(0, timeoutMs));
            GC.KeepAlive(this);
            return ValueTask.FromResult(rc >= 0
                ? CommandResult<int>.Ok(rc)
                : CommandResult<int>.Fail(CommandError.Execution("usb_control_failed", $"libusb control transfer failed ({rc}).")));
        }
    }

    public unsafe ValueTask<CommandResult<int>> BulkWriteAsync(
        byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<int>.Fail(CommandError.Execution("usb_disposed", "USB endpoint handle has been disposed.")));
        if (data.IsEmpty)
            return ValueTask.FromResult(CommandResult<int>.Ok(0));

        nint h = Volatile.Read(ref handle);
        fixed (byte* ptr = data.Span)
        {
            int totalSent = 0;
            while (totalSent < data.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rc = LibUsbNative.BulkTransfer(h, endpointOut, ptr + totalSent, data.Length - totalSent, out int transferred, (uint)Math.Max(0, timeoutMs));
                GC.KeepAlive(this);
                if (rc != 0)
                    return ValueTask.FromResult(CommandResult<int>.Fail(CommandError.Execution("usb_bulk_write_failed", $"libusb bulk write failed ({rc}) after {totalSent}/{data.Length} bytes.")));
                if (transferred <= 0)
                    return ValueTask.FromResult(CommandResult<int>.Fail(CommandError.Execution("usb_bulk_write_stalled", $"libusb bulk write made zero progress at {totalSent}/{data.Length} bytes.")));
                totalSent += transferred;
            }
            return ValueTask.FromResult(CommandResult<int>.Ok(totalSent));
        }
    }

    public unsafe ValueTask<CommandResult<byte[]>> BulkReadAsync(
        byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("usb_disposed", "USB endpoint handle has been disposed.")));
        if (maxBytes < 0)
            return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Validation("invalid_usb_read_length", $"maxBytes ({maxBytes}) must be non-negative.")));
        if (maxBytes == 0)
            return ValueTask.FromResult(CommandResult<byte[]>.Ok([]));

        nint h = Volatile.Read(ref handle);
        byte[] pooled = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            fixed (byte* ptr = pooled)
            {
                int rc = LibUsbNative.BulkTransfer(h, endpointIn, ptr, maxBytes, out int transferred, (uint)Math.Max(0, timeoutMs));
                GC.KeepAlive(this);
                if (rc != 0)
                    return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("usb_bulk_read_failed", $"libusb bulk read failed ({rc}).")));
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(transferred > 0 ? pooled.AsSpan(0, Math.Min(transferred, maxBytes)).ToArray() : []));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    public ValueTask DisposeAsync()
    {
        ReleaseUnmanaged();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Opens CMSIS-DAP v1 HID report handles backed by native <c>hidapi</c>.</summary>
public static class HidDeviceEnumerator
{
    /// <summary>Opens a HID device by VID/PID and optional serial string.</summary>
    /// <param name="vid">USB Vendor ID.</param>
    /// <param name="pid">USB Product ID.</param>
    /// <param name="serial">Optional serial number filter.</param>
    /// <param name="packetSize">HID report packet size in bytes (default 64).</param>
    public static CommandResult<IHidReportIo> OpenHidDevice(ushort vid, ushort pid, string? serial = null, int packetSize = 64)
    {
        try
        {
            if (HidApiNative.Init() != 0)
                return CommandResult<IHidReportIo>.Fail(CommandError.Execution("hidapi_init_failed", "hid_init failed."));

            nint handle = HidApiNative.Open(vid, pid, serial);
            if (handle == 0)
                return CommandResult<IHidReportIo>.Fail(CommandError.Execution("hid_device_not_found", $"No HID device matching {vid:X4}:{pid:X4} could be opened."));

            return CommandResult<IHidReportIo>.Ok(new HidReportEndpointIo(handle, Math.Clamp(packetSize, 8, 1024)));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return CommandResult<IHidReportIo>.Fail(CommandError.Execution("hidapi_missing",
                $"Native hidapi library could not be loaded: {ex.Message}"));
        }
    }
}

internal sealed class HidReportEndpointIo : IHidReportIo
{
    private nint handle;
    private int disposed;

    public int PacketSize { get; }

    public HidReportEndpointIo(nint handle, int packetSize)
    {
        this.handle = handle;
        PacketSize = packetSize;
    }

    ~HidReportEndpointIo() => ReleaseUnmanaged();

    private void ReleaseUnmanaged()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        nint h = Interlocked.Exchange(ref handle, 0);
        if (h != 0)
            HidApiNative.Close(h);
    }

    public unsafe ValueTask<CommandResult<byte[]>> ExchangeReportAsync(
        ReadOnlyMemory<byte> outputReport, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref disposed) != 0)
            return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("hid_disposed", "HID endpoint handle has been disposed.")));

        byte[] tx = new byte[PacketSize + 1];
        tx[0] = 0x00; // HID Report ID 0
        outputReport.Span[..Math.Min(outputReport.Length, PacketSize)].CopyTo(tx.AsSpan(1));
        nint h = Volatile.Read(ref handle);
        fixed (byte* txPtr = tx)
        {
            int wr = HidApiNative.Write(h, txPtr, (nuint)tx.Length);
            if (wr < 0)
            {
                GC.KeepAlive(this);
                return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("hid_write_failed", $"hid_write failed ({wr}).")));
            }
        }

        byte[] rx = new byte[PacketSize];
        fixed (byte* rxPtr = rx)
        {
            int rd = HidApiNative.ReadTimeout(h, rxPtr, (nuint)rx.Length, Math.Max(0, timeoutMs));
            GC.KeepAlive(this);
            if (rd <= 0)
                return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("hid_read_failed", $"hid_read_timeout returned {rd}.")));
            return ValueTask.FromResult(CommandResult<byte[]>.Ok(rd == rx.Length ? rx : rx[..rd]));
        }
    }

    public ValueTask DisposeAsync()
    {
        ReleaseUnmanaged();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
