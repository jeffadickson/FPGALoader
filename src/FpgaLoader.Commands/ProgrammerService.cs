using System.Security.Cryptography;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.FtdiLegacy;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>
/// Central shared typed-command service executing two-phase railroad operations across
/// Modern CLI, Compat CLI, JSON, and MCP surfaces (FPL-001, FPL-002, FPL-009).
/// </summary>
public sealed class ProgrammerService
{
    private readonly HostAuthorizationPolicy authPolicy;
    private readonly Func<AdapterConnectionOptions, SimulatedSessionContext>? simulatedFactory;

    /// <summary>Shared command registry populated with all 16 programmer commands.</summary>
    public CommandRegistry Registry { get; } = new();

    /// <summary>Exclusive per-adapter lock pool shared by all callers on this host instance.</summary>
    public AdapterSessionPool AdapterPool { get; }

    /// <summary>Initializes the service and registers all shared typed commands.</summary>
    public ProgrammerService(
        HostAuthorizationPolicy? authorizationPolicy = null,
        AdapterSessionPool? adapterPool = null,
        Func<AdapterConnectionOptions, SimulatedSessionContext>? simulatedFactory = null)
    {
        authPolicy = authorizationPolicy ?? HostAuthorizationPolicy.InteractiveCli;
        AdapterPool = adapterPool ?? new AdapterSessionPool();
        this.simulatedFactory = simulatedFactory;

        RegisterAllCommands();
    }

    /// <summary>Provides custom simulated JTAG + SPI instances for tests and <c>--simulate</c> runs.</summary>
    public sealed record SimulatedSessionContext(
        SimulatedJtagTransport Jtag,
        SimulatedSpiFlash? Flash = null);

    private void RegisterAllCommands()
    {
        Registry.Register(new DelegateCommand<CatalogListRequest, CatalogListResponse>(
            new("catalog.list", "catalog", "List boards, cables, or FPGA parts from the hardware catalog.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-003"]),
            (req, _) => Task.FromResult(ListCatalog(req))));

