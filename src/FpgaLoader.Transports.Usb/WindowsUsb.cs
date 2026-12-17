using System.Globalization;
using System.Runtime.InteropServices;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using Microsoft.Win32;

namespace FpgaLoader.Transports.Usb;

/// <summary>Only discovery unavailability can trigger fallback. Never replay an operation.</summary>
internal static class UsbBackend
{
    internal static CommandResult<T> Select<T>(bool windows, string? preference,
        Func<CommandResult<T>> native, Func<CommandResult<T>> portable)
    {
        string mode = preference?.Trim().ToLowerInvariant() ?? "";
        if (mode is not ("" or "auto" or "libusb" or "winusb"))
            return CommandResult<T>.Fail(CommandError.Validation("usb_backend", "Expected auto, winusb or libusb."));
        if (mode == "libusb" || (!windows && mode != "winusb")) return portable();
        if (!windows) return CommandResult<T>.Fail(CommandError.Validation("usb_backend", "WinUSB requires Windows."));
        CommandResult<T> result;
        try { result = native(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            result = CommandResult<T>.Fail(CommandError.Execution("winusb_unavailable", ex.Message));
        }
        if (mode == "winusb" || result.Error?.Code != "winusb_unavailable") return result;
        var fallback = portable();
        return fallback.Error?.Code == "libusb_missing"
            ? CommandResult<T>.Fail(CommandError.Execution("usb_unavailable", $"{result.Error.Message} {fallback.Error.Message}"))
            : fallback;
    }
}

/// <summary>Find enabled paths using the device's registered GUID rather than assuming a vendor GUID.</summary>
internal static unsafe partial class WindowsUsb
{
    private const uint PresentService = 0x102; // CM_GETIDLIST_FILTER_SERVICE | CM_GETIDLIST_FILTER_PRESENT
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_List_SizeW(out uint length, string service, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_ListW(string service, char* names, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_Interface_List_SizeW(out uint length, in Guid guid, string id, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_Interface_ListW(in Guid guid, string id, char* paths, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Device_IDW(uint node, char* id, uint length, uint flags);

    private static string[] ListNames(string id, Guid? type = null)
    {
        Guid guid = type.GetValueOrDefault();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint length;
            uint rc = type.HasValue ? CM_Get_Device_Interface_List_SizeW(out length, guid, id, 0)
                : CM_Get_Device_ID_List_SizeW(out length, id, PresentService);
            if (rc != 0 || length > 4_194_304) throw new IOException($"Cannot size USB discovery list ({rc}).");
            if (length <= 1) return [];
            char[] buffer = new char[length];
            fixed (char* p = buffer)
                rc = type.HasValue ? CM_Get_Device_Interface_ListW(guid, id, p, length, 0)
                    : CM_Get_Device_ID_ListW(id, p, length, PresentService);
            if (rc == 26) continue; // CR_BUFFER_SMALL during hot plug.
            if (rc != 0) throw new IOException($"Cannot enumerate USB interfaces ({rc}).");
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        throw new IOException("USB device list changed repeatedly.");
    }

    private static string Parent(string id)
    {
        char* name = stackalloc char[200];
        if (CM_Locate_DevNodeW(out uint node, id, 0) != 0 || CM_Get_Parent(out uint parent, node, 0) != 0 ||
            CM_Get_Device_IDW(parent, name, 200, 0) != 0) throw new IOException("Cannot resolve composite USB parent.");
        return new string(name);
    }

    private sealed record Probe(string Path, string Physical, ushort Vid, ushort Pid, int Interface, byte Hub, byte Port);

    private static List<Probe> Find(Func<ushort, ushort, bool> include)
    {
        if (!OperatingSystem.IsWindows()) return [];
        const string prefix = @"SYSTEM\CurrentControlSet\Enum\";
        var probes = new List<Probe>();
        foreach (string id in ListNames("WinUSB"))
        {
            if (!UsbLocation.ParseId(id, out ushort vid, out ushort pid, out int number) || !include(vid, pid)) continue;
            using var parameters = Registry.LocalMachine.OpenSubKey(prefix + id + @"\Device Parameters");
            string[] types = parameters?.GetValue("DeviceInterfaceGUIDs") as string[] ?? [];
            string? path = null;
            foreach (string type in types)
                if (Guid.TryParse(type, out var guid) && (path = ListNames(id, guid).FirstOrDefault()) != null) break;
            if (path is null) continue;
            string physical = id.Contains("&MI_", StringComparison.OrdinalIgnoreCase) ? Parent(id) : id;
            using var device = Registry.LocalMachine.OpenSubKey(prefix + physical);
            if (!UsbLocation.Parse(device?.GetValue("LocationInformation") as string, out byte hub, out byte port))
                throw new IOException("Windows USB hub and port unavailable.");
            probes.Add(new(path, physical, vid, pid, number, hub, port));
        }
        return probes;
    }

    private static CommandError Missing() => CommandError.Execution("winusb_unavailable", "No matching WinUSB interface was registered.");

    internal static CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog)
    {
        var items = new List<UsbDeviceInfo>();
        foreach (var probe in Find((v, p) => catalog.FindCablesByUsbId(v, p).Count != 0)
            .OrderBy(x => x.Interface).DistinctBy(x => x.Physical, StringComparer.OrdinalIgnoreCase))
        {
            var opened = WinUsbIo.Connect(probe.Path);
            if (opened.IsFailure) return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(opened.Error!);
            var io = opened.Value!;
            try
            {
                var (m, p, s) = io.Identity(probe.Vid, probe.Pid);
                string? cable = UsbDiscovery.Match(catalog.FindCablesByUsbId(probe.Vid, probe.Pid), probe.Vid, probe.Pid, m, p);
                items.Add(new(probe.Vid, probe.Pid, probe.Hub, probe.Port, m, p, s, cable) { Backend = "winusb" });
            }
            finally { io.Dispose(); }
        }
        return items.Count == 0 ? CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(Missing())
            : CommandResult<IReadOnlyList<UsbDeviceInfo>>.Ok(items);
    }

    internal static CommandResult<IUsbEndpointIo> Open(ushort vid, ushort pid, int number, string? serial, byte? hub, byte? port)
    {
        var probes = Find((v, p) => v == vid && p == pid).Where(x => x.Interface == number).ToList();
        if (probes.Count == 0) return CommandResult<IUsbEndpointIo>.Fail(Missing());
        WinUsbIo? selected = null;
        try
        {
            foreach (var probe in probes)
            {
                if (hub.HasValue && hub != probe.Hub || port.HasValue && port != probe.Port) continue;
                var opened = WinUsbIo.Connect(probe.Path);
                if (opened.IsFailure) return CommandResult<IUsbEndpointIo>.Fail(opened.Error!);
                var io = opened.Value!;
                try
                {
                    if (!string.IsNullOrWhiteSpace(serial))
                    {
                        string? actual = io.Identity(vid, pid).Serial;
                        if (actual is null) return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_serial_unreadable", "Cannot verify USB serial."));
                        if (actual != serial) continue;
                    }
                    if (selected != null) return CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("ambiguous_usb_device", "Specify --bus and --dev."));
                    selected = io;
                }
                finally { if (io != selected) io.Dispose(); }
            }
            if (selected == null) return CommandResult<IUsbEndpointIo>.Fail(CommandError.Validation("usb_device_not_found", "No WinUSB device matches the requested location and serial."));
            var result = CommandResult<IUsbEndpointIo>.Ok(selected);
            selected = null;
            return result;
        }
        finally { selected?.Dispose(); }
    }
}

internal static class UsbLocation
{
    internal static bool ParseId(string id, out ushort vendor, out ushort product, out int number)
    {
        vendor = product = 0;
        number = 0;
        string[] parts = id.Split('\\');
        if (parts.Length != 3 || !parts[0].Equals("USB", StringComparison.OrdinalIgnoreCase)) return false;
        var fields = parts[1].Split('&');
        return fields.Length is 2 or 3 && fields[0].Length == 8 && fields[1].Length == 8 &&
            fields[0].StartsWith("VID_", StringComparison.OrdinalIgnoreCase) && fields[1].StartsWith("PID_", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(fields[0].AsSpan(4), NumberStyles.AllowHexSpecifier, null, out vendor) &&
            ushort.TryParse(fields[1].AsSpan(4), NumberStyles.AllowHexSpecifier, null, out product) &&
            (fields.Length == 2 || fields[2].Length == 5 && fields[2].StartsWith("MI_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(fields[2].AsSpan(3), NumberStyles.AllowHexSpecifier, null, out number));
    }

    internal static bool Parse(string? location, out byte hub, out byte port)
    {
        hub = port = 0;
        var fields = location?.Split('.');
        return fields?.Length == 2 && fields[0].StartsWith("Port_#", StringComparison.OrdinalIgnoreCase)
            && fields[1].StartsWith("Hub_#", StringComparison.OrdinalIgnoreCase)
            && byte.TryParse(fields[0].AsSpan(6), NumberStyles.None, null, out port) && port > 0
            && byte.TryParse(fields[1].AsSpan(5), NumberStyles.None, null, out hub) && hub > 0;
    }
}
