using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Transports.Usb;

/// <summary>Testable abstraction over USB control and bulk endpoint transfers (FPL-008).</summary>
public interface IUsbEndpointIo : IAsyncDisposable
{
    /// <summary>Identity of the acquired driver, independent of the selection strategy.</summary>
    string BackendId => "usb";

    /// <summary>True when this adapter owns TCK and cannot enforce a requested divisor.</summary>
    bool AdapterManagedJtagClock => false;

    /// <summary>Executes a USB control transfer (requestType, request, value, index, buffer).</summary>
    ValueTask<CommandResult<int>> ControlTransferAsync(
        byte requestType,
        byte request,
        ushort value,
        ushort index,
        Memory<byte> data,
        int timeoutMs,
        CancellationToken cancellationToken);

    /// <summary>Writes bulk bytes to the specified OUT endpoint.</summary>
    ValueTask<CommandResult<int>> BulkWriteAsync(
        byte endpointOut,
        ReadOnlyMemory<byte> data,
        int timeoutMs,
        CancellationToken cancellationToken);

    /// <summary>Reads bulk bytes from the specified IN endpoint.</summary>
    ValueTask<CommandResult<byte[]>> BulkReadAsync(
        byte endpointIn,
        int maxBytes,
        int timeoutMs,
        CancellationToken cancellationToken);
}

/// <summary>Testable abstraction over HID report I/O (used by CMSIS-DAP v1).</summary>
public interface IHidReportIo : IAsyncDisposable
{
    /// <summary>Maximum HID packet size in bytes.</summary>
    int PacketSize { get; }

    /// <summary>Writes one HID output report and reads the corresponding input report.</summary>
    ValueTask<CommandResult<byte[]>> ExchangeReportAsync(
        ReadOnlyMemory<byte> outputReport,
        int timeoutMs,
        CancellationToken cancellationToken);
}