        Registry.Register(new DelegateCommand<UsbScanRequest, UsbDeviceInfo[]>(
            new("usb.scan", "usb", "Scan local USB buses for recognized FPGA programmer cables.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-008"]),
            (req, _) => Task.FromResult(ScanUsb(req))));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, DoctorReport>(
            new("doctor.check", "doctor", "Verify adapter connectivity and read-only JTAG chain IDCODEs.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-001", "FPL-005"]),
            DoctorAsync));

        Registry.Register(new DelegateCommand<ImageInspectRequest, ImageInspectResponse>(
            new("image.inspect", "image", "Parse and validate a bitstream/container offline without opening hardware.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-004"]),
            (req, _) => Task.FromResult(InspectImage(req))));

        Registry.Register(new DelegateCommand<PlanCompileRequest, ProgrammingPlan>(
            new("plan.compile", "plan", "Compile and validate an immutable programming plan without hardware access.", AuthorizationTier.ReadOnly, "Offline dry-run.", ["FPL-002", "FPL-010"]),
            (req, _) => Task.FromResult(CompilePlan(req))));

        Registry.Register(new DelegateCommand<DetectRequest, DetectResponse>(
            new("chain.detect", "chain", "Detect JTAG TAP IDCODEs and optionally probe attached SPI flash.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005", "FPL-007"]),
            DetectAsync));

        Registry.Register(new DelegateCommand<SramLoadRequest, SramLoadReceipt>(
            new("sram.load", "sram", "Validate image, load volatile FPGA SRAM, and verify completion.", AuthorizationTier.VolatileWrite, "Volatile SRAM; reload original image or reset to recover.", ["FPL-001", "FPL-002", "FPL-005"]),
            LoadSramAsync));

        Registry.Register(new DelegateCommand<FlashWriteRequest, FlashWriteReceipt>(
            new("flash.write", "flash", "Erase, program, and optionally verify persistent SPI flash memory.", AuthorizationTier.PersistentWrite, "Do not auto-replay on OutcomeUnknown; inspect range before retry.", ["FPL-002", "FPL-007"]),
            WriteFlashAsync));

        Registry.Register(new DelegateCommand<FlashDumpRequest, FlashDumpReceipt>(
            new("flash.dump", "flash", "Read back persistent flash contents to a local file.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-007"]),
            DumpFlashAsync));

        Registry.Register(new DelegateCommand<FlashEraseRequest, Unit>(
            new("flash.erase", "flash", "Erase specified flash sectors or bulk chip.", AuthorizationTier.PersistentWrite, "Inspect flash contents if interrupted.", ["FPL-002", "FPL-007"]),
            EraseFlashAsync));

        Registry.Register(new DelegateCommand<FlashProtectRequest, Unit>(
            new("flash.protect", "flash", "Set or clear SPI flash block protection bits.", AuthorizationTier.PersistentWrite, "Re-read status register to confirm protection state.", ["FPL-007"]),
            ProtectFlashAsync));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, Unit>(
            new("device.reset", "device", "Pulse configuration reload or TAP reset.", AuthorizationTier.VolatileWrite, "Restores non-volatile boot configuration.", ["FPL-001"]),
            ResetDeviceAsync));

        Registry.Register(new DelegateCommand<DeviceInspectRequest, DeviceInspectResponse>(
            new("device.inspect", "device", "Read device DNA, status, or vendor configuration registers.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005"]),
            InspectDeviceAsync));

        Registry.Register(new DelegateCommand<SvfRunRequest, SvfRunReceipt>(
            new("svf.run", "svf", "Validate and play back an SVF JTAG sequence.", AuthorizationTier.RawJtag, "Stops at exact failing line on TDO mismatch.", ["FPL-006"]),
            RunSvfAsync));

        Registry.Register(new DelegateCommand<BsdlInspectRequest, BsdlDeviceModel>(
            new("bsdl.inspect", "bsdl", "Inspect an IEEE 1149.1 BSDL file offline.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-005"]),
            (req, _) => Task.FromResult(BsdlParser.ParseFile(req.BsdlPath))));

        Registry.Register(new DelegateCommand<OtpWriteRequest, Unit>(
            new("otp.write", "otp", "Program irreversible OTP/NVCM/eFuse memory.", AuthorizationTier.IrreversibleFuse, "Irreversible; disabled unless explicitly unlocked with token.", ["FPL-002"]),
            ProgramOtpAsync));
    }

    private CommandResult<HardwareCatalog> LoadCatalog(string? overlayPath)
    {
        var cat = HardwareCatalog.Default;
        if (string.IsNullOrWhiteSpace(overlayPath))
            return CommandResult<HardwareCatalog>.Ok(cat);
        if (!File.Exists(overlayPath))
            return CommandResult<HardwareCatalog>.Fail(CommandError.Validation("overlay_not_found", $"Catalog overlay '{overlayPath}' not found."));
        return cat.WithOverlayJson(File.ReadAllText(overlayPath));
    }

    private CommandResult<CatalogListResponse> ListCatalog(CatalogListRequest req) =>
        LoadCatalog(req.CatalogOverlayPath).Map(cat =>
        {
            string k = req.Kind.Trim().ToLowerInvariant();
            return new CatalogListResponse(
                k is "all" or "boards" ? cat.ListBoards() : [],
                k is "all" or "cables" ? cat.ListCables() : [],
                k is "all" or "fpgas" or "parts" ? cat.ListParts() : []);
        });

    private CommandResult<UsbDeviceInfo[]> ScanUsb(UsbScanRequest req)
    {
        return LoadCatalog(req.CatalogOverlayPath).Bind(cat =>
        {
            if (req.Simulate)
            {
                return CommandResult<UsbDeviceInfo[]>.Ok([
                    new UsbDeviceInfo(0x0403, 0x6010, 1, 2, "FTDI", "Simulated Dual RS232-HS", "SIM0001", "ft2232")
                ]);
            }
            var scan = UsbDeviceEnumerator.ScanUsb(cat);
            return scan.Map(list => list.ToArray());
        });
    }

    private static CommandResult<ImageInspectResponse> InspectImage(ImageInspectRequest req) =>
        ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType).Map(img =>
            new ImageInspectResponse(img.Format, img.TargetPartHint, img.ExpectedIdCode, img.TotalBytes,
                img.Segments.Count, img.PayloadSha256, img.Checksum16, img.Metadata));

    private CommandResult<(HardwareCatalog Catalog, CableDescriptor Cable, PartDescriptor? Part, BoardDescriptor? Board, uint ClockHz, string AdapterKey)>
        ResolveEndpoint(AdapterConnectionOptions conn)
    {
        var catRes = LoadCatalog(conn.CatalogOverlayPath);
        if (catRes.IsFailure)
            return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Fail(catRes.Error!);
        var cat = catRes.Value!;

        BoardDescriptor? board = null;
        if (!string.IsNullOrWhiteSpace(conn.BoardId))
        {
            board = cat.FindBoard(conn.BoardId);
            if (board is null)
            {
                return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Fail(
                    CommandError.Validation("unknown_board", $"Unknown board '{conn.BoardId}'. Use 'catalog boards' to list valid boards."));
            }
        }

        string cableId = conn.Simulate && string.IsNullOrWhiteSpace(conn.CableId) && board is null
            ? "simulated"
            : conn.UseXvc ? "xvc-client"
            : !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath) ? "ftdi-legacy"
            : !string.IsNullOrWhiteSpace(conn.CableId) ? conn.CableId!
            : !string.IsNullOrWhiteSpace(board?.CableId) ? board.CableId!
            : (conn.Simulate ? "simulated" : "ft2232");

        var cable = cat.FindCable(cableId);
        if (cable is null)
        {
            return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Fail(
                CommandError.Validation("unknown_cable", $"Unknown cable '{cableId}'. Use 'catalog cables' to list valid cables."));
        }

        PartDescriptor? part = null;
        if (!string.IsNullOrWhiteSpace(conn.PartId))
        {
            part = cat.FindPart(conn.PartId);
            if (part is null)
            {
                return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Fail(
                    CommandError.Validation("unknown_part", $"Unknown FPGA part '{conn.PartId}'."));
            }
        }
        else if (board is not null)
        {
            part = !string.IsNullOrWhiteSpace(board.PartId)
                ? cat.FindPart(board.PartId)
                : cat.FindPartByPackageOrModel(board.FpgaPartPackage);
        }

        uint effectiveClock = conn.FrequencyHz ?? board?.DefaultClockHz ?? cable.DefaultClockHz;
        if (effectiveClock == 0 || effectiveClock > cable.MaxClockHz)
        {
            return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Fail(
                CommandError.Validation("invalid_frequency",
                    $"Clock {effectiveClock} Hz exceeds cable '{cable.Id}' max {cable.MaxClockHz} Hz."));
        }

        string endpointId = conn.Simulate ? $"sim:{board?.Id ?? part?.Id ?? "dock"}"
            : conn.UseXvc ? $"xvc:{conn.RemoteIp ?? "127.0.0.1"}:{conn.RemotePort ?? 2542}"
            : !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath) ? $"libftdi:{conn.LegacyLibFtdiPath}:{conn.Serial ?? "default"}"
            : $"usb:{cable.Id}:{conn.VendorId ?? cable.VendorId ?? 0:X4}:{conn.ProductId ?? cable.ProductId ?? 0:X4}:{conn.Serial ?? "any"}:{conn.InterfaceChannel ?? cable.DefaultInterface ?? "A"}";

        string key = AdapterSessionPool.KeyFor(cable.DriverKind, endpointId);
        Log.Debug("Resolved adapter endpoint",
            ("adapter", key),
            ("cable", cable.Id),
            ("part", part?.Id ?? "auto"),
            ("clockHz", (long)effectiveClock));
        return CommandResult<(HardwareCatalog, CableDescriptor, PartDescriptor?, BoardDescriptor?, uint, string)>.Ok(
            (cat, cable, part, board, effectiveClock, key));
    }

    private CommandResult<ProgrammingPlan> CompilePlan(PlanCompileRequest req)
    {
        Result<(HardwareCatalog Catalog, CableDescriptor Cable, PartDescriptor? Part, BoardDescriptor? Board, uint ClockHz, string AdapterKey), CommandError> rf =
            ResolveEndpoint(req.Connection);

        Result<ProgrammingPlan, CommandError> compiled = rf
            .Ensure(ep => !(req.Operation == "flash.write" && ep.Board is { HasExternalFlash: false } && !req.ExternalFlash),
                ep => CommandError.Validation("no_external_flash", $"Board '{ep.Board!.Id}' declares no external flash."))
            .Ensure(ep => !(req.Operation == "sram.load" && ep.Part is not null && !ep.Part.Capabilities.HasFlag(DeviceCapabilities.SramLoad)),
                ep => CommandError.Validation("sram_unsupported", $"Part '{ep.Part!.Id}' does not support volatile SRAM loading."))
            .Bind(ep =>
            {
                AuthorizationTier tier = req.Operation switch
                {
                    "sram.load" or "device.reset" => AuthorizationTier.VolatileWrite,
                    "flash.write" or "flash.erase" or "flash.protect" => AuthorizationTier.PersistentWrite,
                    "svf.run" => AuthorizationTier.RawJtag,
                    "otp.write" => AuthorizationTier.IrreversibleFuse,
                    _ => AuthorizationTier.ReadOnly,
                };

                ParsedImage? image = null;
                if (!string.IsNullOrWhiteSpace(req.ImagePath))
                {
                    var parsed = ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType);
                    if (parsed.IsFailure)
                        return new Result<ProgrammingPlan, CommandError>(parsed.Error!);
                    image = parsed.Value!;
                }

                var qual = ep.Board?.Qualification ?? ep.Part?.Qualification ?? ep.Cable.Qualification;
                return new Result<ProgrammingPlan, CommandError>(new ProgrammingPlan(
                    req.Operation, tier, ep.AdapterKey, ep.Cable, ep.Part, ep.Board, ep.ClockHz,
                    image?.Format.ToString(), image?.TotalBytes, image?.PayloadSha256,
                    req.Operation.StartsWith("flash.", StringComparison.Ordinal) ? req.FlashOffset : null,
                    req.Verify, req.BulkErase, qual,
                    $"Plan [{req.Operation}] via {ep.Cable.Id} @ {ep.ClockHz} Hz ({qual})"));
            });

        return CommandResult<ProgrammingPlan>.FromRailwayResult(compiled);
    }

    private async Task<CommandResult<DoctorReport>> DoctorAsync(AdapterConnectionOptions conn, CancellationToken ct)
    {
        var epRes = ResolveEndpoint(conn);
        if (epRes.IsFailure) return CommandResult<DoctorReport>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(conn, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<DoctorReport>.Fail(openRes.Error!);
            await using var session = openRes.Value!;
            var chainRes = await JtagChainController.DiscoverChainAsync(session.Transport, token).ConfigureAwait(false);
            if (chainRes.IsFailure) return CommandResult<DoctorReport>.Fail(chainRes.Error!);

            return CommandResult<DoctorReport>.Ok(new DoctorReport(
                ep.AdapterKey,
                session.Transport.Capabilities,
                chainRes.Value!,
                $"Adapter '{ep.Cable.Id}' healthy; detected {chainRes.Value!.Count} TAP(s)."));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<DetectResponse>> DetectAsync(DetectRequest req, CancellationToken ct)
    {
        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<DetectResponse>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<DetectResponse>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var chainRes = await JtagChainController.DiscoverChainAsync(session.Transport, token).ConfigureAwait(false);
            if (chainRes.IsFailure) return CommandResult<DetectResponse>.Fail(chainRes.Error!);

            var matched = chainRes.Value!
                .Select(t => t.IdCode is uint id ? (ep.Catalog.MatchPartByIdCode(id)?.Id ?? $"unknown(0x{id:X8})") : "BYPASS")
                .ToArray();

            SpiFlashGeometry? flash = null;
            if (req.IncludeFlash)
            {
                var spiProvider = session.CreateSpiProvider();
                if (spiProvider is null)
                {
                    return CommandResult<DetectResponse>.Fail(CommandError.Validation("flash_probe_unavailable",
                        "Flash detection requires an attached direct SPI or JTAG-bridged SPI transport."));
                }
                var flashRes = await new SpiFlashEngine(spiProvider(), ep.Catalog).DetectAsync(token).ConfigureAwait(false);
                if (flashRes.IsFailure) return CommandResult<DetectResponse>.Fail(flashRes.Error!);
                flash = flashRes.Value;
            }

            return CommandResult<DetectResponse>.Ok(new DetectResponse(chainRes.Value!, matched, flash));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<SramLoadReceipt>> LoadSramAsync(SramLoadRequest req, CancellationToken ct)
    {
        var planRes = CompilePlan(new PlanCompileRequest("sram.load", req.Connection, req.ImagePath, req.FileType));
        if (planRes.IsFailure) return CommandResult<SramLoadReceipt>.Fail(planRes.Error!);
        var auth = authPolicy.Authorize(AuthorizationTier.VolatileWrite, "sram.load");
        if (auth.IsFailure) return CommandResult<SramLoadReceipt>.Fail(auth.Error!);

        var parsed = ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType);
        if (parsed.IsFailure) return CommandResult<SramLoadReceipt>.Fail(parsed.Error!);
        var image = parsed.Value!;
        var ep = ResolveEndpoint(req.Connection).Value;

        if (req.DryRun)
        {
            return CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
                ep.Part?.Id ?? "auto", image.ExpectedIdCode ?? 0, image.TotalBytes, image.PayloadSha256, 0, Verified: false));
        }

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<SramLoadReceipt>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var resolved = await ResolveTargetDeviceAsync(ep.Catalog, ep.Part, req.Connection, session, token).ConfigureAwait(false);
            if (resolved.IsFailure) return CommandResult<SramLoadReceipt>.Fail(resolved.Error!);
            var (device, _) = resolved.Value;

            if (device is not ISramProgrammable sramDev)
            {
                return CommandResult<SramLoadReceipt>.Fail(CommandError.Validation("sram_not_supported_by_driver",
                    $"Driver for '{device.Part.Id}' ({device.Qualification}) does not implement SRAM loading yet."));
            }

            return await sramDev.LoadSramAsync(image.ToContiguousBytes(), null, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<FlashWriteReceipt>> WriteFlashAsync(FlashWriteRequest req, CancellationToken ct)
    {
        var planRes = CompilePlan(new PlanCompileRequest("flash.write", req.Connection, req.ImagePath, req.FileType,
            req.Offset, req.BulkErase, req.Verify, req.ExternalFlash));
        if (planRes.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(planRes.Error!);
        var auth = authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.write");
        if (auth.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(auth.Error!);

        var parsed = ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType);
        if (parsed.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(parsed.Error!);
        byte[] payload = parsed.Value!.ToContiguousBytes();
        var ep = ResolveEndpoint(req.Connection).Value;

        if (req.DryRun)
        {
            var dummyGeom = new SpiFlashGeometry(0, 0, 0, "dry-run", "dry-run", Math.Max(payload.Length + req.Offset, 1), 256, 4096, 0x20, false, false, false, 0);
            return CommandResult<FlashWriteReceipt>.Ok(new FlashWriteReceipt(dummyGeom, req.Offset, payload.Length, req.Verify, parsed.Value.PayloadSha256));
        }

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var spiRes = await OpenSpiFromSessionAsync(ep.Catalog, ep.Part, req.Connection, req.BridgePath, req.SkipLoadBridge, session, token).ConfigureAwait(false);
            if (spiRes.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(spiRes.Error!);
            await using var spi = spiRes.Value!;

            var engine = new SpiFlashEngine(spi, ep.Catalog);
            var detect = await engine.DetectAsync(token).ConfigureAwait(false);
            if (detect.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(detect.Error!);

            var wr = await engine.WriteAndVerifyAsync(detect.Value!, req.Offset, payload, req.BulkErase, req.UnprotectFirst, req.Verify, null, token).ConfigureAwait(false);
            if (wr.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(wr.Error!);

            return CommandResult<FlashWriteReceipt>.Ok(new FlashWriteReceipt(
                detect.Value!, req.Offset, payload.Length, req.Verify, parsed.Value.PayloadSha256));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<FlashDumpReceipt>> DumpFlashAsync(FlashDumpRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.OutputPath))
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("missing_output_path", "Output path is required for flash.dump."));
        if (req.Length <= 0)
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("invalid_dump_length", "Dump length must be positive."));

        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<FlashDumpReceipt>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<FlashDumpReceipt>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var spiRes = await OpenSpiFromSessionAsync(ep.Catalog, ep.Part, req.Connection, req.BridgePath, req.SkipLoadBridge, session, token).ConfigureAwait(false);
            if (spiRes.IsFailure) return CommandResult<FlashDumpReceipt>.Fail(spiRes.Error!);
            await using var spi = spiRes.Value!;

            var engine = new SpiFlashEngine(spi, ep.Catalog);
            var detect = await engine.DetectAsync(token).ConfigureAwait(false);
            if (detect.IsFailure) return CommandResult<FlashDumpReceipt>.Fail(detect.Error!);

            var read = await engine.ReadAsync(detect.Value!, req.Offset, req.Length, null, token).ConfigureAwait(false);
            if (read.IsFailure) return CommandResult<FlashDumpReceipt>.Fail(read.Error!);

            await File.WriteAllBytesAsync(req.OutputPath, read.Value!, token).ConfigureAwait(false);
            string hash = Convert.ToHexStringLower(SHA256.HashData(read.Value!));
            return CommandResult<FlashDumpReceipt>.Ok(new FlashDumpReceipt(detect.Value!, req.Offset, read.Value!.Length, req.OutputPath, hash));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<Unit>> EraseFlashAsync(FlashEraseRequest req, CancellationToken ct)
    {
        var auth = authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.erase");
        if (auth.IsFailure) return auth;
        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<Unit>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<Unit>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var spiRes = await OpenSpiFromSessionAsync(ep.Catalog, ep.Part, req.Connection, req.BridgePath, req.SkipLoadBridge, session, token).ConfigureAwait(false);
            if (spiRes.IsFailure) return CommandResult<Unit>.Fail(spiRes.Error!);
            await using var spi = spiRes.Value!;

            var engine = new SpiFlashEngine(spi, ep.Catalog);
            var detect = await engine.DetectAsync(token).ConfigureAwait(false);
            if (detect.IsFailure) return CommandResult<Unit>.Fail(detect.Error!);

            var planRes = SpiFlashEngine.PlanWrite(detect.Value!, req.Offset, req.BulkErase ? detect.Value!.SizeBytes : req.Length, req.BulkErase);
            if (planRes.IsFailure) return CommandResult<Unit>.Fail(planRes.Error!);

            return await engine.EraseAsync(detect.Value!, planRes.Value!, req.UnprotectFirst, null, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<Unit>> ProtectFlashAsync(FlashProtectRequest req, CancellationToken ct)
    {
        var auth = authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.protect");
        if (auth.IsFailure) return auth;
        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<Unit>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<Unit>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var spiRes = await OpenSpiFromSessionAsync(ep.Catalog, ep.Part, req.Connection, req.BridgePath, req.SkipLoadBridge, session, token).ConfigureAwait(false);
            if (spiRes.IsFailure) return CommandResult<Unit>.Fail(spiRes.Error!);
            await using var spi = spiRes.Value!;

            var engine = new SpiFlashEngine(spi, ep.Catalog);
            var detect = await engine.DetectAsync(token).ConfigureAwait(false);
            if (detect.IsFailure) return CommandResult<Unit>.Fail(detect.Error!);
            return await engine.SetProtectionAsync(detect.Value!, req.Protect, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<Unit>> ResetDeviceAsync(AdapterConnectionOptions conn, CancellationToken ct)
    {
        var auth = authPolicy.Authorize(AuthorizationTier.VolatileWrite, "device.reset");
        if (auth.IsFailure) return auth;
        var epRes = ResolveEndpoint(conn);
        if (epRes.IsFailure) return CommandResult<Unit>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(conn, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<Unit>.Fail(openRes.Error!);
            await using var session = openRes.Value!;
            var devRes = await ResolveTargetDeviceAsync(ep.Catalog, ep.Part, conn, session, token).ConfigureAwait(false);
            if (devRes.IsFailure) return CommandResult<Unit>.Fail(devRes.Error!);
            return await devRes.Value.Device.ResetAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<DeviceInspectResponse>> InspectDeviceAsync(DeviceInspectRequest req, CancellationToken ct)
    {
        string aspect = req.Aspect.Trim().ToLowerInvariant();
        if (aspect is not ("dna" or "status" or "register"))
            return CommandResult<DeviceInspectResponse>.Fail(CommandError.Validation("unknown_inspect_aspect", $"Unknown inspect aspect '{req.Aspect}'."));

        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(openRes.Error!);
            await using var session = openRes.Value!;

            var devRes = await ResolveTargetDeviceAsync(ep.Catalog, ep.Part, req.Connection, session, token).ConfigureAwait(false);
            if (devRes.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(devRes.Error!);
            var device = devRes.Value.Device;

            var status = await device.ReadStatusAsync(token).ConfigureAwait(false);
            if (status.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(status.Error!);

            if (aspect == "dna")
            {
                if (device is not IDnaReadable dnaDev)
                    return CommandResult<DeviceInspectResponse>.Fail(CommandError.Validation("dna_unsupported", $"Device '{device.Part.Id}' does not support DNA read."));
                var dna = await dnaDev.ReadDnaAsync(token).ConfigureAwait(false);
                if (dna.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(dna.Error!);
                return CommandResult<DeviceInspectResponse>.Ok(new DeviceInspectResponse("dna", status.Value!.IdCode, null, dna.Value, $"DNA={dna.Value}"));
            }

            if (aspect == "register")
            {
                if (string.IsNullOrWhiteSpace(req.RegisterName))
                    return CommandResult<DeviceInspectResponse>.Fail(CommandError.Validation("missing_register_name", "Supply a register name."));
                if (device is not IRegisterReadable regDev)
                    return CommandResult<DeviceInspectResponse>.Fail(CommandError.Validation("register_unsupported", $"Device '{device.Part.Id}' does not support register reads."));
                var reg = await regDev.ReadRegisterAsync(req.RegisterName, token).ConfigureAwait(false);
                if (reg.IsFailure) return CommandResult<DeviceInspectResponse>.Fail(reg.Error!);
                return CommandResult<DeviceInspectResponse>.Ok(new DeviceInspectResponse("register", status.Value!.IdCode, reg.Value, null,
                    $"{req.RegisterName}=0x{reg.Value:X8}"));
            }

            return CommandResult<DeviceInspectResponse>.Ok(new DeviceInspectResponse(
                "status", status.Value!.IdCode, status.Value.RawStatus, null, status.Value.Summary));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<SvfRunReceipt>> RunSvfAsync(SvfRunRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.SvfPath) || !File.Exists(req.SvfPath))
            return CommandResult<SvfRunReceipt>.Fail(CommandError.Validation("svf_not_found", $"SVF file '{req.SvfPath}' not found."));

        string text = await File.ReadAllTextAsync(req.SvfPath, ct).ConfigureAwait(false);
        var planRes = SvfParser.Parse(text);
        if (planRes.IsFailure) return CommandResult<SvfRunReceipt>.Fail(planRes.Error!);

        var auth = authPolicy.Authorize(AuthorizationTier.RawJtag, "svf.run");
        if (auth.IsFailure) return CommandResult<SvfRunReceipt>.Fail(auth.Error!);

        string sha = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        if (req.DryRun)
            return CommandResult<SvfRunReceipt>.Ok(new SvfRunReceipt(planRes.Value!.Operations.Count, sha));

        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<SvfRunReceipt>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<SvfRunReceipt>.Fail(openRes.Error!);
            await using var session = openRes.Value!;
            var exec = await SvfExecutor.ExecuteAsync(planRes.Value!, session.Transport, token).ConfigureAwait(false);
            return exec.IsFailure
                ? CommandResult<SvfRunReceipt>.Fail(exec.Error!)
                : CommandResult<SvfRunReceipt>.Ok(new SvfRunReceipt(exec.Value, sha));
        }, ct).ConfigureAwait(false);
    }

    private async Task<CommandResult<Unit>> ProgramOtpAsync(OtpWriteRequest req, CancellationToken ct)
    {
        var auth = authPolicy.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", req.ConfirmationToken);
        if (auth.IsFailure) return auth;

        var parsed = ImageFormatRegistry.ParseFile(req.ImagePath);
        if (parsed.IsFailure) return CommandResult<Unit>.Fail(parsed.Error!);

        var epRes = ResolveEndpoint(req.Connection);
        if (epRes.IsFailure) return CommandResult<Unit>.Fail(epRes.Error!);
        var ep = epRes.Value;

        return await AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, async token =>
        {
            var openRes = await OpenJtagSessionAsync(req.Connection, ep.Cable, ep.ClockHz, token).ConfigureAwait(false);
            if (openRes.IsFailure) return CommandResult<Unit>.Fail(openRes.Error!);
            await using var session = openRes.Value!;
            var devRes = await ResolveTargetDeviceAsync(ep.Catalog, ep.Part, req.Connection, session, token).ConfigureAwait(false);
            if (devRes.IsFailure) return CommandResult<Unit>.Fail(devRes.Error!);
            if (devRes.Value.Device is not IOtpProgrammable otpDev)
                return CommandResult<Unit>.Fail(CommandError.Validation("otp_unsupported", $"Device '{devRes.Value.Device.Part.Id}' does not support OTP."));
            return await otpDev.ProgramOtpAsync(parsed.Value!.ToContiguousBytes(), req.ConfirmationToken, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async ValueTask<CommandResult<OpenSession>> OpenJtagSessionAsync(
        AdapterConnectionOptions conn,
        CableDescriptor cable,
        uint clockHz,
        CancellationToken ct)
    {
        IBatchedJtagTransport rawTransport;
        SimulatedSpiFlash? simFlash = null;

        if (conn.Simulate || cable.DriverKind == "simulated")
        {
            if (simulatedFactory is not null)
            {
                var ctx = simulatedFactory(conn);
                rawTransport = ctx.Jtag;
                simFlash = ctx.Flash;
            }
            else
            {
                simFlash = new SimulatedSpiFlash();
                rawTransport = conn.BoardId?.Contains("arty", StringComparison.OrdinalIgnoreCase) == true ||
                               conn.PartId?.StartsWith("xc", StringComparison.OrdinalIgnoreCase) == true
                    ? SimulatedJtagTransport.CreateArtix7(simFlash)
                    : SimulatedJtagTransport.CreateGowinDock(simFlash);
            }
        }
        else if (cable.DriverKind == "xvc")
        {
            var xvc = await XvcClientTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 2542, ct).ConfigureAwait(false);
            if (xvc.IsFailure) return CommandResult<OpenSession>.Fail(xvc.Error!);
            rawTransport = xvc.Value!;
        }
        else if (cable.DriverKind == "remote-bitbang")
        {
            var rbb = await RemoteBitbangTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 3335, ct).ConfigureAwait(false);
            if (rbb.IsFailure) return CommandResult<OpenSession>.Fail(rbb.Error!);
            rawTransport = rbb.Value!;
        }
        else if (cable.DriverKind == "ftdi-legacy")
        {
            var ftdi = LibFtdiMpsseTransport.Open(
                conn.LegacyLibFtdiPath ?? string.Empty,
                conn.VendorId ?? cable.VendorId ?? 0x0403,
                conn.ProductId ?? cable.ProductId ?? 0x6010,
                ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface),
                conn.Serial,
                clockHz);
            if (ftdi.IsFailure) return CommandResult<OpenSession>.Fail(ftdi.Error!);
            rawTransport = ftdi.Value!;
        }
        else if (cable.DriverKind is "ftdi-mpsse" or "ch347" or "dirty-jtag")
        {
            ushort vid = conn.VendorId ?? cable.VendorId ?? 0x0403;
            ushort pid = conn.ProductId ?? cable.ProductId ?? 0x6010;
            int iface = ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface) - 1;
            var usbRes = UsbDeviceEnumerator.OpenUsbDevice(vid, pid, iface, conn.Serial, conn.BusNumber, conn.DeviceAddress);
            if (usbRes.IsFailure) return CommandResult<OpenSession>.Fail(usbRes.Error!);

            if (cable.DriverKind == "ftdi-mpsse")
            {
                var mpsse = new FtdiMpsseUsbTransport(usbRes.Value!, cable.Id, iface + 1);
                var init = await mpsse.InitializeAsync(
                    clockHz, ct,
                    cable.MpsseLowVal ?? 0x08,
                    cable.MpsseLowDir ?? 0x0B,
                    cable.MpsseHighVal,
                    cable.MpsseHighDir).ConfigureAwait(false);
                if (init.IsFailure)
                {
                    await mpsse.DisposeAsync().ConfigureAwait(false);
                    return CommandResult<OpenSession>.Fail(init.Error!);
                }
                rawTransport = mpsse;
            }
            else if (cable.DriverKind == "ch347")
            {
                rawTransport = new Ch347JtagTransport(usbRes.Value!);
            }
            else
            {
                rawTransport = new DirtyJtagTransport(usbRes.Value!);
            }
        }
        else
        {
            return CommandResult<OpenSession>.Fail(CommandError.Validation("cable_transport_not_enabled",
                $"Cable '{cable.Id}' ({cable.DriverKind}, {cable.Qualification}) requires physical probe driver setup or --simulate."));
        }

        var clkRes = await rawTransport.SetClockHzAsync(clockHz, ct).ConfigureAwait(false);
        if (clkRes.IsFailure)
        {
            await rawTransport.DisposeAsync().ConfigureAwait(false);
            return CommandResult<OpenSession>.Fail(clkRes.Error!);
        }

        IBatchedJtagTransport finalTransport = rawTransport;
        if (!string.IsNullOrWhiteSpace(conn.TracePath))
        {
            var fs = new FileStream(conn.TracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var sw = new StreamWriter(fs) { AutoFlush = true };
            finalTransport = new TracingJtagTransport(rawTransport, sw, conn.BoardId ?? conn.PartId ?? "target", ownsWriter: true);
        }

        return CommandResult<OpenSession>.Ok(new OpenSession(finalTransport, simFlash));
    }

    private static async ValueTask<CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>> ResolveTargetDeviceAsync(
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        OpenSession session,
        CancellationToken ct)
    {
        var chainRes = await JtagChainController.DiscoverChainAsync(session.Transport, ct).ConfigureAwait(false);
        if (chainRes.IsFailure)
            return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(chainRes.Error!);

        var taps = chainRes.Value!;
        if (taps.Count == 0)
            return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(CommandError.Execution("no_jtag_taps", "No TAP devices found on JTAG chain."));

        int selectedIdx = conn.IndexChain ?? 0;
        if (selectedIdx < 0 || selectedIdx >= taps.Count)
        {
            return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(CommandError.Validation("invalid_chain_index",
                $"--index-chain {selectedIdx} is out of range for discovered chain of {taps.Count} TAP(s)."));
        }

        PartDescriptor? targetPart = declaredPart;
        if (targetPart is null && taps[selectedIdx].IdCode is uint discoveredId)
            targetPart = catalog.MatchPartByIdCode(discoveredId);

        if (targetPart is null)
        {
            return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(CommandError.Validation("unrecognized_fpga_idcode",
                $"Discovered TAP[{selectedIdx}] IDCODE 0x{taps[selectedIdx].IdCode ?? 0:X8} is not in the catalog; specify --part or --catalog-overlay."));
        }

        JtagChainSelection? chainSelection = null;
        if (taps.Count > 1)
        {
            var miscMap = new Dictionary<uint, JtagChainDevice>();
            if (conn.MiscDevices is not null)
            {
                foreach (string spec in conn.MiscDevices)
                {
                    var parsedMisc = JtagChainSelection.ParseMiscDevice(spec);
                    if (parsedMisc.IsFailure)
                        return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(parsedMisc.Error!);
                    miscMap[parsedMisc.Value!.IdCode] = parsedMisc.Value!;
                }
            }

            var chainDevs = new JtagChainDevice[taps.Count];
            for (int i = 0; i < taps.Count; i++)
            {
                uint id = taps[i].IdCode ?? 0;
                if (i == selectedIdx)
                    chainDevs[i] = new JtagChainDevice(id, targetPart.IrWidth, targetPart.Id);
                else if (miscMap.TryGetValue(id, out var misc))
                    chainDevs[i] = misc;
                else if (catalog.MatchPartByIdCode(id) is PartDescriptor neighborPart)
                    chainDevs[i] = new JtagChainDevice(id, neighborPart.IrWidth, neighborPart.Id);
                else
                {
                    return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Fail(CommandError.Validation("unknown_neighbor_tap",
                        $"Neighbor TAP[{i}] IDCODE 0x{id:X8} IR width is unknown; supply --misc-device 0x{id:X8},<irlen>."));
                }
            }
            chainSelection = new JtagChainSelection(chainDevs, selectedIdx);
        }

        var device = DeviceFactory.Create(targetPart, session.Transport, chainSelection, session.CreateSpiProvider());
        return CommandResult<(IFpgaDevice, JtagChainSelection?)>.Ok((device, chainSelection));
    }

    private static async ValueTask<CommandResult<ISpiTransport>> OpenSpiFromSessionAsync(
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        OpenSession session,
        CancellationToken ct)
    {
        var devRes = await ResolveTargetDeviceAsync(catalog, declaredPart, conn, session, ct).ConfigureAwait(false);
        if (devRes.IsFailure) return CommandResult<ISpiTransport>.Fail(devRes.Error!);

        var device = devRes.Value.Device;
        if (device is not ISpiBridgeProvider bridgeProvider)
            return CommandResult<ISpiTransport>.Fail(CommandError.Validation("spi_bridge_unsupported", $"Device '{device.Part.Id}' does not support SPI flash bridging."));

        ReadOnlyMemory<byte>? bridgeBytes = null;
        if (!skipLoadBridge && !string.IsNullOrWhiteSpace(bridgePath))
        {
            var bridgeImg = BridgeBitstreamStore.ResolveAndParse(bridgePath, device.Part.DefaultBridgeName);
            if (bridgeImg.IsFailure) return CommandResult<ISpiTransport>.Fail(bridgeImg.Error!);
            bridgeBytes = bridgeImg.Value!.ToContiguousBytes();
        }

        return await bridgeProvider.OpenSpiBridgeAsync(new BridgeSelection(bridgePath, skipLoadBridge), bridgeBytes, null, ct).ConfigureAwait(false);
    }

    private static int ParseFtdiInterface(string? channel) =>
        (channel ?? "A").Trim().ToUpperInvariant() switch
        {
            "A" or "0" or "1" => 1,
            "B" or "2" => 2,
            "C" or "3" => 3,
            "D" or "4" => 4,
            _ => 1,
        };

    private sealed class OpenSession : IAsyncDisposable
    {
        public IBatchedJtagTransport Transport { get; }
        private readonly SimulatedSpiFlash? simFlash;

        public OpenSession(IBatchedJtagTransport transport, SimulatedSpiFlash? simFlash)
        {
            Transport = transport;
            this.simFlash = simFlash;
        }

        public Func<ISpiTransport>? CreateSpiProvider() =>
            simFlash is null ? null : () => simFlash;

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    private sealed class DelegateCommand<TRequest, TResponse>(
        CommandDescriptor descriptor,
        Func<TRequest, CancellationToken, Task<CommandResult<TResponse>>> handler)
        : ITypedCommand<TRequest, TResponse>
    {
        public CommandDescriptor Descriptor => descriptor;
        public async Task<CommandResult<TResponse>> ExecuteAsync(TRequest request, CancellationToken cancellationToken)
        {
            using var stage = Log.Stage($"command.{descriptor.Id}",
                ("command", descriptor.Id),
                ("tier", descriptor.RequiredTier.ToString()));
            try
            {
                var result = await handler(request, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    Log.Success($"Completed {descriptor.Id}", ("command", descriptor.Id));
                }
                else
                {
                    var err = result.Error!;
                    if (err.Phase is "validate" or "authorize")
                    {
                        Log.Warn($"Rejected {descriptor.Id}: {err.Message}",
                            ("command", descriptor.Id),
                            ("code", err.Code),
                            ("phase", err.Phase));
                    }
                    else
                    {
                        Log.Error($"Failed {descriptor.Id}: {err.Message}",
                            ("command", descriptor.Id),
                            ("code", err.Code),
                            ("phase", err.Phase ?? "execute"),
                            ("outcomeUnknown", err.OutcomeUnknown));
                    }
                }
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Unhandled fault in {descriptor.Id}", ("command", descriptor.Id));
                throw;
            }
        }
    }
}
