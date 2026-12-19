using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;

namespace FpgaLoader.Commands;

/// <summary>Adapter and target selection options shared across CLI, compat CLI, JSON, and MCP.</summary>
public sealed record AdapterConnectionOptions(
    string? BoardId = null,
    string? CableId = null,
    string? PartId = null,
    uint? FrequencyHz = null,
    ushort? VendorId = null,
    ushort? ProductId = null,
    string? Serial = null,
    string? InterfaceChannel = null,
    byte? BusNumber = null,
    byte? DeviceAddress = null,
    int? IndexChain = null,
    IReadOnlyList<string>? MiscDevices = null,
    string? Pins = null,
    bool InvertReadEdge = false,
    string? LegacyLibFtdiPath = null,
    string? RemoteIp = null,
    int? RemotePort = null,
    bool UseXvc = false,
    bool UseDfu = false,
    byte? DfuAltSetting = null,
    bool Simulate = false,
    string? TracePath = null,
    string? CatalogOverlayPath = null,
    bool GowinMode011 = false);

/// <summary>Immutable preflight plan produced by two-phase validation prior to opening hardware (FPL-002).</summary>
public sealed record ProgrammingPlan(
    string Operation,
    AuthorizationTier RequiredTier,
    string AdapterKey,
    CableDescriptor Cable,
    PartDescriptor? Part,
    BoardDescriptor? Board,
    uint? EffectiveClockHz,
    string? ImageFormatName,
    long? PayloadBytes,
    string? PayloadSha256,
    long? FlashOffset,
    bool VerifyAfterWrite,
    bool BulkErase,
    QualificationLevel Qualification,
    string Summary)
{
    /// <summary>Family, operation and actual backend used to evaluate support.</summary>
    public string Profile { get; init; } = "";

    /// <summary>Explicit caller ceiling. Physical FTDI clock support is checked only after USB selection.</summary>
    public uint? RequestedClockHz { get; init; }
}

/// <summary>Request for <c>catalog.list</c>.</summary>
public sealed record CatalogListRequest(string Kind = "all", string? CatalogOverlayPath = null);

/// <summary>Response for <c>catalog.list</c>.</summary>
public sealed record CatalogListResponse(
    IReadOnlyList<BoardDescriptor> Boards,
    IReadOnlyList<CableDescriptor> Cables,
    IReadOnlyList<PartDescriptor> Parts);

/// <summary>Request for <c>usb.scan</c>.</summary>
public sealed record UsbScanRequest(bool Simulate = false, string? CatalogOverlayPath = null);

/// <summary>Report for <c>doctor.check</c>.</summary>
public sealed record DoctorReport(
    string AdapterKey,
    AdapterCapabilities Capabilities,
    IReadOnlyList<DiscoveredTap> Chain,
    string Summary);

/// <summary>Request for <c>image.inspect</c>.</summary>
public sealed record ImageInspectRequest(string ImagePath, string? FileType = null);

