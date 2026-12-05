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

    private sealed record ResolvedEndpoint(
        HardwareCatalog Catalog,
        CableDescriptor Cable,
        PartDescriptor? Part,
        BoardDescriptor? Board,
        uint ClockHz,
        string AdapterKey);

    private CommandResult<ResolvedEndpoint> ResolveEndpoint(AdapterConnectionOptions conn)
    {
        Result<ResolvedEndpoint, CommandError> res = LoadCatalog(conn.CatalogOverlayPath)
            .ToRailwayResult()
            .Bind(cat =>
            {
                if (string.IsNullOrWhiteSpace(conn.BoardId))
                    return new Result<(HardwareCatalog Cat, BoardDescriptor? Board), CommandError>((cat, null));
                var board = cat.FindBoard(conn.BoardId);
                return board is not null
                    ? new Result<(HardwareCatalog Cat, BoardDescriptor? Board), CommandError>((cat, board))
                    : new Result<(HardwareCatalog Cat, BoardDescriptor? Board), CommandError>(
                        CommandError.Validation("unknown_board", $"Unknown board '{conn.BoardId}'. Use 'catalog boards' to list valid boards."));
            })
            .Bind(ctx =>
            {
                string cableId = conn.Simulate && string.IsNullOrWhiteSpace(conn.CableId) && ctx.Board is null
                    ? "simulated"
                    : conn.UseXvc ? "xvc-client"
                    : !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath) ? "ftdi-legacy"
                    : !string.IsNullOrWhiteSpace(conn.CableId) ? conn.CableId!
                    : !string.IsNullOrWhiteSpace(ctx.Board?.CableId) ? ctx.Board.CableId!
                    : (conn.Simulate ? "simulated" : "ft2232");

                var cable = ctx.Cat.FindCable(cableId);
                return cable is not null
                    ? new Result<(HardwareCatalog Cat, BoardDescriptor? Board, CableDescriptor Cable), CommandError>((ctx.Cat, ctx.Board, cable))
                    : new Result<(HardwareCatalog Cat, BoardDescriptor? Board, CableDescriptor Cable), CommandError>(
                        CommandError.Validation("unknown_cable", $"Unknown cable '{cableId}'. Use 'catalog cables' to list valid cables."));
            })
            .Bind(ctx =>
            {
                if (!string.IsNullOrWhiteSpace(conn.PartId))
                {
                    var explicitPart = ctx.Cat.FindPart(conn.PartId);
                    return explicitPart is not null
                        ? new Result<(HardwareCatalog Cat, BoardDescriptor? Board, CableDescriptor Cable, PartDescriptor? Part), CommandError>((ctx.Cat, ctx.Board, ctx.Cable, explicitPart))
                        : new Result<(HardwareCatalog Cat, BoardDescriptor? Board, CableDescriptor Cable, PartDescriptor? Part), CommandError>(
                            CommandError.Validation("unknown_part", $"Unknown FPGA part '{conn.PartId}'."));
                }

                PartDescriptor? boardPart = ctx.Board is null
                    ? null
                    : !string.IsNullOrWhiteSpace(ctx.Board.PartId)
                        ? ctx.Cat.FindPart(ctx.Board.PartId)
                        : ctx.Cat.FindPartByPackageOrModel(ctx.Board.FpgaPartPackage);
                return new Result<(HardwareCatalog Cat, BoardDescriptor? Board, CableDescriptor Cable, PartDescriptor? Part), CommandError>((ctx.Cat, ctx.Board, ctx.Cable, boardPart));
            })
            .Map(ctx =>
            {
                uint effectiveClock = conn.FrequencyHz ?? ctx.Board?.DefaultClockHz ?? ctx.Cable.DefaultClockHz;
                return (ctx.Cat, ctx.Board, ctx.Cable, ctx.Part, ClockHz: effectiveClock);
            })
            .Ensure(
                ctx => ctx.ClockHz > 0 && ctx.ClockHz <= ctx.Cable.MaxClockHz,
                ctx => CommandError.Validation("invalid_frequency",
                    $"Clock {ctx.ClockHz} Hz exceeds cable '{ctx.Cable.Id}' max {ctx.Cable.MaxClockHz} Hz."))
            .Map(ctx =>
            {
                string endpointId = conn.Simulate ? $"sim:{ctx.Board?.Id ?? ctx.Part?.Id ?? "dock"}"
                    : conn.UseXvc ? $"xvc:{conn.RemoteIp ?? "127.0.0.1"}:{conn.RemotePort ?? 2542}"
                    : !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath) ? $"libftdi:{conn.LegacyLibFtdiPath}:{conn.Serial ?? "default"}"
                    : $"usb:{ctx.Cable.Id}:{conn.VendorId ?? ctx.Cable.VendorId ?? 0:X4}:{conn.ProductId ?? ctx.Cable.ProductId ?? 0:X4}:{conn.Serial ?? "any"}:{conn.InterfaceChannel ?? ctx.Cable.DefaultInterface ?? "A"}";

                string key = AdapterSessionPool.KeyFor(ctx.Cable.DriverKind, endpointId);
                return new ResolvedEndpoint(ctx.Cat, ctx.Cable, ctx.Part, ctx.Board, ctx.ClockHz, key);
            })
            .Tap(ep => Log.Debug("Resolved adapter endpoint",
                ("adapter", ep.AdapterKey),
                ("cable", ep.Cable.Id),
                ("part", ep.Part?.Id ?? "auto"),
                ("clockHz", (long)ep.ClockHz)));

        return CommandResult<ResolvedEndpoint>.FromRailwayResult(res);
    }

    private CommandResult<ProgrammingPlan> CompilePlan(PlanCompileRequest req)
    {
        Result<ProgrammingPlan, CommandError> compiled = ResolveEndpoint(req.Connection)
            .ToRailwayResult()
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

                Result<ParsedImage?, CommandError> imgRes = string.IsNullOrWhiteSpace(req.ImagePath)
                    ? new Result<ParsedImage?, CommandError>((ParsedImage?)null)
                    : ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType).ToRailwayResult().Map(img => (ParsedImage?)img);

                return imgRes.Map(image =>
                {
                    var qual = ep.Board?.Qualification ?? ep.Part?.Qualification ?? ep.Cable.Qualification;
                    return new ProgrammingPlan(
                        req.Operation, tier, ep.AdapterKey, ep.Cable, ep.Part, ep.Board, ep.ClockHz,
                        image?.Format.ToString(), image?.TotalBytes, image?.PayloadSha256,
                        req.Operation.StartsWith("flash.", StringComparison.Ordinal) ? req.FlashOffset : null,
                        req.Verify, req.BulkErase, qual,
                        $"Plan [{req.Operation}] via {ep.Cable.Id} @ {ep.ClockHz} Hz ({qual})");
                });
            });

        return CommandResult<ProgrammingPlan>.FromRailwayResult(compiled);
    }

    private Task<CommandResult<T>> ExecuteWithJtagAsync<T>(
        ResolvedEndpoint ep,
        AdapterConnectionOptions conn,
        Func<OpenSession, CancellationToken, Task<CommandResult<T>>> action,
        CancellationToken ct) =>
        AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, token =>
            OpenJtagSessionAsync(conn, ep.Cable, ep.ClockHz, token)
                .BindTaskAsync(async session =>
                {
                    await using (session)
                        return await action(session, token).ConfigureAwait(false);
                }), ct);

    private Task<CommandResult<T>> ExecuteWithSpiAsync<T>(
        ResolvedEndpoint ep,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        Func<SpiFlashEngine, SpiFlashGeometry, CancellationToken, ValueTask<CommandResult<T>>> action,
        CancellationToken ct) =>
        ExecuteWithJtagAsync(ep, conn, (session, token) =>
            OpenSpiFromSessionAsync(ep.Catalog, ep.Part, conn, bridgePath, skipLoadBridge, session, token)
                .BindAsync(async spi =>
                {
                    await using (spi)
                    {
                        var engine = new SpiFlashEngine(spi, ep.Catalog);
                        return await engine.DetectAsync(token)
                            .BindAsync(geom => action(engine, geom, token))
                            .ConfigureAwait(false);
                    }
                }).AsTask(), ct);

    private Task<CommandResult<DoctorReport>> DoctorAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        ResolveEndpoint(conn).BindAsync(ep =>
            ExecuteWithJtagAsync(ep, conn, (session, token) =>
                JtagChainController.DiscoverChainAsync(session.Transport, token)
                    .MapAsync(taps => new DoctorReport(
                        ep.AdapterKey,
                        session.Transport.Capabilities,
                        taps,
                        $"Adapter '{ep.Cable.Id}' healthy; detected {taps.Count} TAP(s)."))
                    .AsTask(), ct));

    private Task<CommandResult<DetectResponse>> DetectAsync(DetectRequest req, CancellationToken ct) =>
        ResolveEndpoint(req.Connection).BindAsync(ep =>
            ExecuteWithJtagAsync(ep, req.Connection, (session, token) =>
                JtagChainController.DiscoverChainAsync(session.Transport, token)
                    .BindAsync(async taps =>
                    {
                        var matched = taps
                            .Select(t => t.IdCode is uint id ? (ep.Catalog.MatchPartByIdCode(id)?.Id ?? $"unknown(0x{id:X8})") : "BYPASS")
                            .ToArray();

                        if (!req.IncludeFlash)
                            return CommandResult<DetectResponse>.Ok(new DetectResponse(taps, matched, null));

                        var spiProvider = session.CreateSpiProvider();
                        if (spiProvider is null)
                        {
                            return CommandResult<DetectResponse>.Fail(CommandError.Validation("flash_probe_unavailable",
                                "Flash detection requires an attached direct SPI or JTAG-bridged SPI transport."));
                        }

                        return await new SpiFlashEngine(spiProvider(), ep.Catalog)
                            .DetectAsync(token)
                            .MapAsync(flash => new DetectResponse(taps, matched, flash))
                            .ConfigureAwait(false);
                    }).AsTask(), ct));

    private Task<CommandResult<SramLoadReceipt>> LoadSramAsync(SramLoadRequest req, CancellationToken ct) =>
        CompilePlan(new PlanCompileRequest("sram.load", req.Connection, req.ImagePath, req.FileType))
            .Bind(_ => authPolicy.Authorize(AuthorizationTier.VolatileWrite, "sram.load"))
            .Bind(_ => ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType))
            .Bind(image => ResolveEndpoint(req.Connection).Map(ep => (Image: image, Endpoint: ep)))
            .BindAsync(ctx => req.DryRun
                ? Task.FromResult(CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
                    ctx.Endpoint.Part?.Id ?? "auto",
                    ctx.Image.ExpectedIdCode ?? 0,
                    ctx.Image.TotalBytes,
                    ctx.Image.PayloadSha256,
                    0,
                    Verified: false)))
                : ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                    ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                        .EnsureAsync(
                            target => target.Device is ISramProgrammable,
                            target => CommandError.Validation("sram_not_supported_by_driver",
                                $"Driver for '{target.Device.Part.Id}' ({target.Device.Qualification}) does not implement SRAM loading yet."))
                        .BindAsync(target => ((ISramProgrammable)target.Device).LoadSramAsync(ctx.Image.ToContiguousBytes(), null, token))
                        .AsTask(), ct));

    private Task<CommandResult<FlashWriteReceipt>> WriteFlashAsync(FlashWriteRequest req, CancellationToken ct) =>
        CompilePlan(new PlanCompileRequest("flash.write", req.Connection, req.ImagePath, req.FileType,
                req.Offset, req.BulkErase, req.Verify, req.ExternalFlash))
            .Bind(_ => authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.write"))
            .Bind(_ => ImageFormatRegistry.ParseFile(req.ImagePath, req.FileType))
            .Bind(image => ResolveEndpoint(req.Connection).Map(ep => (Image: image, Payload: image.ToContiguousBytes(), Endpoint: ep)))
            .BindAsync(ctx =>
            {
                if (req.DryRun)
                {
                    var dummyGeom = new SpiFlashGeometry(0, 0, 0, "dry-run", "dry-run", Math.Max(ctx.Payload.Length + req.Offset, 1), 256, 4096, 0x20, false, false, false, 0);
                    return Task.FromResult(CommandResult<FlashWriteReceipt>.Ok(
                        new FlashWriteReceipt(dummyGeom, req.Offset, ctx.Payload.Length, req.Verify, ctx.Image.PayloadSha256)));
                }

                return ExecuteWithSpiAsync(ctx.Endpoint, req.Connection, req.BridgePath, req.SkipLoadBridge,
                    (engine, geom, token) =>
                        engine.WriteAndVerifyAsync(geom, req.Offset, ctx.Payload, req.BulkErase, req.UnprotectFirst, req.Verify, null, token)
                            .MapAsync(_ => new FlashWriteReceipt(geom, req.Offset, ctx.Payload.Length, req.Verify, ctx.Image.PayloadSha256)),
                    ct);
            });

    private Task<CommandResult<FlashDumpReceipt>> DumpFlashAsync(FlashDumpRequest req, CancellationToken ct) =>
        CommandResult<FlashDumpRequest>.Ok(req)
            .Ensure(r => !string.IsNullOrWhiteSpace(r.OutputPath),
                CommandError.Validation("missing_output_path", "Output path is required for flash.dump."))
            .Ensure(r => r.Length > 0,
                CommandError.Validation("invalid_dump_length", "Dump length must be positive."))
            .Bind(r => ResolveEndpoint(r.Connection))
            .BindAsync(ep => ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                async (engine, geom, token) =>
                {
                    var readRes = await engine.ReadAsync(geom, req.Offset, req.Length, null, token).ConfigureAwait(false);
                    if (readRes.IsFailure)
                        return CommandResult<FlashDumpReceipt>.Fail(readRes.Error!);

                    byte[] bytes = readRes.Value!;
                    await File.WriteAllBytesAsync(req.OutputPath, bytes, token).ConfigureAwait(false);
                    string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    return CommandResult<FlashDumpReceipt>.Ok(new FlashDumpReceipt(geom, req.Offset, bytes.Length, req.OutputPath, hash));
                }, ct));

    private Task<CommandResult<Unit>> EraseFlashAsync(FlashEraseRequest req, CancellationToken ct) =>
        authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.erase")
            .Bind(_ => ResolveEndpoint(req.Connection))
            .BindAsync(ep => ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                (engine, geom, token) =>
                    SpiFlashEngine.PlanWrite(geom, req.Offset, req.BulkErase ? geom.SizeBytes : req.Length, req.BulkErase)
                        .BindValueTaskAsync(plan => engine.EraseAsync(geom, plan, req.UnprotectFirst, null, token)),
                ct));

    private Task<CommandResult<Unit>> ProtectFlashAsync(FlashProtectRequest req, CancellationToken ct) =>
        authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.protect")
            .Bind(_ => ResolveEndpoint(req.Connection))
            .BindAsync(ep => ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                (engine, geom, token) => engine.SetProtectionAsync(geom, req.Protect, token),
                ct));

    private Task<CommandResult<Unit>> ResetDeviceAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        authPolicy.Authorize(AuthorizationTier.VolatileWrite, "device.reset")
            .Bind(_ => ResolveEndpoint(conn))
            .BindAsync(ep => ExecuteWithJtagAsync(ep, conn, (session, token) =>
                ResolveTargetDeviceAsync(ep.Catalog, ep.Part, conn, session, token)
                    .BindAsync(target => target.Device.ResetAsync(token))
                    .AsTask(), ct));

    private Task<CommandResult<DeviceInspectResponse>> InspectDeviceAsync(DeviceInspectRequest req, CancellationToken ct)
    {
        string aspect = req.Aspect.Trim().ToLowerInvariant();
        return CommandResult<string>.Ok(aspect)
            .Ensure(a => a is "dna" or "status" or "register",
                CommandError.Validation("unknown_inspect_aspect", $"Unknown inspect aspect '{req.Aspect}'."))
            .Bind(a => ResolveEndpoint(req.Connection).Map(ep => (Aspect: a, Endpoint: ep)))
            .BindAsync(ctx => ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                    .BindAsync(target => target.Device.ReadStatusAsync(token).MapAsync(status => (target.Device, Status: status)))
                    .BindAsync(st => ctx.Aspect switch
                    {
                        "dna" => st.Device is IDnaReadable dnaDev
                            ? dnaDev.ReadDnaAsync(token).MapAsync(dna =>
                                new DeviceInspectResponse("dna", st.Status.IdCode, null, dna, $"DNA={dna}"))
                            : ValueTask.FromResult(CommandResult<DeviceInspectResponse>.Fail(
                                CommandError.Validation("dna_unsupported", $"Device '{st.Device.Part.Id}' does not support DNA read."))),
                        "register" => string.IsNullOrWhiteSpace(req.RegisterName)
                            ? ValueTask.FromResult(CommandResult<DeviceInspectResponse>.Fail(
                                CommandError.Validation("missing_register_name", "Supply a register name.")))
                            : st.Device is IRegisterReadable regDev
                                ? regDev.ReadRegisterAsync(req.RegisterName, token).MapAsync(reg =>
                                    new DeviceInspectResponse("register", st.Status.IdCode, reg, null, $"{req.RegisterName}=0x{reg:X8}"))
                                : ValueTask.FromResult(CommandResult<DeviceInspectResponse>.Fail(
                                    CommandError.Validation("register_unsupported", $"Device '{st.Device.Part.Id}' does not support register reads."))),
                        _ => ValueTask.FromResult(CommandResult<DeviceInspectResponse>.Ok(
                            new DeviceInspectResponse("status", st.Status.IdCode, st.Status.RawStatus, null, st.Status.Summary)))
                    })
                    .AsTask(), ct));
    }

    private Task<CommandResult<SvfRunReceipt>> RunSvfAsync(SvfRunRequest req, CancellationToken ct) =>
        CommandResult<SvfRunRequest>.Ok(req)
            .Ensure(r => !string.IsNullOrWhiteSpace(r.SvfPath) && File.Exists(r.SvfPath),
                r => CommandError.Validation("svf_not_found", $"SVF file '{r.SvfPath}' not found."))
            .BindAsync(async r =>
            {
                string text = await File.ReadAllTextAsync(r.SvfPath, ct).ConfigureAwait(false);
                string sha = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
                return SvfParser.Parse(text).Map(plan => (Plan: plan, Sha: sha));
            })
            .BindAsync(parsed => authPolicy.Authorize(AuthorizationTier.RawJtag, "svf.run").Map(_ => parsed))
            .BindAsync(parsed => req.DryRun
                ? Task.FromResult(CommandResult<SvfRunReceipt>.Ok(new SvfRunReceipt(parsed.Plan.Operations.Count, parsed.Sha)))
                : ResolveEndpoint(req.Connection).BindAsync(ep =>
                    ExecuteWithJtagAsync(ep, req.Connection, (session, token) =>
                        SvfExecutor.ExecuteAsync(parsed.Plan, session.Transport, token)
                            .MapAsync(ops => new SvfRunReceipt(ops, parsed.Sha))
                            .AsTask(), ct)));

    private Task<CommandResult<Unit>> ProgramOtpAsync(OtpWriteRequest req, CancellationToken ct) =>
        authPolicy.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", req.ConfirmationToken)
            .Bind(_ => ImageFormatRegistry.ParseFile(req.ImagePath))
            .Bind(image => ResolveEndpoint(req.Connection).Map(ep => (Image: image, Endpoint: ep)))
            .BindAsync(ctx => ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                    .EnsureAsync(
                        target => target.Device is IOtpProgrammable,
                        target => CommandError.Validation("otp_unsupported", $"Device '{target.Device.Part.Id}' does not support OTP."))
                    .BindAsync(target => ((IOtpProgrammable)target.Device).ProgramOtpAsync(ctx.Image.ToContiguousBytes(), req.ConfirmationToken, token))
                    .AsTask(), ct));

    private async ValueTask<CommandResult<OpenSession>> OpenJtagSessionAsync(
        AdapterConnectionOptions conn,
        CableDescriptor cable,
        uint clockHz,
        CancellationToken ct)
    {
        SimulatedSpiFlash? simFlash = null;
        CommandResult<IBatchedJtagTransport> transportRes;

        if (conn.Simulate || cable.DriverKind == "simulated")
        {
            if (simulatedFactory is not null)
            {
                var ctx = simulatedFactory(conn);
                simFlash = ctx.Flash;
                transportRes = CommandResult<IBatchedJtagTransport>.Ok(ctx.Jtag);
            }
            else
            {
                simFlash = new SimulatedSpiFlash();
                transportRes = CommandResult<IBatchedJtagTransport>.Ok(
                    conn.BoardId?.Contains("arty", StringComparison.OrdinalIgnoreCase) == true ||
                    conn.PartId?.StartsWith("xc", StringComparison.OrdinalIgnoreCase) == true
                        ? SimulatedJtagTransport.CreateArtix7(simFlash)
                        : SimulatedJtagTransport.CreateGowinDock(simFlash));
            }
        }
        else if (cable.DriverKind == "xvc")
        {
            transportRes = (await XvcClientTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 2542, ct).ConfigureAwait(false))
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind == "remote-bitbang")
        {
            transportRes = (await RemoteBitbangTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 3335, ct).ConfigureAwait(false))
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind == "ftdi-legacy")
        {
            transportRes = LibFtdiMpsseTransport.Open(
                    conn.LegacyLibFtdiPath ?? string.Empty,
                    conn.VendorId ?? cable.VendorId ?? 0x0403,
                    conn.ProductId ?? cable.ProductId ?? 0x6010,
                    ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface),
                    conn.Serial,
                    clockHz)
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind is "ftdi-mpsse" or "ch347" or "dirty-jtag")
        {
            ushort vid = conn.VendorId ?? cable.VendorId ?? 0x0403;
            ushort pid = conn.ProductId ?? cable.ProductId ?? 0x6010;
            int iface = ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface) - 1;
            var usbRes = UsbDeviceEnumerator.OpenUsbDevice(vid, pid, iface, conn.Serial, conn.BusNumber, conn.DeviceAddress);
            transportRes = await usbRes.BindValueTaskAsync<IBatchedJtagTransport>(async usb =>
            {
                if (cable.DriverKind == "ftdi-mpsse")
                {
                    var mpsse = new FtdiMpsseUsbTransport(usb, cable.Id, iface + 1);
                    return await mpsse.InitializeAsync(
                            clockHz, ct,
                            cable.MpsseLowVal ?? 0x08,
                            cable.MpsseLowDir ?? 0x0B,
                            cable.MpsseHighVal,
                            cable.MpsseHighDir)
                        .TapErrorAsync(_ => mpsse.DisposeAsync())
                        .MapAsync(_ => (IBatchedJtagTransport)mpsse)
                        .ConfigureAwait(false);
                }

                return CommandResult<IBatchedJtagTransport>.Ok(
                    cable.DriverKind == "ch347" ? new Ch347JtagTransport(usb) : new DirtyJtagTransport(usb));
            }).ConfigureAwait(false);
        }
        else
        {
            transportRes = CommandResult<IBatchedJtagTransport>.Fail(CommandError.Validation("cable_transport_not_enabled",
                $"Cable '{cable.Id}' ({cable.DriverKind}, {cable.Qualification}) requires physical probe driver setup or --simulate."));
        }

        return await transportRes.BindValueTaskAsync(rawTransport =>
            rawTransport.SetClockHzAsync(clockHz, ct)
                .TapErrorAsync(_ => rawTransport.DisposeAsync())
                .MapAsync(_ =>
                {
                    IBatchedJtagTransport finalTransport = rawTransport;
                    if (!string.IsNullOrWhiteSpace(conn.TracePath))
                    {
                        var fs = new FileStream(conn.TracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        var sw = new StreamWriter(fs) { AutoFlush = true };
                        finalTransport = new TracingJtagTransport(rawTransport, sw, conn.BoardId ?? conn.PartId ?? "target", ownsWriter: true);
                    }
                    return new OpenSession(finalTransport, simFlash);
                })).ConfigureAwait(false);
    }

    private static ValueTask<CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>> ResolveTargetDeviceAsync(
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        OpenSession session,
        CancellationToken ct) =>
        JtagChainController.DiscoverChainAsync(session.Transport, ct)
            .EnsureAsync(taps => taps.Count > 0,
                CommandError.Execution("no_jtag_taps", "No TAP devices found on JTAG chain."))
            .EnsureAsync(
                taps => (conn.IndexChain ?? 0) is int idx && idx >= 0 && idx < taps.Count,
                taps => CommandError.Validation("invalid_chain_index",
                    $"--index-chain {conn.IndexChain ?? 0} is out of range for discovered chain of {taps.Count} TAP(s)."))
            .BindAsync(taps =>
            {
                int selectedIdx = conn.IndexChain ?? 0;
                PartDescriptor? targetPart = declaredPart;
                if (targetPart is null && taps[selectedIdx].IdCode is uint discoveredId)
                    targetPart = catalog.MatchPartByIdCode(discoveredId);

                if (targetPart is null)
                {
                    return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(
                        CommandError.Validation("unrecognized_fpga_idcode",
                            $"Discovered TAP[{selectedIdx}] IDCODE 0x{taps[selectedIdx].IdCode ?? 0:X8} is not in the catalog; specify --part or --catalog-overlay.")));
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
                                return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(parsedMisc.Error!));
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
                            return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(
                                CommandError.Validation("unknown_neighbor_tap",
                                    $"Neighbor TAP[{i}] IDCODE 0x{id:X8} IR width is unknown; supply --misc-device 0x{id:X8},<irlen>.")));
                        }
                    }
                    chainSelection = new JtagChainSelection(chainDevs, selectedIdx);
                }

                var device = DeviceFactory.Create(targetPart, session.Transport, chainSelection, session.CreateSpiProvider());
                return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Ok((device, chainSelection)));
            });

    private static ValueTask<CommandResult<ISpiTransport>> OpenSpiFromSessionAsync(
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        OpenSession session,
        CancellationToken ct) =>
        ResolveTargetDeviceAsync(catalog, declaredPart, conn, session, ct)
            .EnsureAsync(
                target => target.Device is ISpiBridgeProvider,
                target => CommandError.Validation("spi_bridge_unsupported", $"Device '{target.Device.Part.Id}' does not support SPI flash bridging."))
            .BindAsync(target =>
            {
                var device = target.Device;
                var bridgeProvider = (ISpiBridgeProvider)device;
                CommandResult<ReadOnlyMemory<byte>?> bridgeBytesRes = !skipLoadBridge && !string.IsNullOrWhiteSpace(bridgePath)
                    ? BridgeBitstreamStore.ResolveAndParse(bridgePath, device.Part.DefaultBridgeName).Map(img => (ReadOnlyMemory<byte>?)img.ToContiguousBytes())
                    : CommandResult<ReadOnlyMemory<byte>?>.Ok(null);

                return bridgeBytesRes.BindValueTaskAsync(bridgeBytes =>
                    bridgeProvider.OpenSpiBridgeAsync(new BridgeSelection(bridgePath, skipLoadBridge), bridgeBytes, null, ct));
            });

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
