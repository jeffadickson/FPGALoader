using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Abstractions.Devices;

/// <summary>Descriptor for a known programmer cable/probe in the catalog.</summary>
public sealed record CableDescriptor(
    string Id,
    string DisplayName,
    string DriverKind,
    ushort? VendorId,
    ushort? ProductId,
    string? DefaultInterface,
    uint DefaultClockHz,
    uint MaxClockHz,
    bool SupportsJtag,
    bool SupportsSpi,
    bool SupportsDfu,
    string? DefaultPins,
    QualificationLevel Qualification,
    byte? MpsseLowVal = null,
    byte? MpsseLowDir = null,
    byte? MpsseHighVal = null,
    byte? MpsseHighDir = null);

/// <summary>Descriptor for a known FPGA/CPLD/PROM device in the catalog.</summary>
public sealed record PartDescriptor(
    string Id,
    string DisplayName,
    string Family,
    uint IdCode,
    uint IdCodeMask,
    int IrWidth,
    DeviceCapabilities Capabilities,
    string? DefaultBridgeName,
    QualificationLevel Qualification,
    string? Manufacturer = null,
    string? Model = null);

/// <summary>Descriptor for a known development board in the catalog.</summary>
public sealed record BoardDescriptor(
    string Id,
    string DisplayName,
    string? PartId,
    string? CableId,
    string? CableInterface,
    uint? DefaultClockHz,
    string? FlashMode,
    bool HasExternalFlash,
    QualificationLevel Qualification,
    string? FpgaPartPackage = null,
    string? Manufacturer = null,
    string Mode = "jtag",
    string FlashType = "spi",
    ushort ResetPin = 0,
    ushort DonePin = 0,
    ushort OePin = 0,
    ushort? DfuVid = null,
    ushort? DfuPid = null,
    short? DfuAltSetting = null);

/// <summary>Catalog quirk overlay for SPI NOR flash chips complementing JESD216 SFDP.</summary>
public sealed record FlashQuirkDescriptor(
    byte ManufacturerId,
    ushort? MemoryTypeAndCapacity,
    string VendorName,
    string? ModelName,
    long? OverrideSizeBytes,
    int? PageSizeBytes,
    int? SectorSizeBytes,
    bool RequiresGlobalBlockUnlock,
    bool Supports4ByteAddressing,
    byte? QuadEnableMode);

/// <summary>Device status snapshot read from JTAG status/register commands.</summary>
public sealed record DeviceStatus(
    uint IdCode,
    uint RawStatus,
    bool ConfiguredDone,
    bool CrcError,
    string Summary);

/// <summary>Volatile load or preview. Gowin Verified requires the declared USERCODE and a fresh DONE transition.</summary>
public sealed record SramLoadReceipt(
    string PartId,
    uint? IdCode,
    long BytesTransferred,
    string PayloadSha256,
    uint? StatusRegister,
    bool Verified,
    bool DryRun = false,
    long? PlannedBytes = null)
{
    /// <summary>Gowin marker read after loading, when the input requested comparison.</summary>
    public uint? ObservedUserCode { get; init; }
}

/// <summary>Bridge selection configuration for JTAG-to-SPI/BPI flash access.</summary>
public sealed record BridgeSelection(
    string? CustomBridgePath,
    bool SkipLoadBridge,
    int TargetFlashIndex = 0);

/// <summary>Common contract implemented by all FPGA family drivers.</summary>
public interface IFpgaDevice
{
    /// <summary>Resolved catalog descriptor for the target part.</summary>
    PartDescriptor Part { get; }

    /// <summary>Verification maturity level of this driver.</summary>
    QualificationLevel Qualification { get; }

    /// <summary>Bitmask of operations supported by this target.</summary>
    DeviceCapabilities Capabilities { get; }

    /// <summary>Reads IDCODE and configuration status without mutating state.</summary>
    ValueTask<CommandResult<DeviceStatus>> ReadStatusAsync(CancellationToken cancellationToken);

    /// <summary>Issues a configuration reload or TAP reset pulse.</summary>
    ValueTask<CommandResult<Unit>> ResetAsync(CancellationToken cancellationToken);
}

/// <summary>Capability trait for volatile SRAM configuration.</summary>
public interface ISramProgrammable : IFpgaDevice
{
    /// <summary>Loads volatile SRAM bitstream bytes and verifies completion.</summary>
    ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Loads volatile SRAM bitstream bytes with explicit input bit-order metadata.</summary>
    ValueTask<CommandResult<SramLoadReceipt>> LoadSramAsync(
        ReadOnlyMemory<byte> bitstreamBytes,
        bool isMsbFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadSramAsync(bitstreamBytes, progress, cancellationToken);
}

/// <summary>Capability trait for opening an <see cref="ISpiTransport"/> tunneled through JTAG.</summary>
public interface ISpiBridgeProvider : IFpgaDevice
{
    /// <summary>Loads a bridge if required and returns an <see cref="ISpiTransport"/> targeting external flash.</summary>
    ValueTask<CommandResult<ISpiTransport>> OpenSpiBridgeAsync(
        BridgeSelection selection,
        ReadOnlyMemory<byte>? bridgeBitstream,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>Capability trait for internal device flash (CFM, Gowin internal flash, MachXO).</summary>
public interface IInternalFlashProgrammable : IFpgaDevice
{
    /// <summary>Writes and verifies an image into internal non-volatile memory.</summary>
    ValueTask<CommandResult<Unit>> WriteInternalFlashAsync(
        ReadOnlyMemory<byte> payload,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>Capability trait for parallel NOR BPI flash over JTAG.</summary>
public interface IBpiBridgeProvider : IFpgaDevice
{
    /// <summary>Probes CFI geometry of attached BPI flash.</summary>
    ValueTask<CommandResult<string>> ProbeBpiInfoAsync(CancellationToken cancellationToken);
}

/// <summary>Capability trait for reading a device's unique factory DNA identifier.</summary>
public interface IDnaReadable : IFpgaDevice
{
    /// <summary>Reads device DNA as a hex string.</summary>
    ValueTask<CommandResult<string>> ReadDnaAsync(CancellationToken cancellationToken);
}

/// <summary>Capability trait for reading named device configuration/status registers.</summary>
public interface IRegisterReadable : IFpgaDevice
{
    /// <summary>Reads a named register (e.g., <c>stat</c>, <c>conf</c>, <c>idcode</c>).</summary>
    ValueTask<CommandResult<uint>> ReadRegisterAsync(string registerName, CancellationToken cancellationToken);
}

/// <summary>Capability trait for irreversible OTP / NVCM / eFuse programming.</summary>
public interface IOtpProgrammable : IFpgaDevice
{
    /// <summary>Programs irreversible OTP/eFuse/NVCM fuses after explicit confirmation.</summary>
    ValueTask<CommandResult<Unit>> ProgramOtpAsync(
        ReadOnlyMemory<byte> payload,
        string confirmationToken,
        CancellationToken cancellationToken);
}
