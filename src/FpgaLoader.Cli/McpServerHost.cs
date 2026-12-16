using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using FpgaLoader.Formats;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FpgaLoader.Cli;

/// <summary>
/// Stdio MCP server exposing FPGALoader discovery, inspection, planning, SRAM, flash, and SVF tools
/// behind server-owned startup authorization policies (FPL-009).
/// </summary>
public static class McpServerHost
{
    private static readonly JsonSerializerOptions ErrorJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Builds the MCP tool collection backed by <paramref name="service"/> (testable without stdio).</summary>
    public static McpServerPrimitiveCollection<McpServerTool> BuildTools(
        ProgrammerService service,
        bool defaultSimulate = false,
        string? defaultBoard = null,
        string? defaultCable = null,
        string? catalogOverlayPath = null,
        string? defaultPart = null,
        uint? defaultFreqHz = null,
        int? defaultIndexChain = null,
        AdapterConnectionOptions? defaultConnection = null)
    {
        ArgumentNullException.ThrowIfNull(service);

        bool effectiveSimulate = defaultSimulate || (defaultConnection?.Simulate ?? false);
        string? effectiveOverlay = catalogOverlayPath ?? defaultConnection?.CatalogOverlayPath;

        AdapterConnectionOptions MakeConn(uint? freqHz = null, int? indexChain = null) =>
            new(
                BoardId: defaultBoard ?? defaultConnection?.BoardId,
                CableId: defaultCable ?? defaultConnection?.CableId,
                PartId: defaultPart ?? defaultConnection?.PartId,
                FrequencyHz: freqHz ?? defaultFreqHz ?? defaultConnection?.FrequencyHz,
                VendorId: defaultConnection?.VendorId,
                ProductId: defaultConnection?.ProductId,
                Serial: defaultConnection?.Serial,
                InterfaceChannel: defaultConnection?.InterfaceChannel,
                BusNumber: defaultConnection?.BusNumber,
                DeviceAddress: defaultConnection?.DeviceAddress,
                IndexChain: indexChain ?? defaultIndexChain ?? defaultConnection?.IndexChain,
                MiscDevices: defaultConnection?.MiscDevices,
                Pins: defaultConnection?.Pins,
                InvertReadEdge: defaultConnection?.InvertReadEdge ?? false,
                LegacyLibFtdiPath: defaultConnection?.LegacyLibFtdiPath,
                RemoteIp: defaultConnection?.RemoteIp,
                RemotePort: defaultConnection?.RemotePort,
                UseXvc: defaultConnection?.UseXvc ?? false,
                UseDfu: defaultConnection?.UseDfu ?? false,
                DfuAltSetting: defaultConnection?.DfuAltSetting,
                Simulate: effectiveSimulate,
                GowinMode011: defaultConnection?.GowinMode011 ?? false,
                TracePath: defaultConnection?.TracePath,
                CatalogOverlayPath: effectiveOverlay);

        async Task<TResponse> DispatchAsync<TRequest, TResponse>(string commandId, TRequest request, CancellationToken ct)
        {
            var res = await service.Registry.ExecuteAsync<TRequest, TResponse>(commandId, request, ct).ConfigureAwait(false);
            if (res.IsFailure)
            {
                var err = res.Error!;
                string payload = JsonSerializer.Serialize(new
                {
                    code = err.Code,
                    phase = err.Phase,
                    message = err.Message,
                    outcomeUnknown = err.OutcomeUnknown,
                    recovery = err.Recovery,
                    context = err.Context is { Count: > 0 } ? err.Context : null,
                }, ErrorJsonOptions);
                throw new McpException(payload);
            }
            return res.Value!;
        }

        return new McpServerPrimitiveCollection<McpServerTool>
        {
            McpServerTool.Create(
                ([Description("Catalog section: all, boards, cables, or parts.")] string kind = "all",
                 CancellationToken ct = default) =>
                    DispatchAsync<CatalogListRequest, CatalogListResponse>("catalog.list", new(kind, effectiveOverlay), ct),
                new() { Name = "list_catalog", Description = "List supported boards, cables, and FPGA parts from the hardware catalog." }),

            McpServerTool.Create(
                (CancellationToken ct = default) =>
                    DispatchAsync<UsbScanRequest, UsbDeviceInfo[]>("usb.scan", new(effectiveSimulate, effectiveOverlay), ct),
                new() { Name = "scan_usb", Description = "Scan local USB buses for recognized FPGA programmer adapters." }),

            McpServerTool.Create(
                ([Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, DoctorReport>("doctor.check", MakeConn(indexChain: indexChain), ct),
                new() { Name = "doctor_adapter", Description = "Check adapter health and read-only JTAG IDCODE chain." }),

            McpServerTool.Create(
                ([Description("Path or git:<rev>:<path> ref to bitstream/container image.")] string imagePath,
                 [Description("Optional explicit file type override (bit, fs, bin, mcs, svf, pof).")] string? fileType = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<ImageInspectRequest, ImageInspectResponse>("image.inspect", new(imagePath, fileType), ct),
                new() { Name = "inspect_image", Description = "Parse and validate an FPGA bitstream/container offline without hardware." }),

            McpServerTool.Create(
                ([Description("Operation name: sram.load, flash.write, flash.dump, flash.erase, flash.protect, device.reset, device.inspect, svf.run, chain.detect, doctor.check.")] string operation,
                 [Description("Optional image path or git:<rev>:<path> ref.")] string? imagePath = null,
                 [Description("Optional explicit file type override (bit, fs, bin, mcs, svf, pof).")] string? fileType = null,
                 [Description("Optional flash byte offset.")] long flashOffset = 0,
                 [Description("Perform full chip bulk erase instead of minimal sectors.")] bool bulkErase = false,
                 [Description("Verify written flash contents via readback.")] bool verify = false,
                 [Description("Program external SPI flash even on boards without embedded flash declaration.")] bool externalFlash = false,
                 [Description("Optional expected 64-hex SHA-256 of payload.")] string? expectedSha256 = null,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 bool unprotectFirst = false,
                 string targetFlash = "primary",
                 bool skipLoadBridge = false,
                 bool skipReset = false,
                 string? bridgePath = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<PlanCompileRequest, ProgrammingPlan>("plan.compile",
                        new(operation, MakeConn(indexChain: indexChain), imagePath, fileType, flashOffset, bulkErase, verify, externalFlash, expectedSha256,
                            unprotectFirst, targetFlash, bridgePath, skipLoadBridge, skipReset), ct),
                new() { Name = "plan_operation", Description = "Compile and validate an immutable programming plan offline (dry-run)." }),

            McpServerTool.Create(
                ([Description("Include attached SPI flash JEDEC/SFDP detection.")] bool includeFlash = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<DetectRequest, DetectResponse>("chain.detect", new(MakeConn(indexChain: indexChain), includeFlash), ct),
                new() { Name = "detect_target", Description = "Detect JTAG TAP IDCODEs and optional attached SPI flash." }),

            McpServerTool.Create(
                ([Description("Path or git:<rev>:<path> ref to SRAM bitstream image.")] string imagePath,
                 [Description("Optional file type override.")] string? fileType = null,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Optional expected 64-hex SHA-256 of payload.")] string? expectedSha256 = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<SramLoadRequest, SramLoadReceipt>("sram.load",
                        new(MakeConn(indexChain: indexChain), imagePath, fileType, dryRun, false, expectedSha256), ct),
                new() { Name = "load_sram", Description = "Load volatile FPGA SRAM and verify completion (requires --enable-sram)." }),

            McpServerTool.Create(
                ([Description("Path or git:<rev>:<path> ref to flash image.")] string imagePath,
                 [Description("Optional file type override.")] string? fileType = null,
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Verify written flash contents via readback.")] bool verify = true,
                 [Description("Perform full chip bulk erase instead of minimal sectors.")] bool bulkErase = false,
                 [Description("Unprotect flash blocks before erase/write.")] bool unprotectFirst = false,
                 [Description("Program external SPI flash even if board marks none.")] bool externalFlash = false,
                 [Description("Optional explicit bridge bitstream path or git:<rev>:<path> ref.")] string? bridgePath = null,
                 [Description("Skip loading SRAM SPI bridge when writing flash.")] bool skipLoadBridge = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Optional expected 64-hex SHA-256 of payload.")] string? expectedSha256 = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashWriteRequest, FlashWriteReceipt>("flash.write",
                        new(MakeConn(indexChain: indexChain), imagePath, fileType, offset, verify, bulkErase, unprotectFirst, externalFlash, "primary", bridgePath, skipLoadBridge, dryRun, expectedSha256), ct),
                new() { Name = "write_flash", Description = "Erase, program, and verify persistent SPI flash (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("Local output file path inside workspace for dumped flash bytes.")] string outputPath,
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to read.")] int length = 65536,
                 [Description("Target external flash.")] bool externalFlash = false,
                 [Description("Optional explicit bridge bitstream path or git:<rev>:<path> ref.")] string? bridgePath = null,
                 [Description("Skip loading SRAM SPI bridge when reading direct flash.")] bool skipLoadBridge = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashDumpRequest, FlashDumpReceipt>("flash.dump",
                        new(MakeConn(indexChain: indexChain), outputPath, offset, length, externalFlash, bridgePath, skipLoadBridge), ct),
                new() { Name = "dump_flash", Description = "Read back SPI flash contents to a local file." }),

            McpServerTool.Create(
                ([Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to erase.")] long length = 4096,
                 [Description("Bulk erase entire flash chip.")] bool bulkErase = false,
                 [Description("Unprotect flash blocks before erase.")] bool unprotectFirst = false,
                 [Description("Optional explicit bridge bitstream path or git:<rev>:<path> ref.")] string? bridgePath = null,
                 [Description("Skip loading SRAM SPI bridge before erase.")] bool skipLoadBridge = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashEraseRequest, Unit>("flash.erase",
                        new(MakeConn(indexChain: indexChain), offset, length, bulkErase, unprotectFirst, bridgePath, skipLoadBridge), ct),
                new() { Name = "erase_flash", Description = "Erase SPI flash sectors or full chip (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("True to enable write protection, false to unprotect.")] bool protect,
                 [Description("Optional explicit bridge bitstream path or git:<rev>:<path> ref.")] string? bridgePath = null,
                 [Description("Skip loading SRAM SPI bridge.")] bool skipLoadBridge = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashProtectRequest, Unit>("flash.protect",
                        new(MakeConn(indexChain: indexChain), protect, bridgePath, skipLoadBridge), ct),
                new() { Name = "set_flash_protection", Description = "Set or clear SPI flash block protection (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, Unit>("device.reset", MakeConn(indexChain: indexChain), ct),
                new() { Name = "reset_device", Description = "Pulse target FPGA configuration reset/reload (requires --enable-sram)." }),

            McpServerTool.Create(
                ([Description("Aspect: dna, status, or register.")] string aspect = "status",
                 [Description("Register name when aspect is 'register'.")] string? registerName = null,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect",
                        new(MakeConn(indexChain: indexChain), aspect, registerName), ct),
                new() { Name = "read_device_info", Description = "Read target FPGA DNA, status, or configuration register." }),

            McpServerTool.Create(
                ([Description("Path or git:<rev>:<path> ref to SVF playback script.")] string svfPath,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 [Description("Optional expected 64-hex SHA-256 of SVF payload.")] string? expectedSha256 = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<SvfRunRequest, SvfRunReceipt>("svf.run",
                        new(MakeConn(indexChain: indexChain), svfPath, dryRun, expectedSha256), ct),
                new() { Name = "run_svf", Description = "Validate and execute an SVF file (requires --enable-raw-jtag)." }),

            McpServerTool.Create(
                ([Description("Path to local BSDL file.")] string bsdlPath,
                 CancellationToken ct = default) =>
                    DispatchAsync<BsdlInspectRequest, BsdlDeviceModel>("bsdl.inspect", new(bsdlPath), ct),
                new() { Name = "inspect_bsdl", Description = "Parse and inspect an IEEE 1149.1 BSDL file offline." }),
        };
    }

    /// <summary>Runs the stdio MCP server until <paramref name="cancellationToken"/> is cancelled.</summary>
    public static async Task RunStdioAsync(
        ProgrammerService service,
        bool defaultSimulate = false,
        string? defaultBoard = null,
        string? defaultCable = null,
        string? catalogOverlayPath = null,
        string? defaultPart = null,
        uint? defaultFreqHz = null,
        int? defaultIndexChain = null,
        CancellationToken cancellationToken = default,
        AdapterConnectionOptions? defaultConnection = null)
    {
        var tools = BuildTools(service, defaultSimulate, defaultBoard, defaultCable, catalogOverlayPath, defaultPart, defaultFreqHz, defaultIndexChain, defaultConnection);
        await using var server = McpServer.Create(new StdioServerTransport("fpgaloader"), new()
        {
            ServerInfo = new Implementation { Name = "fpgaloader", Version = "0.1.0" },
            ToolCollection = tools,
        });
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
