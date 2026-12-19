using System.Text;
using FpgaLoader.Abstractions.Devices;

namespace FpgaLoader.Transports.Usb;

/// <summary>Offline policy shared by libusb discovery and adapter selection.</summary>
internal static class UsbDiscovery
{
    // FPL-025. The VID/PID alone is shared with programmable FTDI parts.
    // Match descriptors from the opened device, even when no serial was requested.
    internal static bool IsSipeedDebugger(ushort vid, ushort pid, string? manufacturer, string? product, string? serial) =>
        vid == 0x0403 && pid == 0x6010 &&
        (string.Equals(serial?.Trim(), "FactoryAIOT Pro", StringComparison.OrdinalIgnoreCase) ||
         (string.Equals(manufacturer?.Trim(), "SIPEED", StringComparison.OrdinalIgnoreCase) &&
          string.Equals(product?.Trim(), "JTAG Debugger", StringComparison.OrdinalIgnoreCase)));

    internal static string? Decode(ReadOnlySpan<byte> buffer, int count)
    {
        if (count <= 0 || count > buffer.Length) return null;
        var bytes = buffer[..count];
        int end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        // Preserve spaces and case in serials. Discard malformed identifiers
        // rather than combining separate strings or replacing bytes with '?'.
        return bytes.IsEmpty || bytes.ContainsAnyExceptInRange((byte)32, (byte)126)
            ? null : Encoding.ASCII.GetString(bytes);
    }

    internal static string? Match(IReadOnlyList<CableDescriptor> matches, ushort vid, ushort pid,
        string? manufacturer, string? product)
    {
        // 0403:6010 is shared by many products. This descriptor pair selects
        // the tested generic channel-A profile, not a specific FPGA board.
        if (IsSipeedDebugger(vid, pid, manufacturer, product, null))
            return matches.FirstOrDefault(c => c.Id == "ft2232" && c.DriverKind == "ftdi-mpsse")?.Id;
        return matches.Count == 1 ? matches[0].Id : null;
    }

    // Unknown serials remain possible matches. Never select one of several
    // identical prefixes just because it was enumerated first.
    internal static bool IsAmbiguous(List<nint> candidates, string? serial, Func<nint, string?> readSerial)
    {
        if (candidates.Count > 1 && !string.IsNullOrWhiteSpace(serial))
            candidates.RemoveAll(dev => readSerial(dev) is string value && value != serial);
        return candidates.Count > 1;
    }

    internal static IEnumerable<string> SuiteLibraries(string profile)
    {
        if (!Path.IsPathFullyQualified(profile)) yield break;
        string tools = Path.Combine(profile, "tools");
        if (!Directory.Exists(tools)) yield break;
        const string suite = "oss-cad-suite";
        string[] roots;
        try { roots = Directory.GetDirectories(tools, suite + "-????????"); }
        catch (IOException) { roots = []; }
        catch (UnauthorizedAccessException) { roots = []; }
        foreach (string root in roots.OrderDescending(StringComparer.Ordinal).Prepend(tools))
        {
            if (root != tools && !DateOnly.TryParseExact(Path.GetFileName(root)[(suite.Length + 1)..],
                "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                continue;
            var file = Path.Combine(root, suite, "lib", "libusb-1.0.dll");
            if (File.Exists(file)) yield return file;
        }
    }
}