/// <summary>Response for <c>image.inspect</c>.</summary>
public sealed record ImageInspectResponse(
    ImageFormat Format,
    string? TargetPartHint,
    uint? ExpectedIdCode,
    long TotalBytes,
    int SegmentCount,
    string Sha256,
    ushort? Checksum16,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Request for <c>plan.compile</c> / <c>--dry-run</c>.</summary>
public sealed record PlanCompileRequest(
    string Operation,
    AdapterConnectionOptions Connection,
    string? ImagePath = null,
    string? FileType = null,
    long FlashOffset = 0,
    bool BulkErase = false,
    bool Verify = false,
    bool ExternalFlash = false,
    string? ExpectedSha256 = null,
    bool UnprotectFirst = false,
    string TargetFlash = "primary",
    string? BridgePath = null,
    bool SkipLoadBridge = false,
    bool SkipReset = false);

/// <summary>Request for <c>chain.detect</c>.</summary>
public sealed record DetectRequest(AdapterConnectionOptions Connection, bool IncludeFlash = false);

/// <summary>Response for <c>chain.detect</c>.</summary>
public sealed record DetectResponse(
    IReadOnlyList<DiscoveredTap> Taps,
    IReadOnlyList<string> MatchedParts,
    SpiFlashGeometry? Flash);

/// <summary>Request for <c>sram.load</c>.</summary>
public sealed record SramLoadRequest(
    AdapterConnectionOptions Connection,
    string ImagePath,
    string? FileType = null,
    bool DryRun = false,
    bool SkipReset = false,
    string? ExpectedSha256 = null);

/// <summary>Request for <c>flash.write</c>.</summary>
public sealed record FlashWriteRequest(
    AdapterConnectionOptions Connection,
    string ImagePath,
    string? FileType = null,
    long Offset = 0,
    bool Verify = false,
    bool BulkErase = false,
    bool UnprotectFirst = false,
    bool ExternalFlash = false,
    string TargetFlash = "primary",
    string? BridgePath = null,
    bool SkipLoadBridge = false,
    bool DryRun = false,
    string? ExpectedSha256 = null);

/// <summary>Receipt for <c>flash.write</c>.</summary>
public sealed record FlashWriteReceipt(
    SpiFlashGeometry? Geometry,
    long Offset,
    long BytesWritten,
    bool Verified,
    string PayloadSha256,
    bool DryRun = false,
    long? PlannedBytes = null,
    bool VerificationRequested = false);

/// <summary>Request for <c>flash.dump</c>.</summary>
public sealed record FlashDumpRequest(
    AdapterConnectionOptions Connection,
    string OutputPath,
    long Offset = 0,
    int Length = 65536,
    bool ExternalFlash = false,
    string? BridgePath = null,
    bool SkipLoadBridge = false);

/// <summary>Receipt for <c>flash.dump</c>.</summary>
public sealed record FlashDumpReceipt(
    SpiFlashGeometry Geometry,
    long Offset,
    int BytesRead,
    string OutputPath,
    string Sha256);

/// <summary>Request for <c>flash.erase</c>.</summary>
public sealed record FlashEraseRequest(
    AdapterConnectionOptions Connection,
    long Offset = 0,
    long Length = 4096,
    bool BulkErase = false,
    bool UnprotectFirst = false,
    string? BridgePath = null,
    bool SkipLoadBridge = false);

/// <summary>Request for <c>flash.protect</c>.</summary>
public sealed record FlashProtectRequest(
    AdapterConnectionOptions Connection,
    bool Protect,
    string? BridgePath = null,
    bool SkipLoadBridge = false);

/// <summary>Request for <c>device.inspect</c>.</summary>
public sealed record DeviceInspectRequest(
    AdapterConnectionOptions Connection,
    string Aspect, // "dna" | "status" | "register"
    string? RegisterName = null);

/// <summary>Response for <c>device.inspect</c>.</summary>
public sealed record DeviceInspectResponse(
    string Aspect,
    uint IdCode,
    uint? RegisterValue,
    string? DnaHex,
    string Summary);

/// <summary>Request for <c>svf.run</c>.</summary>
public sealed record SvfRunRequest(
    AdapterConnectionOptions Connection,
    string SvfPath,
    bool DryRun = false,
    string? ExpectedSha256 = null);

/// <summary>Receipt for <c>svf.run</c>.</summary>
public sealed record SvfRunReceipt(int OperationsExecuted, string Sha256, bool DryRun = false, int? PlannedOperations = null);

/// <summary>Request for <c>bsdl.inspect</c>.</summary>
public sealed record BsdlInspectRequest(string BsdlPath);

/// <summary>Request for <c>otp.write</c>.</summary>
public sealed record OtpWriteRequest(
    AdapterConnectionOptions Connection,
    string ImagePath,
    string ConfirmationToken);
