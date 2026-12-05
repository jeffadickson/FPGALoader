using System.ComponentModel;
using System.Text.Json;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using FpgaLoader.Formats;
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
        string? catalogOverlayPath = null)
    {
        ArgumentNullException.ThrowIfNull(service);

        AdapterConnectionOptions MakeConn(string? board = null, string? cable = null, string? part = null, uint? freqHz = null, int? indexChain = null, bool? simulate = null) =>
            new(
                BoardId: board ?? defaultBoard,
                CableId: cable ?? defaultCable,
                PartId: part,
                FrequencyHz: freqHz,
                IndexChain: indexChain,
                Simulate: simulate ?? defaultSimulate,
                CatalogOverlayPath: catalogOverlayPath);

        async Task<TResponse> DispatchAsync<TRequest, TResponse>(string commandId, TRequest request, CancellationToken ct)
        {
            var res = await service.Registry.ExecuteAsync<TRequest, TResponse>(commandId, request, ct).ConfigureAwait(false);
            if (res.IsFailure)
                throw new InvalidOperationException($"{res.Error!.Code} ({res.Error.Phase}): {res.Error.Message}");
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
                ([Description("Use simulated USB bus discovery.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<UsbScanRequest, UsbDeviceInfo[]>("usb.scan", new(simulate ?? defaultSimulate, catalogOverlayPath), ct),
                new() { Name = "scan_usb", Description = "Scan local USB buses for recognized FPGA programmer adapters." }),

            McpServerTool.Create(
                ([Description("Optional board ID.")] string? board = null,
                 [Description("Optional cable ID.")] string? cable = null,
                 [Description("Use simulated adapter.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, DoctorReport>("doctor.check", MakeConn(board, cable, simulate: simulate), ct),
                new() { Name = "doctor_adapter", Description = "Check adapter health and read-only JTAG IDCODE chain." }),

            McpServerTool.Create(
                ([Description("Path to bitstream or container image.")] string imagePath,
                 [Description("Optional explicit file type override (bit, fs, bin, mcs, svf, pof).")] string? fileType = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<ImageInspectRequest, ImageInspectResponse>("image.inspect", new(imagePath, fileType), ct),
                new() { Name = "inspect_image", Description = "Parse and validate an FPGA bitstream/container offline without hardware." }),

            McpServerTool.Create(
                ([Description("Operation name: sram.load, flash.write, flash.erase, svf.run, chain.detect.")] string operation,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Optional cable ID.")] string? cable = null,
                 [Description("Optional FPGA part ID.")] string? part = null,
                 [Description("Optional image path.")] string? imagePath = null,
                 [Description("Optional flash byte offset.")] long flashOffset = 0,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<PlanCompileRequest, ProgrammingPlan>("plan.compile",
                        new(operation, MakeConn(board, cable, part, simulate: simulate), imagePath, null, flashOffset), ct),
                new() { Name = "plan_operation", Description = "Compile and validate an immutable programming plan offline (dry-run)." }),

            McpServerTool.Create(
                ([Description("Include attached SPI flash JEDEC/SFDP detection.")] bool includeFlash = false,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Optional cable ID.")] string? cable = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<DetectRequest, DetectResponse>("chain.detect", new(MakeConn(board, cable, simulate: simulate), includeFlash), ct),
                new() { Name = "detect_target", Description = "Detect JTAG TAP IDCODEs and optional attached SPI flash." }),

            McpServerTool.Create(
                ([Description("Path to SRAM bitstream image.")] string imagePath,
                 [Description("Optional file type override.")] string? fileType = null,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Optional cable ID.")] string? cable = null,
                 [Description("Optional part ID.")] string? part = null,
                 [Description("Optional zero-based chain TAP index.")] int? indexChain = null,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<SramLoadRequest, SramLoadReceipt>("sram.load",
                        new(MakeConn(board, cable, part, indexChain: indexChain, simulate: simulate), imagePath, fileType, dryRun), ct),
                new() { Name = "load_sram", Description = "Load volatile FPGA SRAM and verify completion (requires --enable-sram)." }),

            McpServerTool.Create(
                ([Description("Path to flash image.")] string imagePath,
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Verify written flash contents via readback.")] bool verify = true,
                 [Description("Perform full chip bulk erase instead of minimal sectors.")] bool bulkErase = false,
                 [Description("Unprotect flash blocks before erase/write.")] bool unprotectFirst = false,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashWriteRequest, FlashWriteReceipt>("flash.write",
                        new(MakeConn(board, simulate: simulate), imagePath, null, offset, verify, bulkErase, unprotectFirst, DryRun: dryRun), ct),
                new() { Name = "write_flash", Description = "Erase, program, and verify persistent SPI flash (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("Local output file path for dumped flash bytes.")] string outputPath,
                 [Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to read.")] int length = 65536,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashDumpRequest, FlashDumpReceipt>("flash.dump",
                        new(MakeConn(board, simulate: simulate), outputPath, offset, length), ct),
                new() { Name = "dump_flash", Description = "Read back SPI flash contents to a local file." }),

            McpServerTool.Create(
                ([Description("Flash start offset in bytes.")] long offset = 0,
                 [Description("Number of bytes to erase.")] long length = 4096,
                 [Description("Bulk erase entire flash chip.")] bool bulkErase = false,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashEraseRequest, Unit>("flash.erase",
                        new(MakeConn(board, simulate: simulate), offset, length, bulkErase), ct),
                new() { Name = "erase_flash", Description = "Erase SPI flash sectors or full chip (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("True to enable write protection, false to unprotect.")] bool protect,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<FlashProtectRequest, Unit>("flash.protect",
                        new(MakeConn(board, simulate: simulate), protect), ct),
                new() { Name = "set_flash_protection", Description = "Set or clear SPI flash block protection (requires --enable-flash)." }),

            McpServerTool.Create(
                ([Description("Optional board ID.")] string? board = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<AdapterConnectionOptions, Unit>("device.reset", MakeConn(board, simulate: simulate), ct),
                new() { Name = "reset_device", Description = "Pulse target FPGA configuration reset/reload (requires --enable-sram)." }),

            McpServerTool.Create(
                ([Description("Aspect: dna, status, or register.")] string aspect = "status",
                 [Description("Register name when aspect is 'register'.")] string? registerName = null,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Optional part ID.")] string? part = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect",
                        new(MakeConn(board, part: part, simulate: simulate), aspect, registerName), ct),
                new() { Name = "read_device_info", Description = "Read target FPGA DNA, status, or configuration register." }),

            McpServerTool.Create(
                ([Description("Path to SVF playback script.")] string svfPath,
                 [Description("Validate only without touching hardware.")] bool dryRun = false,
                 [Description("Optional board ID.")] string? board = null,
                 [Description("Use simulated target.")] bool? simulate = null,
                 CancellationToken ct = default) =>
                    DispatchAsync<SvfRunRequest, SvfRunReceipt>("svf.run",
                        new(MakeConn(board, simulate: simulate), svfPath, dryRun), ct),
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
        CancellationToken cancellationToken = default)
    {
        var tools = BuildTools(service, defaultSimulate, defaultBoard, defaultCable, catalogOverlayPath);
        await using var server = McpServer.Create(new StdioServerTransport("fpgaloader"), new()
        {
            ServerInfo = new Implementation { Name = "fpgaloader", Version = "0.1.0" },
            ToolCollection = tools,
        });
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
