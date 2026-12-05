using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using FpgaLoader.Formats;
using FpgaLoader.Tui;
using LogForge.StaticLogger;

namespace FpgaLoader.Cli;

/// <summary>
/// Modern structured subcommand CLI (<c>fpgaloader</c>), JSON stdin automation runner, and MCP entry point (FPL-009).
/// </summary>
public static class ModernCli
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Parses and invokes one modern CLI command using <paramref name="service"/>.</summary>
    public static Task<int> RunAsync(
        string[] args,
        ProgrammerService? service = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        TextReader? stdin = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        stdin ??= Console.In;
        var svc = service ?? new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);

        var root = new RootCommand("FPGALoader universal clean-room FPGA programmer.");

        // Shared connection options
        var jsonOpt = new Option<bool>("--json") { Description = "Emit machine-readable JSON output." };
        var boardOpt = new Option<string?>("--board") { Description = "Board profile ID from catalog." };
        var cableOpt = new Option<string?>("--cable") { Description = "Cable ID from catalog." };
        var partOpt = new Option<string?>("--part") { Description = "Explicit FPGA part ID." };
        var freqOpt = new Option<uint?>("--freq") { Description = "Maximum JTAG/SPI clock frequency in Hz." };
        var serialOpt = new Option<string?>("--ftdi-serial") { Description = "USB serial selector." };
        var chanOpt = new Option<string?>("--ftdi-channel") { Description = "FTDI interface A/B/C/D." };
        var legacyOpt = new Option<string?>("--libftdi") { Description = "Optional libftdi shared library path." };
        var indexOpt = new Option<int?>("--index-chain") { Description = "Zero-based TAP index counted from TDO." };
        var miscOpt = new Option<string[]>("--misc-device") { Description = "Neighbor TAP declaration <idcode,irlen[,name]>." };
        var simOpt = new Option<bool>("--simulate") { Description = "Execute against simulated behavioral FPGA/flash." };
        var traceOpt = new Option<string?>("--trace") { Description = "Write version-1 JSONL logical JTAG trace to new file." };
        var overlayOpt = new Option<string?>("--catalog-overlay") { Description = "Path to runtime catalog overlay JSON." };
        var xvcOpt = new Option<bool>("--xvc") { Description = "Connect via Xilinx Virtual Cable TCP." };
        var ipOpt = new Option<string?>("--ip") { Description = "Remote XVC/RBB host IP." };
        var portOpt = new Option<int?>("--port") { Description = "Remote XVC/RBB TCP port." };
        var sha256Opt = new Option<string?>("--expected-sha256") { Description = "Verify payload SHA-256 equals expected 64-hex digest before hardware access." };
        var enableLoggingOpt = new Option<bool>("--enable-logging") { Description = "Enable LogForge telemetry (and live TUI log streaming)." };
        var logLevelOpt = new Option<string?>("--log-level") { Description = "LogForge minimum level (trace, debug, info, warn, error, fatal, off)." };
        var logFileOpt = new Option<string?>("--log-file") { Description = "Write LogForge NDJSON records to rotating file." };
        var logTcpOpt = new Option<string?>("--log-tcp") { Description = "Stream LogForge NDJSON telemetry to host:port over TCP." };
        var logUdpOpt = new Option<string?>("--log-udp") { Description = "Stream LogForge NDJSON telemetry to host:port over UDP." };
        var logFilterOpt = new Option<string?>("--log-filter") { Description = "LogForge EnvFilter specification." };

        void AddLogOptions(Command c)
        {
            foreach (Option o in new Option[] { enableLoggingOpt, logLevelOpt, logFileOpt, logTcpOpt, logUdpOpt, logFilterOpt })
                c.Options.Add(o);
        }

        void AddConnectionOptions(Command c)
        {
            foreach (Option o in new Option[] { jsonOpt, boardOpt, cableOpt, partOpt, freqOpt, serialOpt, chanOpt, legacyOpt, indexOpt, miscOpt, simOpt, traceOpt, overlayOpt, xvcOpt, ipOpt, portOpt })
                c.Options.Add(o);
            AddLogOptions(c);
        }

        bool TryApplyLogForge(ParseResult r, out LogForgeOptions? opts, out string? error)
        {
            opts = null;
            error = null;
            bool enableLogging = r.GetValue(enableLoggingOpt);
            string? lvlRaw = r.GetValue(logLevelOpt);
            string? file = r.GetValue(logFileOpt);
            string? tcp = r.GetValue(logTcpOpt);
            string? udp = r.GetValue(logUdpOpt);
            string? filter = r.GetValue(logFilterOpt);
            if (!enableLogging && lvlRaw is null && file is null && tcp is null && udp is null && filter is null)
                return true;

            StaticLogLevel lvl = StaticLogLevel.Info;
            if (lvlRaw is not null && !LogForgeTelemetry.TryParseLevel(lvlRaw, out lvl))
            {
                error = $"Invalid --log-level '{lvlRaw}'. Expected trace, debug, info, warn, error, fatal, or off.";
                return false;
            }

            if (lvl == StaticLogLevel.Off && !enableLogging)
            {
                Log.SetEnabled(false);
                return true;
            }

            if (enableLogging && lvl == StaticLogLevel.Off)
                lvl = StaticLogLevel.Info;

            opts = new LogForgeOptions(lvl, file, tcp, udp, filter, EnableBacktrace: lvl <= StaticLogLevel.Debug || enableLogging);
            LogForgeTelemetry.ConfigureHost(opts);
            return true;
        }

        AdapterConnectionOptions ReadConn(ParseResult r) => new(
            BoardId: r.GetValue(boardOpt),
            CableId: r.GetValue(cableOpt),
            PartId: r.GetValue(partOpt),
            FrequencyHz: r.GetValue(freqOpt),
            Serial: r.GetValue(serialOpt),
            InterfaceChannel: r.GetValue(chanOpt),
            LegacyLibFtdiPath: r.GetValue(legacyOpt),
            IndexChain: r.GetValue(indexOpt),
            MiscDevices: r.GetValue(miscOpt),
            Simulate: r.GetValue(simOpt),
            TracePath: r.GetValue(traceOpt),
            CatalogOverlayPath: r.GetValue(overlayOpt),
            UseXvc: r.GetValue(xvcOpt),
            RemoteIp: r.GetValue(ipOpt),
            RemotePort: r.GetValue(portOpt));

        async Task<int> EmitAsync<TReq, TRes>(string cmdId, TReq req, bool asJson, CancellationToken ct, ParseResult parseResult)
        {
            if (!TryApplyLogForge(parseResult, out _, out string? logErr))
            {
                await stderr.WriteLineAsync(logErr!).ConfigureAwait(false);
                return 2;
            }
            try
            {
                var res = await svc.Registry.ExecuteAsync<TReq, TRes>(cmdId, req, ct).ConfigureAwait(false);
                if (asJson)
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(res, JsonOptions)).ConfigureAwait(false);
                    return res.IsSuccess ? 0 : 1;
                }
                if (res.IsFailure)
                {
                    await stderr.WriteLineAsync($"[{res.Error!.Code}] ({res.Error.Phase ?? "error"}): {res.Error.Message}").ConfigureAwait(false);
                    if (res.Error.OutcomeUnknown && res.Error.Recovery is not null)
                        await stderr.WriteLineAsync($"OutcomeUnknown recovery: {res.Error.Recovery.Guidance}").ConfigureAwait(false);
                    return 1;
                }
                await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                Log.Flush(TimeSpan.FromMilliseconds(250));
            }
        }

        // catalog [boards|cables|fpgas|all]
        var catalogCmd = new Command("catalog", "List boards, cables, or FPGA parts.");
        var catKindArg = new Argument<string>("kind") { DefaultValueFactory = _ => "all" };
        catalogCmd.Arguments.Add(catKindArg);
        catalogCmd.Options.Add(jsonOpt);
        catalogCmd.Options.Add(overlayOpt);
        AddLogOptions(catalogCmd);
        catalogCmd.SetAction((r, ct) => EmitAsync<CatalogListRequest, CatalogListResponse>(
            "catalog.list", new(r.GetRequiredValue(catKindArg), r.GetValue(overlayOpt)), r.GetValue(jsonOpt), ct, r));

        // usb scan
        var usbCmd = new Command("usb", "USB adapter discovery.");
        var usbScanCmd = new Command("scan", "Scan local USB buses for recognized cables.");
        usbScanCmd.Options.Add(jsonOpt);
        usbScanCmd.Options.Add(simOpt);
        usbScanCmd.Options.Add(overlayOpt);
        AddLogOptions(usbScanCmd);
        usbScanCmd.SetAction((r, ct) => EmitAsync<UsbScanRequest, UsbDeviceInfo[]>(
            "usb.scan", new(r.GetValue(simOpt), r.GetValue(overlayOpt)), r.GetValue(jsonOpt), ct, r));
        usbCmd.Subcommands.Add(usbScanCmd);

        // doctor
        var doctorCmd = new Command("doctor", "Verify adapter connectivity and read-only IDCODE chain.");
        AddConnectionOptions(doctorCmd);
        doctorCmd.SetAction((r, ct) => EmitAsync<AdapterConnectionOptions, DoctorReport>(
            "doctor.check", ReadConn(r), r.GetValue(jsonOpt), ct, r));

        // image inspect <file>
        var imageCmd = new Command("image", "Bitstream/container inspection.");
        var imageInspectCmd = new Command("inspect", "Validate an image offline.");
        var imgArg = new Argument<string>("file");
        var ftOpt = new Option<string?>("--file-type") { Description = "Override image format detection." };
        imageInspectCmd.Arguments.Add(imgArg);
        imageInspectCmd.Options.Add(ftOpt);
        imageInspectCmd.Options.Add(jsonOpt);
        AddLogOptions(imageInspectCmd);
        imageInspectCmd.SetAction((r, ct) => EmitAsync<ImageInspectRequest, ImageInspectResponse>(
            "image.inspect", new(r.GetRequiredValue(imgArg), r.GetValue(ftOpt)), r.GetValue(jsonOpt), ct, r));
        imageCmd.Subcommands.Add(imageInspectCmd);

        // detect
        var detectCmd = new Command("detect", "Detect JTAG TAP IDCODEs and optional attached SPI flash.");
        var withFlashOpt = new Option<bool>("--with-flash") { Description = "Also probe SPI flash JEDEC/SFDP." };
        detectCmd.Options.Add(withFlashOpt);
        AddConnectionOptions(detectCmd);
        detectCmd.SetAction((r, ct) => EmitAsync<DetectRequest, DetectResponse>(
            "chain.detect", new(ReadConn(r), r.GetValue(withFlashOpt)), r.GetValue(jsonOpt), ct, r));

        // sram load <file>
        var sramCmd = new Command("sram", "Volatile SRAM programming.");
        var sramLoadCmd = new Command("load", "Load volatile FPGA SRAM.");
        var sramFileArg = new Argument<string>("file");
        var dryRunOpt = new Option<bool>("--dry-run") { Description = "Compile and validate plan without opening hardware." };
        sramLoadCmd.Arguments.Add(sramFileArg);
        sramLoadCmd.Options.Add(ftOpt);
        sramLoadCmd.Options.Add(dryRunOpt);
        sramLoadCmd.Options.Add(sha256Opt);
        AddConnectionOptions(sramLoadCmd);
        sramLoadCmd.SetAction((r, ct) => EmitAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load",
            new(ReadConn(r), r.GetRequiredValue(sramFileArg), r.GetValue(ftOpt), r.GetValue(dryRunOpt), false, r.GetValue(sha256Opt)),
            r.GetValue(jsonOpt), ct, r));
        sramCmd.Subcommands.Add(sramLoadCmd);

        // flash write | dump | erase | protect
        var flashCmd = new Command("flash", "Persistent SPI/BPI flash operations.");
        var offsetOpt = new Option<long>("--offset") { Description = "Byte offset in flash." };
        var verifyOpt = new Option<bool>("--verify") { Description = "Read back and verify written range." };
        var bulkOpt = new Option<bool>("--bulk-erase") { Description = "Use full-chip bulk erase." };
        var unprotOpt = new Option<bool>("--unprotect") { Description = "Clear block protection before erase/write." };
        var bridgeOpt = new Option<string?>("--bridge") { Description = "Explicit JTAG-to-SPI bridge bitstream." };
        var skipBridgeOpt = new Option<bool>("--skip-load-bridge") { Description = "Assume SPI bridge is already loaded." };

        // plan <operation> [file]
        var planCmd = new Command("plan", "Compile and validate an immutable programming plan without hardware access.");
        var planOpArg = new Argument<string>("operation");
        var planFileArg = new Argument<string?>("file") { DefaultValueFactory = _ => null };
        planCmd.Arguments.Add(planOpArg);
        planCmd.Arguments.Add(planFileArg);
        planCmd.Options.Add(ftOpt);
        planCmd.Options.Add(offsetOpt);
        planCmd.Options.Add(verifyOpt);
        planCmd.Options.Add(bulkOpt);
        AddConnectionOptions(planCmd);
        planCmd.SetAction((r, ct) => EmitAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile",
            new(r.GetRequiredValue(planOpArg), ReadConn(r), r.GetValue(planFileArg), r.GetValue(ftOpt),
                r.GetValue(offsetOpt), r.GetValue(bulkOpt), r.GetValue(verifyOpt)),
            r.GetValue(jsonOpt), ct, r));

        var flashWriteCmd = new Command("write", "Erase, program, and optionally verify SPI flash.");
        var fwFile = new Argument<string>("file");
        flashWriteCmd.Arguments.Add(fwFile);
        flashWriteCmd.Options.Add(ftOpt);
        flashWriteCmd.Options.Add(offsetOpt);
        flashWriteCmd.Options.Add(verifyOpt);
        flashWriteCmd.Options.Add(bulkOpt);
        flashWriteCmd.Options.Add(unprotOpt);
        flashWriteCmd.Options.Add(bridgeOpt);
        flashWriteCmd.Options.Add(skipBridgeOpt);
        flashWriteCmd.Options.Add(dryRunOpt);
        flashWriteCmd.Options.Add(sha256Opt);
        AddConnectionOptions(flashWriteCmd);
        flashWriteCmd.SetAction((r, ct) => EmitAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write",
            new(ReadConn(r), r.GetRequiredValue(fwFile), r.GetValue(ftOpt), r.GetValue(offsetOpt),
                r.GetValue(verifyOpt), r.GetValue(bulkOpt), r.GetValue(unprotOpt), false, "primary",
                r.GetValue(bridgeOpt), r.GetValue(skipBridgeOpt), r.GetValue(dryRunOpt), r.GetValue(sha256Opt)),
            r.GetValue(jsonOpt), ct, r));

        var flashDumpCmd = new Command("dump", "Read back SPI flash contents to a local file.");
        var fdOut = new Argument<string>("out");
        var lenOpt = new Option<int>("--size") { DefaultValueFactory = _ => 65536, Description = "Number of bytes to read." };
        flashDumpCmd.Arguments.Add(fdOut);
        flashDumpCmd.Options.Add(offsetOpt);
        flashDumpCmd.Options.Add(lenOpt);
        flashDumpCmd.Options.Add(bridgeOpt);
        flashDumpCmd.Options.Add(skipBridgeOpt);
        AddConnectionOptions(flashDumpCmd);
        flashDumpCmd.SetAction((r, ct) => EmitAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump",
            new(ReadConn(r), r.GetRequiredValue(fdOut), r.GetValue(offsetOpt), r.GetValue(lenOpt), false, r.GetValue(bridgeOpt), r.GetValue(skipBridgeOpt)),
            r.GetValue(jsonOpt), ct, r));

        var flashEraseCmd = new Command("erase", "Erase flash sectors or bulk chip.");
        var eraseLenOpt = new Option<long>("--size") { DefaultValueFactory = _ => 4096, Description = "Byte span to erase." };
        flashEraseCmd.Options.Add(offsetOpt);
        flashEraseCmd.Options.Add(eraseLenOpt);
        flashEraseCmd.Options.Add(bulkOpt);
        flashEraseCmd.Options.Add(unprotOpt);
        flashEraseCmd.Options.Add(bridgeOpt);
        flashEraseCmd.Options.Add(skipBridgeOpt);
        AddConnectionOptions(flashEraseCmd);
        flashEraseCmd.SetAction((r, ct) => EmitAsync<FlashEraseRequest, Unit>(
            "flash.erase",
            new(ReadConn(r), r.GetValue(offsetOpt), r.GetValue(eraseLenOpt), r.GetValue(bulkOpt), r.GetValue(unprotOpt), r.GetValue(bridgeOpt), r.GetValue(skipBridgeOpt)),
            r.GetValue(jsonOpt), ct, r));

        var flashProtectCmd = new Command("protect", "Set or clear SPI flash block protection.");
        var enableProtOpt = new Option<bool>("--enable") { Description = "Enable block protection (omit to unprotect)." };
        flashProtectCmd.Options.Add(enableProtOpt);
        flashProtectCmd.Options.Add(bridgeOpt);
        flashProtectCmd.Options.Add(skipBridgeOpt);
        AddConnectionOptions(flashProtectCmd);
        flashProtectCmd.SetAction((r, ct) => EmitAsync<FlashProtectRequest, Unit>(
            "flash.protect",
            new(ReadConn(r), r.GetValue(enableProtOpt), r.GetValue(bridgeOpt), r.GetValue(skipBridgeOpt)),
            r.GetValue(jsonOpt), ct, r));

        flashCmd.Subcommands.Add(flashWriteCmd);
        flashCmd.Subcommands.Add(flashDumpCmd);
        flashCmd.Subcommands.Add(flashEraseCmd);
        flashCmd.Subcommands.Add(flashProtectCmd);

        // device reset | dna | status | register
        var devCmd = new Command("device", "Target device reset and register/DNA inspection.");
        var devReset = new Command("reset", "Pulse device configuration reset/reload.");
        AddConnectionOptions(devReset);
        devReset.SetAction((r, ct) => EmitAsync<AdapterConnectionOptions, Unit>("device.reset", ReadConn(r), r.GetValue(jsonOpt), ct, r));

        var devDna = new Command("dna", "Read unique Device DNA.");
        AddConnectionOptions(devDna);
        devDna.SetAction((r, ct) => EmitAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect", new(ReadConn(r), "dna"), r.GetValue(jsonOpt), ct, r));

        var devStatus = new Command("status", "Read device status register.");
        AddConnectionOptions(devStatus);
        devStatus.SetAction((r, ct) => EmitAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect", new(ReadConn(r), "status"), r.GetValue(jsonOpt), ct, r));

        var devReg = new Command("register", "Read named device register.");
        var regNameArg = new Argument<string>("name");
        devReg.Arguments.Add(regNameArg);
        AddConnectionOptions(devReg);
        devReg.SetAction((r, ct) => EmitAsync<DeviceInspectRequest, DeviceInspectResponse>("device.inspect", new(ReadConn(r), "register", r.GetRequiredValue(regNameArg)), r.GetValue(jsonOpt), ct, r));

        devCmd.Subcommands.Add(devReset);
        devCmd.Subcommands.Add(devDna);
        devCmd.Subcommands.Add(devStatus);
        devCmd.Subcommands.Add(devReg);

        // svf run <file>
        var svfCmd = new Command("svf", "Serial Vector Format playback.");
        var svfRun = new Command("run", "Validate and run an SVF file.");
        var svfFile = new Argument<string>("file");
        svfRun.Arguments.Add(svfFile);
        svfRun.Options.Add(dryRunOpt);
        AddConnectionOptions(svfRun);
        svfRun.SetAction((r, ct) => EmitAsync<SvfRunRequest, SvfRunReceipt>(
            "svf.run", new(ReadConn(r), r.GetRequiredValue(svfFile), r.GetValue(dryRunOpt)), r.GetValue(jsonOpt), ct, r));
        svfCmd.Subcommands.Add(svfRun);

        // bsdl inspect <file>
        var bsdlCmd = new Command("bsdl", "IEEE 1149.1 BSDL inspection.");
        var bsdlInspect = new Command("inspect", "Inspect a local BSDL file offline.");
        var bsdlFile = new Argument<string>("file");
        bsdlInspect.Arguments.Add(bsdlFile);
        bsdlInspect.Options.Add(jsonOpt);
        AddLogOptions(bsdlInspect);
        bsdlInspect.SetAction((r, ct) => EmitAsync<BsdlInspectRequest, BsdlDeviceModel>(
            "bsdl.inspect", new(r.GetRequiredValue(bsdlFile)), r.GetValue(jsonOpt), ct, r));
        bsdlCmd.Subcommands.Add(bsdlInspect);

        // json automation
        var jsonCmd = new Command("json", "Execute one JSON command envelope from stdin.");
        AddLogOptions(jsonCmd);
        jsonCmd.SetAction(async (r, ct) =>
        {
            if (!TryApplyLogForge(r, out _, out string? logErr))
            {
                await stderr.WriteLineAsync(logErr!).ConfigureAwait(false);
                return 2;
            }
            try
            {
                return await RunJsonBatchAsync(svc, stdin, stdout, ct).ConfigureAwait(false);
            }
            finally
            {
                Log.Flush(TimeSpan.FromMilliseconds(250));
            }
        });

        // mcp stdio server
        var mcpCmd = new Command("mcp", "Run stdio MCP server (read-only unless write flags are enabled).");
        var enableSramOpt = new Option<bool>("--enable-sram") { Description = "Authorize volatile SRAM writes and resets." };
        var enableFlashOpt = new Option<bool>("--enable-flash") { Description = "Authorize persistent flash writes and erasures." };
        var enableRawOpt = new Option<bool>("--enable-raw-jtag") { Description = "Authorize SVF/raw JTAG execution." };
        mcpCmd.Options.Add(enableSramOpt);
        mcpCmd.Options.Add(enableFlashOpt);
        mcpCmd.Options.Add(enableRawOpt);
        mcpCmd.Options.Add(simOpt);
        mcpCmd.Options.Add(boardOpt);
        mcpCmd.Options.Add(cableOpt);
        mcpCmd.Options.Add(partOpt);
        mcpCmd.Options.Add(overlayOpt);
        AddLogOptions(mcpCmd);
        mcpCmd.SetAction(async (r, ct) =>
        {
            if (!TryApplyLogForge(r, out _, out string? logErr))
            {
                await stderr.WriteLineAsync(logErr!).ConfigureAwait(false);
                return 2;
            }
            var policy = new HostAuthorizationPolicy(
                AllowVolatileWrite: r.GetValue(enableSramOpt),
                AllowPersistentWrite: r.GetValue(enableFlashOpt),
                AllowRawJtag: r.GetValue(enableRawOpt));
            string? overlayPath = r.GetValue(overlayOpt);
            var mcpService = service ?? new ProgrammerService(
                policy,
                workspaceRoot: Environment.CurrentDirectory,
                allowDumpOverwrite: false,
                trustedCatalogOverlayPath: overlayPath);
            try
            {
                await McpServerHost.RunStdioAsync(
                    mcpService,
                    defaultSimulate: r.GetValue(simOpt),
                    defaultBoard: r.GetValue(boardOpt),
                    defaultCable: r.GetValue(cableOpt),
                    catalogOverlayPath: r.GetValue(overlayOpt),
                    defaultPart: r.GetValue(partOpt),
                    cancellationToken: ct).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                Log.Flush(TimeSpan.FromMilliseconds(250));
            }
        });

        // interactive TUI
        var tuiCmd = new Command("tui", "Launch interactive Truecolor ANSI TUI workbench.");
        tuiCmd.Options.Add(enableSramOpt);
        tuiCmd.Options.Add(enableFlashOpt);
        tuiCmd.Options.Add(enableRawOpt);
        tuiCmd.Options.Add(simOpt);
        tuiCmd.Options.Add(boardOpt);
        tuiCmd.Options.Add(cableOpt);
        tuiCmd.Options.Add(partOpt);
        tuiCmd.Options.Add(overlayOpt);
        AddLogOptions(tuiCmd);
        tuiCmd.SetAction(async (r, ct) =>
        {
            if (!TryApplyLogForge(r, out var logOpts, out string? logErr))
            {
                await stderr.WriteLineAsync(logErr!).ConfigureAwait(false);
                return 2;
            }
            bool anyWrite = r.GetValue(enableSramOpt) || r.GetValue(enableFlashOpt) || r.GetValue(enableRawOpt);
            var policy = anyWrite
                ? new HostAuthorizationPolicy(
                    AllowVolatileWrite: r.GetValue(enableSramOpt),
                    AllowPersistentWrite: r.GetValue(enableFlashOpt),
                    AllowRawJtag: r.GetValue(enableRawOpt))
                : HostAuthorizationPolicy.InteractiveCli;
            var tuiService = service ?? new ProgrammerService(policy);
            using var initialState = new FpgaTuiState
            {
                SelectedBoardId = r.GetValue(boardOpt) ?? "tangprimer20k",
                SelectedCableId = r.GetValue(cableOpt),
                SelectedPartId = r.GetValue(partOpt),
                Simulate = r.GetValue(simOpt) || service is null && r.GetValue(boardOpt) is null,
                LoggingEnabled = logOpts is not null,
                ActiveLogOptions = logOpts,
                LogMinLevel = logOpts?.MinimumLevel ?? StaticLogLevel.Info,
            };
            await FpgaTuiApp.RunAsync(tuiService, policy, initialState, r.GetValue(overlayOpt), ct).ConfigureAwait(false);
            Log.Flush(TimeSpan.FromMilliseconds(250));
            return 0;
        });

        foreach (var c in new Command[] { catalogCmd, usbCmd, doctorCmd, imageCmd, planCmd, detectCmd, sramCmd, flashCmd, devCmd, svfCmd, bsdlCmd, jsonCmd, mcpCmd, tuiCmd })
            root.Subcommands.Add(c);

        return root.Parse(args).InvokeAsync(new InvocationConfiguration { Output = stdout, Error = stderr });
    }

    /// <summary>Processes a single JSON request envelope on stdin using <paramref name="service"/>.</summary>
    public static async Task<int> RunJsonBatchAsync(
        ProgrammerService service,
        TextReader stdin,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        string raw = await stdin.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(
                CommandResult<Unit>.Fail(CommandError.Validation("empty_json_request", "Expected JSON request on stdin.")), JsonOptions)).ConfigureAwait(false);
            return 1;
        }

        async Task<int> ExecAsync<TReq, TRes>(string cmd, JsonElement rootEl, TReq fallback, Func<TReq, TReq>? sanitize = null)
        {
            TReq req = rootEl.Deserialize<TReq>(JsonOptions) ?? fallback;
            if (sanitize is not null)
                req = sanitize(req);
            var res = await service.Registry.ExecuteAsync<TReq, TRes>(cmd, req, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(res, JsonOptions)).ConfigureAwait(false);
            return res.IsSuccess ? 0 : 1;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("command", out var cmdProp) || cmdProp.ValueKind != JsonValueKind.String)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(
                    CommandResult<Unit>.Fail(CommandError.Validation("missing_command", "JSON request must specify string property 'command'.")), JsonOptions)).ConfigureAwait(false);
                return 1;
            }

            string command = cmdProp.GetString()!;
            JsonElement el = doc.RootElement;
            switch (command)
            {
                case "catalog.list":
                    return await ExecAsync<CatalogListRequest, CatalogListResponse>(command, el, new(),
                        static r => r with { Kind = r.Kind ?? "all" }).ConfigureAwait(false);
                case "usb.scan":
                    return await ExecAsync<UsbScanRequest, UsbDeviceInfo[]>(command, el, new()).ConfigureAwait(false);
                case "doctor.check":
                    return await ExecAsync<AdapterConnectionOptions, DoctorReport>(command, el, new()).ConfigureAwait(false);
                case "image.inspect":
                    return await ExecAsync<ImageInspectRequest, ImageInspectResponse>(command, el, new(""),
                        static r => r with { ImagePath = r.ImagePath ?? string.Empty }).ConfigureAwait(false);
                case "plan.compile":
                    return await ExecAsync<PlanCompileRequest, ProgrammingPlan>(command, el, new("sram.load", new()),
                        static r => r with { Operation = r.Operation ?? string.Empty, Connection = r.Connection ?? new AdapterConnectionOptions() }).ConfigureAwait(false);
                case "chain.detect":
                    return await ExecAsync<DetectRequest, DetectResponse>(command, el, new(new()),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions() }).ConfigureAwait(false);
                case "sram.load":
                    return await ExecAsync<SramLoadRequest, SramLoadReceipt>(command, el, new(new(), ""),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions(), ImagePath = r.ImagePath ?? string.Empty }).ConfigureAwait(false);
                case "flash.write":
                    return await ExecAsync<FlashWriteRequest, FlashWriteReceipt>(command, el, new(new(), ""),
                        static r => r with
                        {
                            Connection = r.Connection ?? new AdapterConnectionOptions(),
                            ImagePath = r.ImagePath ?? string.Empty,
                            TargetFlash = r.TargetFlash ?? "primary"
                        }).ConfigureAwait(false);
                case "flash.dump":
                    return await ExecAsync<FlashDumpRequest, FlashDumpReceipt>(command, el, new(new(), ""),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions(), OutputPath = r.OutputPath ?? string.Empty }).ConfigureAwait(false);
                case "flash.erase":
                    return await ExecAsync<FlashEraseRequest, Unit>(command, el, new(new()),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions() }).ConfigureAwait(false);
                case "flash.protect":
                    return await ExecAsync<FlashProtectRequest, Unit>(command, el, new(new(), false),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions() }).ConfigureAwait(false);
                case "device.reset":
                    return await ExecAsync<AdapterConnectionOptions, Unit>(command, el, new()).ConfigureAwait(false);
                case "device.inspect":
                    return await ExecAsync<DeviceInspectRequest, DeviceInspectResponse>(command, el, new(new(), "status"),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions(), Aspect = r.Aspect ?? "status" }).ConfigureAwait(false);
                case "svf.run":
                    return await ExecAsync<SvfRunRequest, SvfRunReceipt>(command, el, new(new(), ""),
                        static r => r with { Connection = r.Connection ?? new AdapterConnectionOptions(), SvfPath = r.SvfPath ?? string.Empty }).ConfigureAwait(false);
                case "bsdl.inspect":
                    return await ExecAsync<BsdlInspectRequest, BsdlDeviceModel>(command, el, new(""),
                        static r => r with { BsdlPath = r.BsdlPath ?? string.Empty }).ConfigureAwait(false);
                case "otp.write":
                    return await ExecAsync<OtpWriteRequest, Unit>(command, el, new(new(), "", ""),
                        static r => r with
                        {
                            Connection = r.Connection ?? new AdapterConnectionOptions(),
                            ImagePath = r.ImagePath ?? string.Empty,
                            ConfirmationToken = r.ConfirmationToken ?? string.Empty
                        }).ConfigureAwait(false);
                default:
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(
                        CommandResult<Unit>.Fail(CommandError.Validation("unknown_command", $"Unsupported JSON command '{command}'.")), JsonOptions)).ConfigureAwait(false);
                    return 1;
            }
        }
        catch (JsonException ex)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(
                CommandResult<Unit>.Fail(CommandError.Validation("invalid_json", ex.Message)), JsonOptions)).ConfigureAwait(false);
            return 1;
        }
    }
}
