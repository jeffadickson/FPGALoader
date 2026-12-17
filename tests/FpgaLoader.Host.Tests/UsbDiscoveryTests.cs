using FpgaLoader.Catalog;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Host.Tests;

/// <summary>Offline regressions for FPL-016 through FPL-018. No native calls.</summary>
public sealed class UsbDiscoveryTests
{
    [Fact]
    public void SharedIdentifiersNeedDescriptorEvidence()
    {
        var matches = HardwareCatalog.Default.FindCablesByUsbId(0x0403, 0x6010);
        Assert.True(matches.Count > 1);
        foreach (var items in new[] { matches.ToArray(), matches.Reverse().ToArray() })
        {
            Assert.Equal("ft2232", UsbDiscovery.Match(items, 0x0403, 0x6010, "SIPEED", "JTAG Debugger"));
            Assert.Equal("ft2232", UsbDiscovery.Match(items, 0x0403, 0x6010, " siPeEd ", "JTAG DEBUGGER "));
            Assert.Null(UsbDiscovery.Match(items, 0x0403, 0x6010, null, null));
            Assert.Null(UsbDiscovery.Match(items, 0x0403, 0x6010, "SIPEED", "UART"));
            Assert.Null(UsbDiscovery.Match(items, 0x0403, 0x6010, "Other", "JTAG Debugger"));
            Assert.Null(UsbDiscovery.Match(items, 0x0403, 0x6011, "SIPEED", "JTAG Debugger"));
            Assert.Null(UsbDiscovery.Match(items, 0x0402, 0x6010, "SIPEED", "JTAG Debugger"));
        }
        Assert.Equal(matches[0].Id, UsbDiscovery.Match([matches[0]], 0, 0, null, null));
        Assert.Null(UsbDiscovery.Match([], 0, 0, null, null));
        // An overlay can omit the generic profile or replace its backend.
        var profile = matches.Single(c => c.Id == "ft2232");
        Assert.Null(UsbDiscovery.Match([], 0x0403, 0x6010, "SIPEED", "JTAG Debugger"));
        Assert.Null(UsbDiscovery.Match([profile with { DriverKind = "other" }],
            0x0403, 0x6010, "SIPEED", "JTAG Debugger"));
    }

    [Fact]
    public void SerialStopsAtTerminatorOrReturnedLength()
    {
        byte[] raw = "FactoryAIOT Pro\0\u0011\u00223DUal"u8.ToArray();
        Assert.Equal("FactoryAIOT Pro", UsbDiscovery.Decode(raw, raw.Length));
        Assert.Equal("Factory", UsbDiscovery.Decode(raw, 7));
        Assert.Equal(" ~ ", UsbDiscovery.Decode(" ~ "u8, 3));
        Assert.Null(UsbDiscovery.Decode(raw, -1));
        Assert.Null(UsbDiscovery.Decode(raw, 0));
        Assert.Null(UsbDiscovery.Decode(raw, raw.Length + 1));
        Assert.Null(UsbDiscovery.Decode([0, 65], 2));
        Assert.Null(UsbDiscovery.Decode([65, 31], 2));
        Assert.Null(UsbDiscovery.Decode([127], 1));

        // Random malformed suffixes must never affect a terminated identity.
        var rng = new Random(601017);
        byte[] frame = new byte[256];
        for (int i = 0; i < 1024; ++i)
        {
            rng.NextBytes(frame);
            raw.AsSpan(0, 16).CopyTo(frame);
            Assert.Equal("FactoryAIOT Pro", UsbDiscovery.Decode(frame, rng.Next(16, 257)));
        }
    }

    [Fact]
    public void DuplicateAndUnreadableSerialsNeedLocation()
    {
        Assert.True(UsbDiscovery.IsAmbiguous([1, 2], "A", _ => "A"));
        Assert.True(UsbDiscovery.IsAmbiguous([1, 2], "A", n => n == 1 ? null : "A"));
        Assert.True(UsbDiscovery.IsAmbiguous([1, 2], null, _ => throw new InvalidOperationException()));
        Assert.False(UsbDiscovery.IsAmbiguous([1], "A", _ => throw new InvalidOperationException()));
        List<nint> devices = [1, 2];
        Assert.False(UsbDiscovery.IsAmbiguous(devices, "A", n => n == 1 ? "a" : "A"));
        Assert.Equal((nint)2, Assert.Single(devices));
    }

    [Fact]
    public void SuiteSearchUsesKnownLayoutsOnly()
    {
        Assert.Empty(UsbDiscovery.SuiteLibraries("relative"));
        Assert.Empty(UsbDiscovery.SuiteLibraries(""));
        Assert.Empty(UsbDiscovery.SuiteLibraries(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())));
        var root = Directory.CreateTempSubdirectory("fpl-usb-");
        try
        {
            string Fixture(string version)
            {
                string dir = Path.Combine(root.FullName, "tools", version, "oss-cad-suite", "lib");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "libusb-1.0.dll");
                File.WriteAllBytes(file, []);
                return file;
            }
            string direct = Fixture("");
            string relative = Path.GetRelativePath(Environment.CurrentDirectory, root.FullName);
            if (!Path.IsPathFullyQualified(relative))
                Assert.Empty(UsbDiscovery.SuiteLibraries(relative));
            string older = Fixture("oss-cad-suite-20250101");
            string newer = Fixture("oss-cad-suite-20261028");
            Fixture("oss-cad-suite-99999999");
            Fixture("unrelated");
            Assert.Equal(new[] { direct, newer, older }, UsbDiscovery.SuiteLibraries(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }
}
