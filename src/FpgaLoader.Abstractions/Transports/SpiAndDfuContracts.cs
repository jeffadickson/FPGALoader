using FpgaLoader.Abstractions.Commands;

namespace FpgaLoader.Abstractions.Transports;

/// <summary>SPI transfer width mode.</summary>
public enum SpiTransferMode
{
    /// <summary>Standard 1-bit MOSI/MISO full-duplex SPI.</summary>
    Single = 1,
    /// <summary>Dual SPI (2-bit half-duplex).</summary>
    Dual = 2,
    /// <summary>Quad SPI (4-bit half-duplex).</summary>
    Quad = 4,
}

/// <summary>Abstract SPI master transport (direct hardware SPI or JTAG-bridged spiOverJtag).</summary>
public interface ISpiTransport : IAsyncDisposable
{
    /// <summary>Adapter capabilities of the underlying transport.</summary>
    AdapterCapabilities Capabilities { get; }

    /// <summary>Sets SPI SCK frequency ceiling in Hz.</summary>
    ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken);

    /// <summary>Executes one chip-select-framed SPI transaction: transmits <paramref name="tx"/> and reads <paramref name="rxLen"/> bytes.</summary>
    ValueTask<CommandResult<byte[]>> TransferAsync(
        ReadOnlyMemory<byte> tx,
        int rxLen,
        SpiTransferMode mode = SpiTransferMode.Single,
        CancellationToken cancellationToken = default);
}

/// <summary>USB Device Firmware Upgrade (DFU 1.1) status descriptor.</summary>
public sealed record DfuStatus(byte Status, int PollTimeoutMs, byte State);

/// <summary>Abstract USB DFU 1.1 transport.</summary>
public interface IDfuTransport : IAsyncDisposable
{
    /// <summary>Downloads a firmware/bitstream payload to the selected DFU alternate setting.</summary>
    ValueTask<CommandResult<Unit>> DownloadAsync(
        byte altSetting,
        ReadOnlyMemory<byte> payload,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Reads current DFU status.</summary>
    ValueTask<CommandResult<DfuStatus>> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Triggers DFU manifest/detach reset.</summary>
    ValueTask<CommandResult<Unit>> DetachAsync(CancellationToken cancellationToken);
}

/// <summary>Enumerated USB programmer or DFU device metadata.</summary>
public sealed record UsbDeviceInfo(
    ushort VendorId,
    ushort ProductId,
    byte BusNumber,
    byte DeviceAddress,
    string? Manufacturer,
    string? Product,
    string? SerialNumber,
    string? MatchedCableId)
{
    /// <summary>Discovery backend. WinUSB location fields denote Windows hub and port.</summary>
    public string Backend { get; init; } = "simulated";
}
