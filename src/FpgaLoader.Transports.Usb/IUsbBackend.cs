using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;

namespace FpgaLoader.Transports.Usb;

/// <summary>Identifies one USB interface. Locations belong to the backend that reported them.</summary>
public sealed record UsbOpenRequest(ushort VendorId, ushort ProductId, int InterfaceNumber,
    string? Serial = null, byte? BusNumber = null, byte? DeviceAddress = null);

/// <summary>
/// Adapter pattern: translate a platform's discovery and acquisition APIs to this contract.
/// A host can inject any implementation as its Strategy without changing the cable protocols.
/// Implementations must support independent sessions and must never silently pick among duplicates.
/// </summary>
public interface IUsbBackend
{
    /// <summary>Stable backend name used for diagnostics and selection.</summary>
    string Id { get; }
    /// <summary>List profiles recognized by the supplied catalog, without claiming them for transfers.</summary>
    CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog);
    /// <summary>Transfer ownership of one interface to the caller, who must dispose it after use.</summary>
    CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request);
}

/// <summary>Builds a per-host USB strategy. No global driver registration is required.</summary>
public static class UsbBackends
{
    /// <summary>Use only for pre-acquisition discovery unavailability. Never return this for an I/O failure.</summary>
    public const string Unavailable = "usb_backend_unavailable";

    /// <summary>Resolve the host default once, respecting FPGALOADER_USB_BACKEND.</summary>
    public static IUsbBackend ForHost() => Select(
        OperatingSystem.IsWindows() ? new WindowsUsb() :
        OperatingSystem.IsLinux() ? new LinuxUsb() :
        OperatingSystem.IsMacOS() ? new MacUsb() : null,
        Environment.GetEnvironmentVariable("FPGALOADER_USB_BACKEND"), new LibUsbBackend());

    /// <summary>Decorate a preferred driver with a fallback only for discovery unavailability.</summary>
    public static IUsbBackend WithFallback(IUsbBackend preferred, IUsbBackend fallback) =>
        new Fallback(preferred ?? throw new ArgumentNullException(nameof(preferred)),
            fallback ?? throw new ArgumentNullException(nameof(fallback)));

    internal static IUsbBackend Select(IUsbBackend? native, string? preference, IUsbBackend portable)
    {
        string mode = preference?.Trim().ToLowerInvariant() ?? "";
        if (mode == portable.Id) return portable;
        if (mode is "" or "auto") return native is null ? portable : WithFallback(native, portable);
        if (mode == native?.Id) return native;
        return new Invalid(mode == "winusb" ? "WinUSB requires Windows." :
            $"Unsupported USB backend '{mode}'. Use auto, {native?.Id ?? "native (unavailable)"} or libusb.");
    }

    private sealed class Invalid(string reason) : IUsbBackend
    {
        public string Id => "invalid";
        public CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog) =>
            CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(CommandError.Validation("usb_backend", reason));
        public CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request) =>
            CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("usb_backend", reason));
    }

    // Decorator pattern: implements the same contract and adds one policy to the wrapped driver.
    // No transfer methods live here. An acquired endpoint can never switch or replay a write.
    private sealed class Fallback(IUsbBackend primary, IUsbBackend alternate) : IUsbBackend
    {
        public string Id => primary.Id;
        public CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog) => Run(x => x.Scan(catalog));
        public CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request) => Run(x => x.Open(request));

        private CommandResult<T> Run<T>(Func<IUsbBackend, CommandResult<T>> operation)
        {
            var result = operation(primary);
            if (result.Error?.Code != Unavailable || result.Error.OutcomeUnknown) return result;
            var next = operation(alternate);
            return next.Error?.Code == "libusb_missing"
                ? CommandResult<T>.Fail(CommandError.Execution("usb_unavailable", $"{result.Error.Message} {next.Error.Message}"))
                : next;
        }
    }
}

/// <summary>Compatibility facade for existing callers. New hosts should keep one IUsbBackend.</summary>
public static class UsbDeviceEnumerator
{
    /// <summary>Scan the selected backend using the supplied or default catalog.</summary>
    public static CommandResult<IReadOnlyList<UsbDeviceInfo>> ScanUsb(HardwareCatalog? catalog = null) =>
        UsbBackends.ForHost().Scan(catalog ?? HardwareCatalog.Default);

    /// <summary>Acquire a selected interface. The caller owns the result.</summary>
    public static CommandResult<IUsbEndpointIo> OpenUsbDevice(ushort vid, ushort pid, int interfaceNumber,
        string? serial = null, byte? busNumber = null, byte? deviceAddress = null) =>
        UsbBackends.ForHost().Open(new(vid, pid, interfaceNumber, serial, busNumber, deviceAddress));
}
