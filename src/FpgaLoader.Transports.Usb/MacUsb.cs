using System.Runtime.InteropServices;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>Experimental macOS Adapter. Registry IDs let us release every iterator object before acquisition.</summary>
internal sealed unsafe partial class MacUsb : UnixUsb
{
    public override string Id => "iokit";
    private const string Kit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;

    [LibraryImport(Kit, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint IOServiceMatching(string name);
    [LibraryImport(Kit)] private static partial int IOServiceGetMatchingServices(uint port,nint matching,out uint iterator);
    [LibraryImport(Kit)] private static partial uint IOIteratorNext(uint iterator);
    [LibraryImport(Kit)] private static partial int IOObjectRelease(uint obj);
    [LibraryImport(Kit)] private static partial int IORegistryEntryGetRegistryEntryID(uint obj,out ulong id);
    [LibraryImport(Kit)] private static partial nint IORegistryEntryIDMatching(ulong id);
    [LibraryImport(Kit)] private static partial uint IOServiceGetMatchingService(uint port,nint matching);
    [LibraryImport(Kit, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint IORegistryEntrySearchCFProperty(uint obj,string plane,nint key,nint allocator,uint options);
    [LibraryImport(Kit)] private static partial int IOCreatePlugInInterfaceForService(uint service,nint client,nint type,out nint plugin,out int score);
    [LibraryImport(Kit)] private static partial int IODestroyPlugInInterface(nint plugin);
    [LibraryImport(CF, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator,string text,uint encoding);
    [LibraryImport(CF)] private static partial nint CFUUIDCreateFromString(nint allocator,nint text);
    [LibraryImport(CF)] private static partial void CFRelease(nint obj);
    [LibraryImport(CF)] private static partial nuint CFGetTypeID(nint obj);
    [LibraryImport(CF)] private static partial nuint CFNumberGetTypeID();
    [LibraryImport(CF)] private static partial nuint CFStringGetTypeID();
    [LibraryImport(CF)] private static partial byte CFNumberGetValue(nint obj,nint type,out long value);
    [LibraryImport(CF)] private static partial byte CFStringGetCString(nint obj,byte* buffer,nint length,uint encoding);

    private static object? Property(uint service,string name)
    {
        var key = CFStringCreateWithCString(0,name,Utf8);
        if (key == 0) return null;
        // Interface descriptors live on the service, device descriptors on its parent.
        var obj = IORegistryEntrySearchCFProperty(service,"IOService",key,0,3);
        CFRelease(key);
        if (obj == 0) return null;
        try
        {
            var type = CFGetTypeID(obj);
            if (type == CFNumberGetTypeID() && CFNumberGetValue(obj,4,out long value) != 0) return value;
            byte* buffer = stackalloc byte[1024];
            return type == CFStringGetTypeID() && CFStringGetCString(obj,buffer,1024,Utf8) != 0
                ? Marshal.PtrToStringUTF8((nint)buffer) : null;
        }
        finally { CFRelease(obj); }
    }

    internal override IEnumerable<Probe> Enumerate()
    {
        var results = new List<Probe>();
        var matching = IOServiceMatching("IOUSBHostInterface");
        if (matching == 0 || IOServiceGetMatchingServices(0,matching,out var iterator) != 0)
            throw new IOException("Cannot enumerate IOUSBHostInterface services.");
        try
        {
            while (IOIteratorNext(iterator) is uint service && service != 0)
            {
                try
                {
                    if (Property(service,"idVendor") is not long vid || Property(service,"idProduct") is not long pid ||
                        Property(service,"bInterfaceNumber") is not long index || Property(service,"locationID") is not long location ||
                        Property(service,"USB Address") is not long address || IORegistryEntryGetRegistryEntryID(service,out var id) != 0) continue;
                    var info = new UsbDeviceInfo((ushort)vid,(ushort)pid,(byte)(location >> 24),(byte)address,
                        Property(service,"USB Vendor Name") as string,Property(service,"USB Product Name") as string,
                        Property(service,"USB Serial Number") as string,null) { Backend = Id };
                    results.Add(new(info,(int)index,()=>Acquire(id,(int)index)));
                }
                finally { IOObjectRelease(service); }
            }
        }
        finally { IOObjectRelease(iterator); }
        return results;
    }

    private static nint Uuid(string value)
    {
        var text = CFStringCreateWithCString(0,value,Utf8);
        if (text == 0) return 0;
        try { return CFUUIDCreateFromString(0,text); }
        finally { CFRelease(text); }
    }

    // CFUUIDBytes is passed by value in network byte order, unlike a Windows GUID.
    [StructLayout(LayoutKind.Sequential)]
    private struct Bytes { public ulong First, Second; }

    private static CommandResult<IUsbEndpointIo> Acquire(ulong id,int index)
    {
        var match = IORegistryEntryIDMatching(id);
        uint service = match == 0 ? 0 : IOServiceGetMatchingService(0,match);
        if (service == 0) return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("usb_changed","Interface disappeared."));
        nint client = 0, type = 0, plugin = 0;
        try
        {
            client = Uuid("2D9786C6-9EF3-11D4-AD51-000A27052861");
            type = Uuid("C244E858-109C-11D4-91D4-0050E4C6426F");
            if (client == 0 || type == 0 || IOCreatePlugInInterfaceForService(service,client,type,out plugin,out _) != 0 || plugin == 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("iokit_plugin","Cannot create USB interface plugin."));
            var uuid = MemoryMarshal.Read<Bytes>(new Guid("8FDB8455-74A6-11D6-97B1-003065D3608E").ToByteArray(bigEndian:true));
            nint handle = 0;
            var query = (delegate* unmanaged<nint,Bytes,nint*,int>)(*(nint**)plugin)[1];
            int status = query(plugin,uuid,&handle);
            if (status != 0 || handle == 0)
                return CommandResult<IUsbEndpointIo>.Fail(CommandError.Execution("iokit_query",$"Interface query failed ({status:X8})."));
            return MacUsbIo.Open(handle,index);
        }
        finally
        {
            if (plugin != 0) IODestroyPlugInInterface(plugin);
            if (client != 0) CFRelease(client);
            if (type != 0) CFRelease(type);
            IOObjectRelease(service);
        }
    }
}
