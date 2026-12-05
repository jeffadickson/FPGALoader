namespace FpgaLoader.Abstractions;

/// <summary>Explicit verification maturity level for a device family, transport, or board profile (FPL-010).</summary>
public enum QualificationLevel
{
    /// <summary>Behavior implemented from public documentation; not yet hardware-verified.</summary>
    Experimental = 0,

    /// <summary>Verified against deterministic behavioral/RTL simulation fixtures.</summary>
    Simulated = 1,

    /// <summary>Verified against reference logical traces and protocol models.</summary>
    ModelVerified = 2,

    /// <summary>Verified on physical bench hardware with recorded evidence.</summary>
    BenchQualified = 3,
}

/// <summary>Bitmask of operations supported by an FPGA device driver.</summary>
[Flags]
public enum DeviceCapabilities
{
    /// <summary>No capabilities.</summary>
    None = 0,

    /// <summary>Volatile SRAM bitstream configuration.</summary>
    SramLoad = 1 << 0,

    /// <summary>External SPI NOR flash via JTAG bridge or passthrough.</summary>
    ExternalSpiFlash = 1 << 1,

    /// <summary>Direct SPI programming without JTAG.</summary>
    DirectSpiFlash = 1 << 2,

    /// <summary>Internal device configuration flash (CFM, Gowin internal, MachXO).</summary>
    InternalFlash = 1 << 3,

    /// <summary>User flash memory (UFM / Gowin user flash).</summary>
    UserFlash = 1 << 4,

    /// <summary>Embedded MCU firmware flash (e.g., Gowin GW1NSR).</summary>
    McuFirmware = 1 << 5,

    /// <summary>Parallel NOR BPI flash via JTAG bridge.</summary>
    BpiFlash = 1 << 6,

    /// <summary>USB Device Firmware Upgrade (DFU 1.1).</summary>
    Dfu = 1 << 7,

    /// <summary>Unique Device DNA readback.</summary>
    ReadDna = 1 << 8,

    /// <summary>Configuration/status register readback.</summary>
    ReadRegister = 1 << 9,

    /// <summary>Irreversible NVCM, eFuse, or OTP programming.</summary>
    OtpFuse = 1 << 10,

    /// <summary>Target reset / reload pulse.</summary>
    Reset = 1 << 11,
}

/// <summary>Describes the transport protocols and limits supported by an adapter instance.</summary>
public sealed record AdapterCapabilities(
    string AdapterName,
    string TransportKind,
    bool SupportsJtag,
    bool SupportsDirectSpi,
    bool SupportsDfu,
    bool SupportsBatchedScans,
    uint MinClockHz,
    uint MaxClockHz,
    QualificationLevel Qualification);

/// <summary>High-level progress phase reported during programming or memory operations.</summary>
public enum OperationPhase
{
    /// <summary>Validating input and resolving catalog profiles.</summary>
    Validating = 0,

    /// <summary>Connecting and checking target IDCODE / JEDEC identity.</summary>
    Connecting = 1,

    /// <summary>Loading a JTAG-to-SPI/BPI bridge bitstream into SRAM.</summary>
    LoadingBridge = 2,

    /// <summary>Erasing flash sectors or bulk chip.</summary>
    Erasing = 3,

    /// <summary>Writing bitstream or firmware payload.</summary>
    Writing = 4,

    /// <summary>Reading back and verifying written data.</summary>
    Verifying = 5,

    /// <summary>Reading back flash contents.</summary>
    Dumping = 6,

    /// <summary>Resetting / reloading target FPGA.</summary>
    Resetting = 7,
}

/// <summary>Structured progress notification safe for CLI bars, GUI, and MCP notifications.</summary>
public sealed record ProgrammingProgress(
    OperationPhase Phase,
    long BytesCompleted,
    long BytesTotal,
    string Message)
{
    /// <summary>Completion percentage in [0, 100].</summary>
    public double Percent => BytesTotal <= 0 ? 0.0 : Math.Clamp(100.0 * BytesCompleted / BytesTotal, 0.0, 100.0);
}
