using FpgaLoader.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Host.Tests;

/// <summary>FPL-019, FPL-021 through FPL-023. No physical USB paths.</summary>
public sealed class UsbBackendTests
{
    private sealed class Driver(string id, CommandError error) : IUsbBackend
    {
        public string Id => id;
        public int Calls;
        public UsbOpenRequest? Last;
        public CommandResult<IReadOnlyList<UsbDeviceInfo>> Scan(HardwareCatalog catalog)
        {
            Calls++;
            return CommandResult<IReadOnlyList<UsbDeviceInfo>>.Fail(error);
        }
        public CommandResult<IUsbEndpointIo> Open(UsbOpenRequest request)
        {
            Last = request;
            Calls++;
            return CommandResult<IUsbEndpointIo>.Fail(error);
        }
    }

    private static readonly UsbOpenRequest Request = new(0x403,0x6010,0,"serial",2,3);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" AuTo ")]
    public void DiscoveryOnlyFallback(string? mode)
    {
        var native = new Driver("winusb",new(UsbBackends.Unavailable,"PnP"));
        var portable = new Driver("libusb",new("libusb_missing","DLL"));
        var driver = UsbBackends.Select(native,mode,portable);
        Assert.Equal("winusb",driver.Id);
        Assert.Same(portable,UsbBackends.Select(null,mode,portable));
        var error = driver.Open(Request).Error!;
        Assert.Equal("usb_unavailable",error.Code);
        Assert.Contains("PnP",error.Message);
        Assert.Contains("DLL",error.Message);
        Assert.Same(Request,portable.Last);
        Assert.Equal("usb_unavailable",driver.Scan(HardwareCatalog.Default).Error?.Code);
        Assert.Equal(2,portable.Calls);
        Assert.Same(native,UsbBackends.Select(native,"WINUSB",portable));
        Assert.Same(portable,UsbBackends.Select(native,"libusb",portable));
        var unsupported = UsbBackends.Select(null,"winusb",portable).Open(Request).Error!;
        Assert.Equal("usb_backend",unsupported.Code);
        Assert.Contains("Windows",unsupported.Message);
        Assert.Contains("winusb",UsbBackends.Select(native,"bad",portable).Open(Request).Error!.Message);
        var busy = new CommandError("busy","Already claimed");
        Assert.Same(busy,UsbBackends.WithFallback(native,new Driver("alternate",busy)).Open(Request).Error);
        Assert.Equal("usb_backend",UsbBackends.Select(native,"bad",portable).Scan(HardwareCatalog.Default).Error?.Code);
    }

    [Theory]
    [InlineData("ambiguous_usb_device")]
    [InlineData("usb_device_not_found")]
    [InlineData("usb_serial_unreadable")]
    [InlineData("winusb_io_failed")]
    [InlineData(UsbBackends.Unavailable,true)]
    public void Terminal(string code,bool unknown=false)
    {
        var error = new CommandError(code,"stop",OutcomeUnknown:unknown,Recovery:unknown ? new("open",null,null,null,"Inspect device") : null);
        var other = new Driver("libusb",error);
        var backend = UsbBackends.WithFallback(new Driver("native",error),other);
        Assert.Same(error,backend.Open(Request).Error);
        Assert.Same(error,backend.Scan(HardwareCatalog.Default).Error);
        Assert.Equal(0,other.Calls);
    }

    [Fact]
    public async Task HostUsesInjectedDriver()
    {
        var driver = new Driver("custom",new("custom_failure","test"));
        var registry = new ProgrammerService(usbBackend:driver).Registry;
        var scan = await registry.ExecuteAsync<UsbScanRequest,UsbDeviceInfo[]>("usb.scan",new(),default);
        Assert.Equal("custom_failure",scan.Error?.Code);
        var connection = new AdapterConnectionOptions(CableId:"ft2232",InterfaceChannel:"A",Serial:"serial",BusNumber:2,DeviceAddress:3);
        var detect = await registry.ExecuteAsync<DetectRequest,DetectResponse>("chain.detect",new(connection,IncludeFlash:false),default);
        Assert.True(detect.IsFailure);
        Assert.Equal(Request,driver.Last);
    }

    [Fact]
    public void PipeAddressFuzz()
    {
        Assert.Equal(0,MacUsbIo.Address(1,0,2));
        Assert.Equal(0x8f,MacUsbIo.Address(1,15,2));
        Assert.Equal(0,MacUsbIo.Address(0,16,2));
        var random = new Random(12172026);
        for (int i=0;i<4096;i++)
        {
            byte dir=(byte)random.Next(4), ep=(byte)random.Next(256), type=(byte)random.Next(4);
            int expected = type == 2 && dir < 2 && ep >= 1 && ep < 16 ? ep + 128*dir : 0;
            Assert.Equal(expected,MacUsbIo.Address(dir,ep,type));
        }
    }

    [Fact]
    public void LinuxDescriptorsAndClaimFailure()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(0xc0185500u,LinuxUsbIo.ControlCode);
            Assert.Equal(0xc0185502u,LinuxUsbIo.BulkCode);
        }
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var device = root.CreateSubdirectory("2-1");
            var child = device.CreateSubdirectory("2-1:1.0");
            File.WriteAllText(Path.Combine(child.FullName,"bInterfaceNumber"),"00");
            foreach (var (key,value) in new[] { ("idVendor","0403"),("idProduct","6010"),("busnum","2"),("devnum","3"),("serial","serial\n") })
                File.WriteAllText(Path.Combine(device.FullName,key),value);
            var driver = new LinuxUsb(root.FullName,root.FullName);
            Assert.Equal("serial",Assert.Single(driver.Scan(HardwareCatalog.Default).Value!).SerialNumber);
            Assert.Equal("usb_device_not_found",driver.Open(Request with { Serial="other" }).Error?.Code);
            var file = Path.Combine(root.CreateSubdirectory("002").FullName,"003");
            File.WriteAllBytes(file,[18]);
            Assert.Equal("usb_changed",driver.Open(Request).Error?.Code);
            File.WriteAllBytes(file,[18,1,0,0,0,0,0,0,3,4,16,96,0,0,0,0,0,0]);
            Assert.Equal("usbfs_io",driver.Open(Request).Error?.Code);
            File.WriteAllText(Path.Combine(device.FullName,"devnum"),"256");
            Assert.Empty(driver.Enumerate());
        }
        finally { root.Delete(true); }
    }
}
