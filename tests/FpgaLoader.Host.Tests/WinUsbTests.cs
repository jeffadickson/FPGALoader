using System.Runtime.InteropServices;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Host.Tests;

/// <summary>FPL-019/020. Pure policy and wire-format checks, never opens a USB interface.</summary>
public sealed class WinUsbTests
{
    private static CommandResult<string> Native() => CommandResult<string>.Ok("winusb");
    private static CommandResult<string> Portable() => CommandResult<string>.Ok("libusb");
    private static CommandResult<string> Forbidden() => throw new InvalidOperationException("Unexpected backend.");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" AuTo ")]
    public void DefaultsAndFallback(string? mode)
    {
        Assert.Equal("winusb", UsbBackend.Select(true, mode, Native, Forbidden).Value);
        Assert.Equal("libusb", UsbBackend.Select(false, mode, Forbidden, Portable).Value);
        Assert.Equal("libusb", UsbBackend.Select(true, mode, () =>
            CommandResult<string>.Fail(CommandError.Execution("winusb_unavailable", "absent")), Portable).Value);
        Assert.Equal("libusb", UsbBackend.Select(true, mode, () => throw new DllNotFoundException(), Portable).Value);
        var missing = UsbBackend.Select(true, mode, () => throw new IOException("PnP"),
            () => CommandResult<string>.Fail(CommandError.Execution("libusb_missing", "DLL")));
        Assert.Equal("usb_unavailable", missing.Error?.Code);
        Assert.Contains("PnP", missing.Error!.Message);
        Assert.Contains("DLL", missing.Error.Message);
    }

    [Fact]
    public void ExplicitBackendsNeverSwitch()
    {
        Assert.Equal("winusb", UsbBackend.Select(true, "WINUSB", Native, Forbidden).Value);
        Assert.Equal("libusb", UsbBackend.Select(true, "libusb", Forbidden, Portable).Value);
        Assert.Equal("winusb_unavailable", UsbBackend.Select(true, "winusb",
            () => throw new EntryPointNotFoundException(), Forbidden).Error?.Code);
        var unsupported = UsbBackend.Select(false, "winusb", Forbidden, Forbidden).Error;
        Assert.Equal("usb_backend", unsupported?.Code);
        Assert.Contains("Windows", unsupported!.Message);
        var invalid = UsbBackend.Select(true, "other", Forbidden, Forbidden).Error;
        Assert.Equal("usb_backend", invalid?.Code);
        Assert.Contains("libusb", invalid!.Message);
    }

    [Theory]
    [InlineData("ambiguous_usb_device")]
    [InlineData("usb_device_not_found")]
    [InlineData("usb_serial_unreadable")]
    [InlineData("winusb_io_failed")]
    public void SelectionAndIoErrorsAreTerminal(string code)
    {
        var failure = CommandError.Execution(code, "stop");
        Assert.Same(failure, UsbBackend.Select(true, "auto", () => CommandResult<string>.Fail(failure), Forbidden).Error);
    }

    [Fact]
    public void WindowsIdsDistinguishParentAndInterface()
    {
        Assert.True(UsbLocation.ParseId(@"USB\VID_0403&PID_6010&MI_0a\instance", out var vid, out var pid, out int index));
        Assert.Equal(0x0403, vid);
        Assert.Equal(0x6010, pid);
        Assert.Equal(10, index);
        Assert.True(UsbLocation.ParseId(@"usb\vid_0403&pid_6010\instance", out _, out _, out index));
        Assert.Equal(0, index);
        Assert.False(UsbLocation.ParseId(@"USB\ABC_0403&PID_6010\X", out _, out _, out _));
        Assert.False(UsbLocation.ParseId(@"USB\VID_0403&ABC_6010\X", out _, out _, out _));
        Assert.False(UsbLocation.Parse("Other#3.Hub_#4", out _, out _));
        Assert.False(UsbLocation.Parse("Port_#3.None#4", out _, out _));
        foreach (string bad in new[] { "", @"USB\VID_0403\X", @"PCI\VID_0403&PID_6010\X",
            @"USB\VID_04ZZ&PID_6010\X", @"USB\VID_0403&PID_6010&MI_ZZ\X", @"USB\VID_0403&PID_6010&AA_00\X" })
            Assert.False(UsbLocation.ParseId(bad, out _, out _, out _));
        Assert.True(UsbLocation.Parse("Port_#0003.Hub_#0004", out byte hub, out byte port));
        Assert.Equal(4, hub);
        Assert.Equal(3, port);
        foreach (string? bad in new[] { null, "", "A.B", "Port_#0.Hub_#4", "Port_#256.Hub_#4", "Port_#1.Hub_#0", "Port_#1.Hub_#999" })
            Assert.False(UsbLocation.Parse(bad, out _, out _));
    }

    [Fact]
    public void DescriptorBoundsAndMalformedSuffixes()
    {
        byte[] text = Encoding.Unicode.GetBytes("FactoryAIOT Pro\0");
        var random = new Random(2196010);
        for (int i = 0; i < 1024; i++)
        {
            byte[] raw = new byte[random.Next(0, 257)];
            random.NextBytes(raw);
            string? decoded = WinUsbIo.DecodeString(raw);
            if (decoded != null) Assert.All(decoded, ch => Assert.InRange((int)ch, 32, 126));
            byte[] full = [0, 3, .. text, .. raw];
            full[0] = (byte)Math.Min(254, full.Length & ~1);
            Assert.Equal("FactoryAIOT Pro", WinUsbIo.DecodeString(full));
        }
        Assert.Equal("A", WinUsbIo.DecodeString([4, 3, 65, 0, 66, 0]));
        Assert.Equal("~", WinUsbIo.DecodeString([4, 3, 126, 0]));
        Assert.Null(WinUsbIo.DecodeString([4, 3, 0, 0]));
        Assert.Null(WinUsbIo.DecodeString([4, 3, 65, 1]));
        Assert.Null(WinUsbIo.DecodeString([5, 3, 65, 0, 0]));
        Assert.Null(WinUsbIo.DecodeString([6, 3, 65, 0]));
        Assert.Null(WinUsbIo.DecodeString([4, 1, 65, 0]));
    }

    [Fact]
    public void SetupAndCompletionBoundaries()
    {
        Assert.Equal(8, Marshal.SizeOf<WinUsbIo.Setup>());
        Assert.Equal(6, Marshal.OffsetOf<WinUsbIo.Setup>("Length").ToInt32());
        Assert.Equal(0, WinUsbIo.Completion(0, 0, false).Value);
        Assert.Equal(4, WinUsbIo.Completion(4, 4, false).Value);
        Assert.Equal(2, WinUsbIo.Completion(4, 2, true).Value);
        Assert.Equal("winusb_length", WinUsbIo.Completion(4, 2, false).Error?.Code);
        Assert.Contains("2 of 4", WinUsbIo.Completion(4, 2, false).Error!.Message);
        Assert.True(WinUsbIo.Completion(4, 5, true).IsFailure);
    }
}
