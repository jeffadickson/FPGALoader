using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>Read sysfs descriptors without claiming devices. Only Open touches usbfs.</summary>
internal sealed class LinuxUsb(string sys = "/sys/bus/usb/devices", string dev = "/dev/bus/usb") : UnixUsb
{
    public override string Id => "usbfs";

    private static string? Attribute(string path, string name)
    {
        try { return File.ReadAllText(Path.Combine(path, name)).TrimEnd('\n','\r').Split('\0')[0]; }
        catch (FileNotFoundException) { return null; }
    }

    internal override IEnumerable<Probe> Enumerate()
    {
        foreach (var path in Directory.EnumerateDirectories(sys))
        {
            var name = Path.GetFileName(path);
            if (name.Contains(':') || !ushort.TryParse(Attribute(path,"idVendor"), System.Globalization.NumberStyles.HexNumber, null, out var vid)
                || !ushort.TryParse(Attribute(path,"idProduct"), System.Globalization.NumberStyles.HexNumber, null, out var pid)
                || !byte.TryParse(Attribute(path,"busnum"), out var bus) || !byte.TryParse(Attribute(path,"devnum"), out var address)) continue;
            var info = new UsbDeviceInfo(vid,pid,bus,address,Attribute(path,"manufacturer"),Attribute(path,"product"),
                Attribute(path,"serial"),null) { Backend = Id };
            foreach (var child in Directory.EnumerateDirectories(path, name + ":*"))
            {
                if (!byte.TryParse(Attribute(child,"bInterfaceNumber"), System.Globalization.NumberStyles.HexNumber, null, out var number)) continue;
                yield return new(info, number, () => LinuxUsbIo.Claim(Path.Combine(dev,$"{bus:D3}",$"{address:D3}"), info, number));
            }
        }
    }
}

/// <summary>Linux usbdevice_fs.h, asm-generic ioctl layout. Never detach a kernel driver.</summary>
internal sealed unsafe partial class LinuxUsbIo(SafeFileHandle file, uint number) : UnixUsbIo
{
    public override string BackendId => "usbfs";
    // Read from the newly opened character device without requiring seek support.
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(SafeFileHandle file, byte* data, nuint count);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(SafeFileHandle file, nuint code, void* arg);

    [StructLayout(LayoutKind.Sequential)]
    private struct Setup { public byte Type, Request; public ushort Value, Index, Length; public uint Timeout; public byte* Data; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Packet { public uint Endpoint, Length, Timeout; public byte* Data; }
    internal static uint ControlCode => 0xc0005500u | ((uint)sizeof(Setup) << 16);
    internal static uint BulkCode => 0xc0005502u | ((uint)sizeof(Packet) << 16);

    private static CommandError Failure(string action) =>
        CommandError.Execution("usbfs_io", $"{action} failed with errno {Marshal.GetLastPInvokeError()}.");

    internal static CommandResult<IUsbEndpointIo> Claim(string path, UsbDeviceInfo info, uint index)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not
            (Architecture.X64 or Architecture.X86 or Architecture.Arm or Architecture.Arm64))
            return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution(UsbBackends.Unavailable,"Unsupported usbfs ABI."));
        SafeFileHandle? handle = File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
        try
        {
            // Addresses can be recycled between sysfs enumeration and open.
            byte* buffer = stackalloc byte[18];
            var descriptor = new ReadOnlySpan<byte>(buffer,18);
            if (Read(handle,buffer,18) != 18 || descriptor[0] != 18 || descriptor[1] != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(descriptor[8..]) != info.VendorId ||
                BinaryPrimitives.ReadUInt16LittleEndian(descriptor[10..]) != info.ProductId)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_changed","USB descriptor changed."));
            if (Ioctl(handle,0x8004550f,&index) < 0)
                return CommandResult<IUsbEndpointIo>.Fail(Failure("Claim interface (check permissions and driver ownership)"));
            var io = new LinuxUsbIo(handle,index);
            handle = null;
            return CommandResult<IUsbEndpointIo>.Ok(io);
        }
        finally { handle?.Dispose(); }
    }

    protected override void Close()
    {
        uint index = number;
        try { Ioctl(file,0x80045510,&index); }
        finally { file.Dispose(); }
    }

    protected override CommandResult<int> Control(byte type, byte request, ushort value, ushort index, byte* data, ushort length, int timeout)
    {
        // SET_INTERFACE must also update the kernel's endpoint state.
        if (type == 1 && request == 11)
        {
            if (index != number || length != 0 || value > 255)
                return CommandResult<int>.Fail(CommandError.Validation("usb_alt","Invalid alternate interface."));
            uint* alt = stackalloc uint[2] { index,value };
            return Result(Ioctl(file,0x80085504,alt));
        }
        Setup setup = new() { Type=type,Request=request,Value=value,Index=index,Length=length,Timeout=(uint)timeout,Data=data };
        return Result(Ioctl(file,ControlCode,&setup));
    }

    protected override CommandResult<int> Bulk(byte endpoint, byte* data, int length, int timeout)
    {
        Packet packet = new() { Endpoint=endpoint,Length=(uint)length,Timeout=(uint)timeout,Data=data };
        return Result(Ioctl(file,BulkCode,&packet));
    }

    private static CommandResult<int> Result(int count) => count < 0
        ? CommandResult<int>.Fail(Failure("Transfer")) : CommandResult<int>.Ok(count);
}
