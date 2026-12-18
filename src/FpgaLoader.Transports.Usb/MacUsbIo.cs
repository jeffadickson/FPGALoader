using System.Runtime.InteropServices;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Transports.Usb;

/// <summary>Experimental IOUSBInterfaceInterface190 binding. Slots include the four IUnknown entries in IOUSBLib.h.</summary>
internal sealed unsafe class MacUsbIo(nint handle,int number) : UnixUsbIo
{
    public override string BackendId => "iokit";
    private readonly Dictionary<byte,byte> pipes = [];
    private nint* Table => *(nint**)handle;
    private void Release() => ((delegate* unmanaged<nint,uint>)Table[3])(handle);
    private static CommandError Error(int status) => CommandError.Execution("iokit_io",$"IOKit returned 0x{status:X8}.");

    internal static CommandResult<IUsbEndpointIo> Open(nint ptr,int index)
    {
        var io = new MacUsbIo(ptr,index);
        int status = ((delegate* unmanaged<nint,int>)io.Table[8])(ptr);
        if (status == 0) return CommandResult<IUsbEndpointIo>.Ok(io);
        io.Release();
        return CommandResult<IUsbEndpointIo>.Fail(Error(status));
    }

    protected override void Close()
    {
        ((delegate* unmanaged<nint,int>)Table[9])(handle);
        Release();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Setup
    {
        public byte Type, Request;
        public ushort Value, Index, Length;
        public byte* Data;
        public uint Done, Idle, Deadline;
    }

    protected override CommandResult<int> Control(byte type, byte request, ushort value, ushort index, byte* data, ushort length, int timeout)
    {
        if (type == 1 && request == 11)
        {
            if (index != number || length != 0 || value > 255)
                return CommandResult<int>.Fail(CommandError.Validation("usb_alt","Invalid alternate interface."));
            pipes.Clear();
            return Result(((delegate* unmanaged<nint,byte,int>)Table[22])(handle,(byte)value),0);
        }
        Setup setup = new() { Type=type, Request=request, Value=value, Index=index, Length=length,
            Data=data, Idle=(uint)timeout, Deadline=(uint)timeout };
        int status = ((delegate* unmanaged<nint,byte,Setup*,int>)Table[37])(handle,0,&setup);
        return Result(status,setup.Done);
    }

    // Pipe references are one-based ordinals. Endpoint numbers can repeat across directions.
    internal static byte Address(byte direction,byte endpoint,byte type) =>
        type == 2 && direction <= 1 && endpoint is > 0 and <= 15 ? (byte)((direction << 7) | endpoint) : (byte)0;

    private CommandResult<byte> FindPipe(byte endpoint)
    {
        if (pipes.TryGetValue(endpoint,out var pipe)) return CommandResult<byte>.Ok(pipe);
        byte count;
        int status = ((delegate* unmanaged<nint,byte*,int>)Table[19])(handle,&count);
        if (status != 0) return CommandResult<byte>.Fail(Error(status));
        for (int i=1;i<=count;i++)
        {
            byte direction, ep, type, interval;
            ushort packet;
            status = ((delegate* unmanaged<nint,byte,byte*,byte*,byte*,ushort*,byte*,int>)Table[26])(
                handle,(byte)i,&direction,&ep,&type,&packet,&interval);
            if (status != 0) return CommandResult<byte>.Fail(Error(status));
            if (Address(direction,ep,type) == endpoint)
                return CommandResult<byte>.Ok(pipes[endpoint]=(byte)i);
        }
        return CommandResult<byte>.Fail(CommandError.Execution("iokit_pipe","Bulk endpoint unavailable."));
    }

    protected override CommandResult<int> Bulk(byte endpoint,byte* data,int length,int timeout)
    {
        var pipe = FindPipe(endpoint);
        if (pipe.IsFailure) return CommandResult<int>.Fail(pipe.Error!);
        uint size=(uint)length, ms=(uint)timeout;
        int status = endpoint >= 128
            ? ((delegate* unmanaged<nint,byte,byte*,uint*,uint,uint,int>)Table[39])(handle,pipe.Value,data,&size,ms,ms)
            : ((delegate* unmanaged<nint,byte,byte*,uint,uint,uint,int>)Table[40])(handle,pipe.Value,data,size,ms,ms);
        return Result(status,size);
    }

    private static CommandResult<int> Result(int status,uint size) => status == 0
        ? CommandResult<int>.Ok((int)size) : CommandResult<int>.Fail(Error(status));
}
