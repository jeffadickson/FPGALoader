using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;

namespace FpgaLoader.Transports.Usb;

/// <summary>Shared inventory and fail-closed selection for usbfs and IOKit.</summary>
internal abstract class UnixUsb : IUsbBackend
{
    public abstract string Id { get; }

    // A device can have several interface records sharing the same physical key.
    internal sealed record Probe(UsbDeviceInfo Info, int Number, Func<CommandResult<IUsbEndpointIo>> Acquire);
    internal abstract IEnumerable<Probe> Enumerate();

    public CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog) =>
        Discover<IReadOnlyList<UsbDeviceInfo>>(() =>
        {
            var found = new List<UsbDeviceInfo>();
            foreach (var probe in Enumerate().DistinctBy(p => (p.Info.BusNumber, p.Info.DeviceAddress)))
            {
                var device = probe.Info;
                var profiles = catalog.FindCablesByUsbId(device.VendorId, device.ProductId);
                if (profiles.Count == 0) continue;
                found.Add(device with { MatchedCableId = UsbDiscovery.Match(profiles, device.VendorId,
                    device.ProductId, device.Manufacturer, device.Product) });
            }
            return found.Count == 0 ? Missing<IReadOnlyList<UsbDeviceInfo>>() :
                CommandResult<IReadOnlyList<UsbDeviceInfo>>.Ok(found);
        });

    public CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request) => Discover(() =>
    {
        if (request.InterfaceNumber is < 0 or > 255)
            return CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("invalid_interface", "Expected a USB interface number in 0..255."));
        var interfaces = Enumerate().Where(p => p.Number == request.InterfaceNumber &&
            p.Info.VendorId == request.VendorId && p.Info.ProductId == request.ProductId).ToArray();
        if (interfaces.Length == 0) return Missing<IUsbEndpointIo>();
        var matches = interfaces.Where(p =>
            (!request.BusNumber.HasValue || p.Info.BusNumber == request.BusNumber) &&
            (!request.DeviceAddress.HasValue || p.Info.DeviceAddress == request.DeviceAddress) &&
            (string.IsNullOrWhiteSpace(request.Serial) || p.Info.SerialNumber == request.Serial)).ToArray();
        if (matches.Length != 1)
            return CommandResult<IUsbEndpointIo>.Fail(matches.Length == 0
                ? CommandError.Validation("usb_device_not_found", "No device matches the serial and location.")
                : CommandError.Validation("ambiguous_usb_device", "Specify --bus and --dev."));
        // Once selected, a disappearing device or missing entry point must not redirect an open.
        try
        {
            var selected = matches[0];
            var opened = selected.Acquire();
            var info = selected.Info;
            if (opened.IsSuccess && opened.Value is UnixUsbIo endpoint)
                endpoint.AdapterManagedJtagClock = UsbDiscovery.IsSipeedDebugger(info.VendorId, info.ProductId,
                    info.Manufacturer, info.Product, info.SerialNumber);
            return opened;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_access", ex.Message));
        }
    });

    private CommandResult<T> Missing<T>() => CommandResult<T>.Fail(
        CommandError.Execution(UsbBackends.Unavailable, $"No matching {Id} interface."));

    private static CommandResult<T> Discover<T>(Func<CommandResult<T>> action)
    {
        try { return action(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or DirectoryNotFoundException)
        {
            return CommandResult<T>.Fail(CommandError.Execution(UsbBackends.Unavailable, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult<T>.Fail(CommandError.Execution("usb_access", ex.Message));
        }
    }
}

/// <summary>Serializes native calls with close. Buffers remain pinned only until the synchronous OS call completes.</summary>
internal abstract unsafe class UnixUsbIo : IUsbEndpointIo
{
    private readonly Lock gate = new();
    private bool disposed;
    public abstract string BackendId { get; }
    public bool AdapterManagedJtagClock { get; internal set; }
    protected abstract void Close();
    protected abstract CommandResult<int> Control(byte type, byte request, ushort value, ushort index, byte* data, ushort length, int timeout);
    protected abstract CommandResult<int> Bulk(byte endpoint, byte* data, int length, int timeout);

    private CommandError? Check(int timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (disposed) return CommandError.Execution("usb_disposed", "USB endpoint is closed.");
        return timeout < 0 ? CommandError.Validation("invalid_timeout", "Negative timeout.") : null;
    }

    private static CommandResult<int> CheckLength(CommandResult<int> result, int length, bool input) =>
        result.IsFailure || ((uint)result.Value <= length && (input || result.Value == length))
            ? result : CommandResult<int>.Fail(CommandError.Execution("usb_length", $"Transferred {result.Value} of {length} bytes."));

    public ValueTask<CommandResult<int>> ControlTransferAsync(byte requestType, byte request, ushort value, ushort index,
        Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (Check(timeoutMs, cancellationToken) is { } error) return new(CommandResult<int>.Fail(error));
            if (data.Length > ushort.MaxValue) return new(CommandResult<int>.Fail(CommandError.Validation("usb_control_length", "Control length exceeds 16 bits.")));
            fixed (byte* p = data.Span)
                return new(CheckLength(Control(requestType, request, value, index, p, (ushort)data.Length, timeoutMs), data.Length, (requestType & 128) != 0));
        }
    }

    public ValueTask<CommandResult<int>> BulkWriteAsync(byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (Check(timeoutMs, cancellationToken) is { } error) return new(CommandResult<int>.Fail(error));
            if (endpointOut is < 1 or > 15) return new(CommandResult<int>.Fail(CommandError.Validation("usb_endpoint", "Expected a bulk OUT endpoint.")));
            if (data.IsEmpty) return new(CommandResult<int>.Ok(0));
            fixed (byte* p = data.Span)
                return new(CheckLength(Bulk(endpointOut, p, data.Length, timeoutMs), data.Length, false));
        }
    }

    public ValueTask<CommandResult<byte[]>> BulkReadAsync(byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (Check(timeoutMs, cancellationToken) is { } error) return new(CommandResult<byte[]>.Fail(error));
            if (endpointIn is < 0x81 or > 0x8F || maxBytes <= 0)
                return new(CommandResult<byte[]>.Fail(CommandError.Validation("usb_endpoint", "Expected a bulk IN endpoint and positive size.")));
            var bytes = new byte[maxBytes];
            fixed (byte* p = bytes)
                return new(CheckLength(Bulk(endpointIn, p, maxBytes, timeoutMs), maxBytes, true)
                    .Map(n => n == bytes.Length ? bytes : bytes[..n]));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!disposed) { disposed = true; Close(); }
            return ValueTask.CompletedTask;
        }
    }
}
