using System.ComponentModel;
using System.Text.Json;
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
    /// <summary>Builds the MCP tool collection backed by <paramref name="service"/> (testable without stdio).</summary>
    public static McpServerPrimitiveCollection<McpServerTool> BuildTools(
        ProgrammerService service,
        bool defaultSimulate = false,
        string? defaultBoard = null,
        string? defaultCable = null,
        string? catalogOverlayPath = null,
        string? defaultPart = null)
    {
        ArgumentNullException.ThrowIfNull(service);

        AdapterConnectionOptions MakeConn(uint? freqHz = null, int? indexChain = null) =>
            new(
                BoardId: defaultBoard,
                CableId: defaultCable,
                PartId: defaultPart,
                FrequencyHz: freqHz,
                IndexChain: indexChain,
                Simulate: defaultSimulate,
                CatalogOverlayPath: catalogOverlayPath);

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
                });
                throw new McpException(payload);
            }
            return res.Value!;
        }

        return new McpServerPrimitiveCollection<McpServerTool>
        {
            McpServerTool.Create(
                ([Description("Catalog section: all, boards, cables, or parts.")] string kind = "all",
                 CancellationToken ct = default) =>
                    DispatchAsync<CatalogListRequest, CatalogListResponse>("catalog.list", new(kind, catalogOverlayPath), ct),
                new() { Name = "list_catalog", Description = "List supported boards, cables, and FPGA parts from the hardware catalog." }),

            McpServerTool.Create(
                (CancellationToken ct = default) =>
                    DispatchAsync<UsbScanRequest, UsbDeviceInfo[]>("usb.scan", new(defaultSimulate, catalogOverlayPath), ct),
                new() { Name = "scan_usb", Description = "Scan local USB buses for recognized FPGA programmer adapters." }),

            McpServerTool.Create(
                (CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, DoctorReport>("doctor.check", MakeConn(), ct),
                new() { Name = "doctor_adapter", Description = "Check adapter health and read-only JTAG IDCODE chain." }),

            McpServerTool.Create(
                ([Description("Path or git:<rev>:<path> ref to bitstream/container image.")] string imagePath,
                 [Description("Optional explicit file type override (bit, fs, bin, mcs, svf, pof).")] string? fileType = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<ImageInspectRequest, ImageInspectResponse>("image.inspect", new(imagePath, fileType), ct),
                new() { Name = "inspect_image", Description = "Parse and validate an FPGA bitstream/container offline without hardware." }),

            McpServerTool.Create(
                ([Description("Operation name: sram.load, flash.write, flash.erase, svf.run, chain.detect.")] string operation,
                 [Description("Optional image path or git:<rev>:<path> ref.")] string? imagePath = null,
                 [Description("Optional flash byte offset.")] long flashOffset = 0,
                 CancellationToken ct = default) =>
                    DispatchAsync<PlanCompileRequest, ProgrammingPlan>("plan.compile",
                        new(operation, MakeConn(), imagePath, null, flashOffset), ct),
                new() { Name = "plan_operation", Description = "Compile and validate an immutable programming plan offline (dry-run)." }),

            McpServerTool.Create(
                ([Description("Include attached SPI flash JEDEC/SFDP detection.")] bool includeFlash = false,
                 CancellationToken ct = default) =>
                    DispatchAsync<DetectRequest, DetectResponse>("chain.detect", new(MakeConn(), includeFlash), ct),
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
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Verify written flash contents via readback.")] bool verify = true,
                 [Description("Perform full chip bulk erase instead of minimal sectors.")] bool bulkErase = false,
                 [Description("Unprotect flash blocks before erase/write.")] bool unprotectFirst = false,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Optional expected 64-hex SHA-256 of payload.")] string? expectedSha256 = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashWriteRequest, FlashWriteReceipt>("flash.write",
                        new(MakeConn(), imagePath, null, offset, verify, bulkErase, unprotectFirst, DryRun: dryRun, ExpectedSha256: expectedSha256), ct),
                new() { Name = "write_flash", Description = "Erase, program, and verify persistent SPI flash (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("Local output file path inside workspace for dumped flash bytes.")] string outputPath,
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to read.")] int length = 65536,
                 [Description("Skip loading SRAM SPI bridge when reading direct flash.")] bool skipLoadBridge = false,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashDumpRequest, FlashDumpReceipt>("flash.dump",
                        new(MakeConn(), outputPath, offset, length, SkipLoadBridge: skipLoadBridge), ct),
                new() { Name = "dump_flash", Description = "Read back SPI flash contents to a local file." }),

            McpServerTool.Create(
                ([Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to erase.")] long length = 4096,
                 [Description("Bulk erase entire flash chip.")] bool bulkErase = false,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashEraseRequest, Unit>("flash.erase",
                        new(MakeConn(), offset, length, bulkErase), ct),
                new() { Name = "erase_flash", Description = "Erase SPI flash sectors or full chip (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("True to enable write protection, false to unprotect.")] bool protect,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashProtectRequest, Unit>("flash.protect",
                        new(MakeConn(), protect), ct),
                new() { Name = "set_flash_protection", Description = "Set or clear SPI flash block protection (requires --enable-flash)." }),

            McpServerTool.Create(
                (CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, Unit>("device.reset", MakeConn(), ct),
                new() { Name = "reset_device", Description = "Pulse target FPGA configuration reset/reload (requires --enable-sram)." }),

            McpServerTool.Create(
                ([Description("Aspect: dna, status, or register.")] string aspect = "status",
                 [Description("Register name when aspect is 'register'.")] string? registerName = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect",
                        new(MakeConn(), aspect, registerName), ct),
                new() { Name = "read_device_info", Description = "Read target FPGA DNA, status, or configuration register." }),

            McpServerTool.Create(
                ([Description("Path to SVF playback script.")] string svfPath,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 CancellationToken ct = default) =>
                    DispatchAsync<SvfRunRequest, SvfRunReceipt>("svf.run",
                        new(MakeConn(), svfPath, dryRun), ct),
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
        CancellationToken cancellationToken = default)
    {
        var tools = BuildTools(service, defaultSimulate, defaultBoard, defaultCable, catalogOverlayPath, defaultPart);
        await using var server = McpServer.Create(new StdioServerTransport("fpgaloader"), new()
        {
            ServerInfo = new Implementation { Name = "fpgaloader", Version = "0.1.0" },
            ToolCollection = tools,
        });
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
