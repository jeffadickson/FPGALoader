using System.Security.Cryptography;
using System.Threading.Channels;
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
    private const int MaxCatalogOverlayBytes = 8 * 1024 * 1024;
    private readonly HostAuthorizationPolicy authPolicy;
    private readonly Func<AdapterConnectionOptions, SimulatedSessionContext>? simulatedFactory;
    private readonly string? workspaceRoot;
    private readonly bool allowDumpOverwrite;
    private readonly string? trustedCatalogOverlayPath;

    /// <summary>Shared command registry populated with all 16 programmer commands.</summary>
    public CommandRegistry Registry { get; } = new();

    /// <summary>Exclusive per-adapter lock pool shared by all callers on this host instance.</summary>
    public AdapterSessionPool AdapterPool { get; }

    /// <summary>Initializes the service and registers all shared typed commands.</summary>
    public ProgrammerService(
        HostAuthorizationPolicy? authorizationPolicy = null,
        AdapterSessionPool? adapterPool = null,
        Func<AdapterConnectionOptions, SimulatedSessionContext>? simulatedFactory = null,
        string? workspaceRoot = null,
        bool allowDumpOverwrite = true,
        string? trustedCatalogOverlayPath = null)
    {
        authPolicy = authorizationPolicy ?? HostAuthorizationPolicy.InteractiveCli;
        AdapterPool = adapterPool ?? new AdapterSessionPool();
        this.simulatedFactory = simulatedFactory;
        this.workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        this.allowDumpOverwrite = allowDumpOverwrite;
        this.trustedCatalogOverlayPath = string.IsNullOrWhiteSpace(trustedCatalogOverlayPath) ? null : Path.GetFullPath(trustedCatalogOverlayPath);

        RegisterAllCommands();
    }

    /// <summary>Provides custom simulated JTAG + SPI instances for tests and <c>--simulate</c> runs.</summary>
    public sealed record SimulatedSessionContext(
        SimulatedJtagTransport Jtag,
        SimulatedSpiFlash? Flash = null);

    private void RegisterAllCommands()
    {
        Registry.Register(new DelegateCommand<CatalogListRequest, CatalogListResponse>(
            authPolicy,
            new("catalog.list", "catalog", "List boards, cables, or FPGA parts from the hardware catalog.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-003"]),
            ListCatalogAsync));

        Registry.Register(new DelegateCommand<UsbScanRequest, UsbDeviceInfo[]>(
            authPolicy,
            new("usb.scan", "usb", "Scan local USB buses for recognized FPGA programmer cables.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-008"]),
            ScanUsbAsync));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, DoctorReport>(
            authPolicy,
            new("doctor.check", "doctor", "Verify adapter connectivity and read-only JTAG chain IDCODEs.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-001", "FPL-005"]),
            DoctorAsync));

        Registry.Register(new DelegateCommand<ImageInspectRequest, ImageInspectResponse>(
            authPolicy,
            new("image.inspect", "image", "Parse and validate a bitstream/container offline without opening hardware.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-004"]),
            InspectImageAsync));

        Registry.Register(new DelegateCommand<PlanCompileRequest, ProgrammingPlan>(
            authPolicy,
            new("plan.compile", "plan", "Compile and validate an immutable programming plan without hardware access.", AuthorizationTier.ReadOnly, "Offline dry-run.", ["FPL-002", "FPL-010"]),
            CompilePlanAsync));

        Registry.Register(new DelegateCommand<DetectRequest, DetectResponse>(
            authPolicy,
            new("chain.detect", "chain", "Detect JTAG TAP IDCODEs and optionally probe attached SPI flash.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005", "FPL-007"]),
            DetectAsync));

        Registry.Register(new DelegateCommand<SramLoadRequest, SramLoadReceipt>(
            authPolicy,
            new("sram.load", "sram", "Validate image, load volatile FPGA SRAM, and verify completion.", AuthorizationTier.VolatileWrite, "Volatile SRAM; reload original image or reset to recover.", ["FPL-001", "FPL-002", "FPL-005"]),
            LoadSramAsync));

        Registry.Register(new DelegateCommand<FlashWriteRequest, FlashWriteReceipt>(
            authPolicy,
            new("flash.write", "flash", "Erase, program, and optionally verify persistent SPI flash memory.", AuthorizationTier.PersistentWrite, "Do not auto-replay on OutcomeUnknown; inspect range before retry.", ["FPL-002", "FPL-007"]),
            WriteFlashAsync));

        Registry.Register(new DelegateCommand<FlashDumpRequest, FlashDumpReceipt>(
            authPolicy,
            new("flash.dump", "flash", "Read back persistent flash contents to a local file.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-007"]),
            DumpFlashAsync));

        Registry.Register(new DelegateCommand<FlashEraseRequest, Unit>(
            authPolicy,
            new("flash.erase", "flash", "Erase specified flash sectors or bulk chip.", AuthorizationTier.PersistentWrite, "Inspect flash contents if interrupted.", ["FPL-002", "FPL-007"]),
            EraseFlashAsync));

        Registry.Register(new DelegateCommand<FlashProtectRequest, Unit>(
            authPolicy,
            new("flash.protect", "flash", "Set or clear SPI flash block protection bits.", AuthorizationTier.PersistentWrite, "Re-read status register to confirm protection state.", ["FPL-007"]),
            ProtectFlashAsync));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, Unit>(
            authPolicy,
            new("device.reset", "device", "Pulse configuration reload or TAP reset.", AuthorizationTier.VolatileWrite, "Restores non-volatile boot configuration.", ["FPL-001"]),
            ResetDeviceAsync));

        Registry.Register(new DelegateCommand<DeviceInspectRequest, DeviceInspectResponse>(
            authPolicy,
            new("device.inspect", "device", "Read device DNA, status, or vendor configuration registers.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005"]),
            InspectDeviceAsync));

        Registry.Register(new DelegateCommand<SvfRunRequest, SvfRunReceipt>(
            authPolicy,
            new("svf.run", "svf", "Validate and play back an SVF JTAG sequence.", AuthorizationTier.RawJtag, "Stops at exact failing line on TDO mismatch.", ["FPL-006"]),
            RunSvfAsync));

        Registry.Register(new DelegateCommand<BsdlInspectRequest, BsdlDeviceModel>(
            authPolicy,
            new("bsdl.inspect", "bsdl", "Inspect an IEEE 1149.1 BSDL file offline.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-005"]),
            (req, ct) => ResolveSafeLocalPath(req.BsdlPath, "bsdl").BindAsync(p => BsdlParser.ParseFileAsync(p, ct))));

        Registry.Register(new DelegateCommand<OtpWriteRequest, Unit>(
            authPolicy,
            new("otp.write", "otp", "Program irreversible OTP/NVCM/eFuse memory.", AuthorizationTier.IrreversibleFuse, "Irreversible; disabled unless explicitly unlocked with token.", ["FPL-002"]),
            ProgramOtpAsync,
            static req => req.ConfirmationToken));
    }

    private CommandResult<string> ResolveSafeLocalPath(string rawPath, string domain, bool allowGitRef = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return CommandResult<string>.Fail(CommandError.Validation($"missing_{domain}_path", $"A {domain} path must be provided."));

        if (GitBitstreamSource.IsGitRefPath(rawPath))
        {
            return allowGitRef
                ? CommandResult<string>.Ok(rawPath)
                : CommandResult<string>.Fail(CommandError.Validation($"invalid_{domain}_path", $"Git ref syntax is not allowed for {domain} path '{rawPath}'."));
        }

        string candidate;
        try
        {
            candidate = workspaceRoot is not null && !Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(Path.Combine(workspaceRoot, rawPath))
                : Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CommandResult<string>.Fail(CommandError.Validation($"invalid_{domain}_path", $"Invalid {domain} path '{rawPath}': {ex.Message}"));
        }

        if (workspaceRoot is not null)
        {
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string normRoot = Path.TrimEndingDirectorySeparator(workspaceRoot);
            string rootPrefix = Path.EndsInDirectorySeparator(normRoot) ? normRoot : normRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(candidate, normRoot, cmp) && !candidate.StartsWith(rootPrefix, cmp))
            {
                return CommandResult<string>.Fail(CommandError.Authorization("path_outside_workspace",
                    $"Path '{rawPath}' resolves outside permitted workspace root '{workspaceRoot}'."));
            }

            if (HasReparsePoint(candidate, workspaceRoot))
            {
                return CommandResult<string>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Symbolic link or junction detected in path '{rawPath}'."));
            }
        }

        return CommandResult<string>.Ok(candidate);
    }

    private static bool HasReparsePoint(string fullPath, string stopAtRoot)
    {
        try
        {
            string? current = fullPath;
            string normStop = Path.TrimEndingDirectorySeparator(stopAtRoot);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }

                if (string.Equals(Path.TrimEndingDirectorySeparator(current), normStop, cmp))
                    break;
                current = Path.GetDirectoryName(current);
            }
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        return false;
    }

    private Task<CommandResult<ParsedImage>> ParseImageAsync(string path, string? fileType, CancellationToken ct) =>
        ResolveSafeLocalPath(path, "image", allowGitRef: true).BindAsync(safePath =>
            ImageFormatRegistry.ParseFileAsync(
                safePath,
                fileType,
                ImageFormatRegistry.DefaultMaxDecompressedBytes,
                workspaceRoot,
                restrictGitRootToWorkingDir: workspaceRoot is not null,
                cancellationToken: ct));

    private static CommandResult<Unit> VerifyExpectedSha256(string actualLowerHex, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            return CommandResult<Unit>.Ok(Unit.Value);

        string trimmed = expectedSha256.Trim();
        byte[] expectedBytes;
        byte[] actualBytes;
        try
        {
            expectedBytes = Convert.FromHexString(trimmed);
            actualBytes = Convert.FromHexString(actualLowerHex);
        }
        catch (FormatException)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_expected_sha256",
                "Expected SHA-256 must be a valid 64-character hexadecimal string."));
        }

        if (expectedBytes.Length != 32)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_expected_sha256",
                $"Expected SHA-256 must be 64 hex characters (got {trimmed.Length})."));
        }

        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("sha256_mismatch",
                $"Image SHA-256 {actualLowerHex} did not match expected {trimmed.ToLowerInvariant()}."));
        }

        return CommandResult<Unit>.Ok(Unit.Value);
    }

    private async Task<CommandResult<HardwareCatalog>> LoadCatalogAsync(string? overlayPath, CancellationToken ct)
    {
        var cat = HardwareCatalog.Default;
        if (string.IsNullOrWhiteSpace(overlayPath))
            return CommandResult<HardwareCatalog>.Ok(cat);

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? candidate = null;
        try { candidate = Path.GetFullPath(overlayPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }

        string safeOverlay;
        if (trustedCatalogOverlayPath is not null && candidate is not null && string.Equals(candidate, trustedCatalogOverlayPath, cmp))
        {
            string stopAt = trustedCatalogOverlayPath;
            if (workspaceRoot is not null)
            {
                string normWs = Path.TrimEndingDirectorySeparator(workspaceRoot);
                string wsPrefix = Path.EndsInDirectorySeparator(normWs) ? normWs : normWs + Path.DirectorySeparatorChar;
                if (string.Equals(trustedCatalogOverlayPath, normWs, cmp) || trustedCatalogOverlayPath.StartsWith(wsPrefix, cmp))
                    stopAt = workspaceRoot;
            }

            if (HasReparsePoint(trustedCatalogOverlayPath, stopAt))
            {
                return CommandResult<HardwareCatalog>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Symbolic link or junction detected in overlay path '{overlayPath}'."));
            }
            safeOverlay = trustedCatalogOverlayPath;
        }
        else
        {
            var safePath = ResolveSafeLocalPath(overlayPath, "overlay");
            if (safePath.IsFailure)
                return CommandResult<HardwareCatalog>.Fail(safePath.Error!);
            safeOverlay = safePath.Value!;
        }

        var raw = await ImageFormatRegistry.ReadBoundedFileAsync(
                safeOverlay, MaxCatalogOverlayBytes, "overlay_not_found", "overlay_not_found", "overlay_too_large", "overlay_read_failed", ct)
            .ConfigureAwait(false);
        if (raw.IsFailure)
            return CommandResult<HardwareCatalog>.Fail(raw.Error!);

        string json = System.Text.Encoding.UTF8.GetString(raw.Value!);
        return cat.WithOverlayJson(json);
    }

    private Task<CommandResult<CatalogListResponse>> ListCatalogAsync(CatalogListRequest req, CancellationToken ct) =>
        LoadCatalogAsync(req.CatalogOverlayPath, ct).BindAsync(cat =>
        {
            string k = (req.Kind ?? "all").Trim().ToLowerInvariant();
            if (k is not ("all" or "boards" or "cables" or "fpgas" or "parts"))
            {
                return CommandResult<CatalogListResponse>.Fail(CommandError.Validation("invalid_catalog_kind",
                    $"Invalid catalog kind '{req.Kind}'. Expected all, boards, cables, fpgas, or parts."));
            }

            return CommandResult<CatalogListResponse>.Ok(new CatalogListResponse(
                k is "all" or "boards" ? cat.ListBoards() : [],
                k is "all" or "cables" ? cat.ListCables() : [],
                k is "all" or "fpgas" or "parts" ? cat.ListParts() : []));
        });

    private Task<CommandResult<UsbDeviceInfo[]>> ScanUsbAsync(UsbScanRequest req, CancellationToken ct) =>
        LoadCatalogAsync(req.CatalogOverlayPath, ct).BindAsync(cat =>
        {
            if (req.Simulate)
            {
                return CommandResult<UsbDeviceInfo[]>.Ok([
                    new UsbDeviceInfo(0x0403, 0x6010, 1, 2, "FTDI", "Simulated Dual RS232-HS", "SIM0001", "ft2232")
                ]);
            }
            return UsbDeviceEnumerator.ScanUsb(cat).Map(list => list.ToArray());
        });

    private Task<CommandResult<ImageInspectResponse>> InspectImageAsync(ImageInspectRequest req, CancellationToken ct) =>
        ParseImageAsync(req.ImagePath, req.FileType, ct).MapAsync(img =>
            new ImageInspectResponse(img.Format, img.TargetPartHint, img.ExpectedIdCode, img.TotalBytes,
                img.Segments.Count, img.PayloadSha256, img.Checksum16, img.Metadata));

    private sealed record ResolvedEndpoint(
        HardwareCatalog Catalog,
        CableDescriptor Cable,
        PartDescriptor? Part,
        BoardDescriptor? Board,
        uint ClockHz,
        string AdapterKey);

    private async Task<CommandResult<ResolvedEndpoint>> ResolveEndpointAsync(AdapterConnectionOptions conn, CancellationToken ct)
    {
        if (conn.InvertReadEdge)
            return CommandResult<ResolvedEndpoint>.Fail(CommandError.Validation("invert_read_edge_unsupported",
                "--invert-read-edge is not supported by the active clean-room transports yet."));
        if (!string.IsNullOrWhiteSpace(conn.Pins))
            return CommandResult<ResolvedEndpoint>.Fail(CommandError.Validation("custom_pins_unsupported",
                "--pins custom pin remapping is not supported by the active clean-room transports yet."));

        var catRes = await LoadCatalogAsync(conn.CatalogOverlayPath, ct).ConfigureAwait(false);
        Result<ResolvedEndpoint, CommandError> res = catRes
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
            .Ensure(
                ctx => !conn.UseDfu || conn.Simulate || ctx.Cable.SupportsDfu ||
                       (ctx.Board?.DfuVid.HasValue == true && ctx.Board.DfuPid.HasValue) ||
                       (conn.VendorId.HasValue && conn.ProductId.HasValue),
                ctx => CommandError.Validation("dfu_unsupported",
                    $"Cable '{ctx.Cable.Id}' / board '{ctx.Board?.Id ?? "none"}' does not declare DFU support and no --vid/--pid was provided."))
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
                string? rawCh = conn.InterfaceChannel ?? ctx.Cable.DefaultInterface;
                int ifaceCanon = ctx.Cable.DriverKind == "ch347"
                    ? ParseCh347Interface(rawCh, ctx.Cable.Id)
                    : ParseFtdiInterface(rawCh);
                string serialNorm = (conn.Serial ?? "any").Trim().ToLowerInvariant();
                string remoteNorm = (conn.RemoteIp ?? "127.0.0.1").Trim().ToLowerInvariant();
                string endpointId = conn.Simulate ? $"sim:{(ctx.Board?.Id ?? ctx.Part?.Id ?? "dock").ToLowerInvariant()}"
                    : conn.UseDfu ? $"dfu:{conn.VendorId ?? ctx.Board?.DfuVid ?? ctx.Cable.VendorId ?? 0:x4}:{conn.ProductId ?? ctx.Board?.DfuPid ?? ctx.Cable.ProductId ?? 0:x4}:{serialNorm}:{conn.BusNumber?.ToString() ?? "any"}:{conn.DeviceAddress?.ToString() ?? "any"}"
                    : conn.UseXvc ? $"xvc:{remoteNorm}:{conn.RemotePort ?? 2542}"
                    : !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath) ? $"libftdi:{conn.LegacyLibFtdiPath.Trim()}:{serialNorm}:{ifaceCanon}"
                    : $"usb:{ctx.Cable.DriverKind.ToLowerInvariant()}:{conn.VendorId ?? ctx.Cable.VendorId ?? 0:x4}:{conn.ProductId ?? ctx.Cable.ProductId ?? 0:x4}:{serialNorm}:{ifaceCanon}";

                string key = AdapterSessionPool.KeyFor(conn.UseDfu ? "dfu" : ctx.Cable.DriverKind, endpointId);
                return new ResolvedEndpoint(ctx.Cat, ctx.Cable, ctx.Part, ctx.Board, ctx.ClockHz, key);
            })
            .Tap(ep => Log.Debug("Resolved adapter endpoint",
                ("adapter", ep.AdapterKey),
                ("cable", ep.Cable.Id),
                ("part", ep.Part?.Id ?? "auto"),
                ("clockHz", (long)ep.ClockHz)));

        return CommandResult<ResolvedEndpoint>.FromRailwayResult(res);
    }

    private Task<CommandResult<ProgrammingPlan>> CompilePlanAsync(PlanCompileRequest req, CancellationToken ct) =>
        CompilePlanCoreAsync(req, ct).MapAsync(x => x.Plan);

    private async Task<CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image)>> CompilePlanCoreAsync(
        PlanCompileRequest req,
        CancellationToken ct)
    {
        if (req.Operation is not ("sram.load" or "flash.write" or "flash.dump" or "flash.erase" or "flash.protect" or
                                  "device.reset" or "device.inspect" or "svf.run" or "otp.write" or "chain.detect" or "doctor.check"))
        {
            return CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image)>.Fail(
                CommandError.Validation("unknown_operation",
                    $"Unsupported plan operation '{req.Operation}'."));
        }

        var epRes = await ResolveEndpointAsync(req.Connection, ct).ConfigureAwait(false);
        Result<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image), CommandError> compiled = await epRes
            .ToRailwayResult()
            .Ensure(ep => !(req.Connection.UseDfu && req.Operation != "flash.write"),
                _ => CommandError.Validation("dfu_operation_unsupported", "DFU mode is only valid for 'flash.write'."))
            .Ensure(ep => !(req.Operation == "flash.write" && !req.Connection.UseDfu && ep.Board is { HasExternalFlash: false } && !req.ExternalFlash),
                ep => CommandError.Validation("no_external_flash", $"Board '{ep.Board!.Id}' declares no external flash."))
            .Ensure(ep => !(req.Operation == "sram.load" && ep.Part is not null &&
                            (!ep.Part.Capabilities.HasFlag(DeviceCapabilities.SramLoad) ||
                             ep.Part.Family is not ("gowin" or "xilinx-7" or "xilinx-usp"))),
                ep => CommandError.Validation("sram_not_supported_by_driver",
                    $"Part '{ep.Part!.Id}' ({ep.Part.Family}) does not support volatile SRAM loading in the current driver set."))
            .BindAsync(async ep =>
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
                    ? (!string.IsNullOrWhiteSpace(req.ExpectedSha256)
                        ? new Result<ParsedImage?, CommandError>(CommandError.Validation("missing_image_path", "--expected-sha256 requires an image path."))
                        : new Result<ParsedImage?, CommandError>((ParsedImage?)null))
                    : (await ParseImageAsync(req.ImagePath, req.FileType, ct).ConfigureAwait(false))
                        .ToRailwayResult()
                        .Ensure(
                            img => VerifyExpectedSha256(img.PayloadSha256, req.ExpectedSha256).IsSuccess,
                            img => VerifyExpectedSha256(img.PayloadSha256, req.ExpectedSha256).Error!)
                        .Map(img => (ParsedImage?)img);

                return imgRes.Map(image =>
                {
                    var qual = ep.Board?.Qualification ?? ep.Part?.Qualification ?? ep.Cable.Qualification;
                    var plan = new ProgrammingPlan(
                        req.Operation, tier, ep.AdapterKey, ep.Cable, ep.Part, ep.Board, ep.ClockHz,
                        image?.Format.ToString(), image?.TotalBytes, image?.PayloadSha256,
                        req.Operation.StartsWith("flash.", StringComparison.Ordinal) ? req.FlashOffset : null,
                        req.Verify, req.BulkErase, qual,
                        $"Plan [{req.Operation}] via {ep.Cable.Id} @ {ep.ClockHz} Hz ({qual})");
                    return (plan, ep, image);
                });
            })
            .ConfigureAwait(false);

        return CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image)>.FromRailwayResult(compiled);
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
                    await using (session.ConfigureAwait(false))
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
            OpenSpiFromSessionAsync(authPolicy, workspaceRoot, ep.Catalog, ep.Part, conn, bridgePath, skipLoadBridge, session, token)
                .BindAsync(async spi =>
                {
                    await using (spi.ConfigureAwait(false))
                    {
                        var engine = new SpiFlashEngine(spi, ep.Catalog);
                        return await engine.DetectAsync(token)
                            .BindAsync(geom => action(engine, geom, token))
                            .ConfigureAwait(false);
                    }
                }).AsTask(), ct);

    private Task<CommandResult<DoctorReport>> DoctorAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        ResolveEndpointAsync(conn, ct).BindAsync(ep =>
            ExecuteWithJtagAsync(ep, conn, (session, token) =>
                JtagChainController.DiscoverChainAsync(session.Transport, token)
                    .MapAsync(taps => new DoctorReport(
                        ep.AdapterKey,
                        session.Transport.Capabilities,
                        taps,
                        $"Adapter '{ep.Cable.Id}' healthy; detected {taps.Count} TAP(s)."))
                    .AsTask(), ct));

    private Task<CommandResult<DetectResponse>> DetectAsync(DetectRequest req, CancellationToken ct) =>
        ResolveEndpointAsync(req.Connection, ct).BindAsync(ep =>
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
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.VolatileWrite, "sram.load"))
            .EnsureAsync(_ => !req.SkipReset, CommandError.Validation("skip_reset_unsupported",
                "--skip-reset is not supported for volatile JTAG SRAM programming because vendor sequences reset/erase configuration SRAM."))
            .BindAsync(_ => CompilePlanCoreAsync(new PlanCompileRequest("sram.load", req.Connection, req.ImagePath, req.FileType), ct))
            .BindAsync(ctx => ctx.Image is null
                ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Fail(
                    CommandError.Validation("missing_image_path", "SRAM bitstream path must not be empty."))
                : ctx.Image.Format == ImageFormat.Svf
                    ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Fail(
                        CommandError.Validation("svf_not_valid_for_sram", "SVF script must be executed via 'svf.run', not 'sram.load'."))
                    : !ctx.Image.TryToContiguousBytes(out byte[] sramPayload, out CommandError? spanErr)
                        ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Fail(spanErr!)
                        : VerifyExpectedSha256(ctx.Image.PayloadSha256, req.ExpectedSha256)
                            .Map(_ => (ctx.Plan, ctx.Endpoint, Image: ctx.Image, Payload: sramPayload)))
            .BindAsync(ctx => req.DryRun
                ? Task.FromResult(CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
                    ctx.Endpoint.Part?.Id ?? "auto",
                    ctx.Image.ExpectedIdCode ?? 0,
                    ctx.Payload.Length,
                    ctx.Image.PayloadSha256,
                    0,
                    Verified: false)))
                : ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                    ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                        .EnsureAsync(
                            target => target.Device is ISramProgrammable,
                            target => CommandError.Validation("sram_not_supported_by_driver",
                                $"Driver for '{target.Device.Part.Id}' ({target.Device.Qualification}) does not implement SRAM loading yet."))
                        .BindAsync(target => ((ISramProgrammable)target.Device).LoadSramAsync(
                            ctx.Payload,
                            ctx.Image.BitOrder != ImageBitOrder.LsbFirst,
                            null,
                            token))
                        .AsTask(), ct));

    private Task<CommandResult<FlashWriteReceipt>> WriteFlashAsync(FlashWriteRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.write"))
            .BindAsync(_ => req.SkipLoadBridge || req.Connection.UseDfu
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .EnsureAsync(_ => req.Offset >= 0, CommandError.Validation("invalid_offset", "Flash offset must be non-negative."))
            .EnsureAsync(_ => string.IsNullOrWhiteSpace(req.TargetFlash) || string.Equals(req.TargetFlash.Trim(), "primary", StringComparison.OrdinalIgnoreCase),
                CommandError.Validation("unsupported_target_flash", $"Target flash '{req.TargetFlash}' is not supported; only 'primary' is implemented."))
            .BindAsync(_ => string.IsNullOrWhiteSpace(req.BridgePath)
                ? Task.FromResult(CommandResult<string>.Ok(string.Empty))
                : Task.FromResult(ResolveSafeLocalPath(req.BridgePath!, "bridge", allowGitRef: true)))
            .BindAsync(_ => CompilePlanCoreAsync(new PlanCompileRequest("flash.write", req.Connection, req.ImagePath, req.FileType,
                req.Offset, req.BulkErase, req.Verify, req.ExternalFlash), ct))
            .BindAsync(ctx => ctx.Image is null
                ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image)>.Fail(
                    CommandError.Validation("missing_image_path", "Flash image path must not be empty."))
                : ctx.Image.Format == ImageFormat.Svf
                    ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image)>.Fail(
                        CommandError.Validation("svf_not_valid_for_flash", "SVF script must be executed via 'svf.run', not 'flash.write'."))
                    : VerifyExpectedSha256(ctx.Image.PayloadSha256, req.ExpectedSha256)
                        .Map(_ => (ctx.Plan, ctx.Endpoint, Image: ctx.Image)))
            .BindAsync(async ctx =>
            {
                var segments = ctx.Image.Segments;
                if (segments.Count == 0)
                    return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("empty_image", "Flash image has no payload segments."));

                var segOffsets = new long[segments.Count];
                for (int i = 0; i < segments.Count; i++)
                {
                    try
                    {
                        segOffsets[i] = checked(req.Offset + segments[i].BaseAddress);
                    }
                    catch (OverflowException)
                    {
                        return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("offset_overflow",
                            $"Segment {i} base offset 0x{segments[i].BaseAddress:X} overflows with base offset 0x{req.Offset:X}."));
                    }
                }

                if (req.DryRun)
                {
                    var dummyGeom = new SpiFlashGeometry(0, 0, 0, "dry-run", "dry-run",
                        Math.Max(ctx.Image.TotalBytes + req.Offset, 1), 256, 4096, 0x20, false, false, false, 0);
                    return CommandResult<FlashWriteReceipt>.Ok(
                        new FlashWriteReceipt(dummyGeom, req.Offset, ctx.Image.TotalBytes, req.Verify, ctx.Image.PayloadSha256));
                }

                if (req.Connection.UseDfu)
                {
                    if (req.Connection.Simulate)
                    {
                        return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("dfu_simulation_unsupported",
                            "Simulated mode does not emulate a USB DFU bootloader; use --dry-run or omit --dfu."));
                    }
                    if (req.Offset != 0 || req.Verify || req.BulkErase || req.UnprotectFirst)
                    {
                        return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("dfu_flag_unsupported",
                            "USB DFU flash writes do not support non-zero --offset, --verify, --bulk-erase, or --unprotect-first."));
                    }
                    if (segOffsets.Length > 1 || segOffsets[0] != 0)
                    {
                        return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("dfu_nonzero_offset_unsupported",
                            $"USB DFU raw download requires a single contiguous image starting at address 0x0 (got base address 0x{segOffsets[0]:X})."));
                    }
                    ushort dfuVid = req.Connection.VendorId ?? ctx.Endpoint.Board?.DfuVid ?? ctx.Endpoint.Cable.VendorId ?? 0;
                    ushort dfuPid = req.Connection.ProductId ?? ctx.Endpoint.Board?.DfuPid ?? ctx.Endpoint.Cable.ProductId ?? 0;
                    if (dfuVid == 0 || dfuPid == 0)
                    {
                        return CommandResult<FlashWriteReceipt>.Fail(CommandError.Validation("missing_dfu_usb_id",
                            "DFU programming requires non-zero USB VID/PID via board profile or --vid/--pid."));
                    }
                    byte alt = req.Connection.DfuAltSetting
                        ?? (byte)Math.Clamp(ctx.Endpoint.Board?.DfuAltSetting ?? (short)0, (short)0, (short)255);
                    if (!ctx.Image.TryToContiguousBytes(out byte[] dfuPayload, out CommandError? spanErr))
                        return CommandResult<FlashWriteReceipt>.Fail(spanErr!);
                    return await AdapterPool.ExecuteExclusiveAsync(ctx.Endpoint.AdapterKey, async token =>
                    {
                        var usbRes = UsbDeviceEnumerator.OpenUsbDevice(dfuVid, dfuPid, interfaceNumber: 0,
                            req.Connection.Serial, req.Connection.BusNumber, req.Connection.DeviceAddress);
                        if (usbRes.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(usbRes.Error!);
                        await using var usbIo = usbRes.Value!;
                        await using var dfu = new UsbDfuTransport(usbIo);
                        var dl = await dfu.DownloadAsync(alt, dfuPayload, null, token).ConfigureAwait(false);
                        if (dl.IsFailure) return CommandResult<FlashWriteReceipt>.Fail(dl.Error!);
                        var geom = new SpiFlashGeometry(0, 0, 0, "dfu", "usb-dfu-1.1", dfuPayload.Length, 1024, 1024, 0, false, false, false, 0);
                        return CommandResult<FlashWriteReceipt>.Ok(new FlashWriteReceipt(geom, 0, dfuPayload.Length, Verified: false, ctx.Image.PayloadSha256));
                    }, ct).ConfigureAwait(false);
                }

                return await ExecuteWithSpiAsync(ctx.Endpoint, req.Connection, req.BridgePath, req.SkipLoadBridge,
                    async (engine, geom, token) =>
                    {
                        // Pre-validate every segment before erasing or writing segment 0.
                        for (int i = 0; i < segments.Count; i++)
                        {
                            var planCheck = SpiFlashEngine.PlanWrite(geom, segOffsets[i], segments[i].Data.Length, bulkErase: i == 0 && req.BulkErase);
                            if (planCheck.IsFailure)
                                return CommandResult<FlashWriteReceipt>.Fail(planCheck.Error!);
                        }

                        for (int i = 0; i < segments.Count; i++)
                        {
                            CommandResult<Unit> res;
                            try
                            {
                                res = await engine.WriteAndVerifyAsync(
                                        geom,
                                        segOffsets[i],
                                        segments[i].Data,
                                        bulkErase: i == 0 && req.BulkErase,
                                        unprotectFirst: i == 0 && req.UnprotectFirst,
                                        verify: req.Verify,
                                        progress: null,
                                        cancellationToken: token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (i > 0)
                            {
                                return CommandResult<FlashWriteReceipt>.Fail(CommandError.UnknownOutcome("flash_multisegment_cancelled",
                                    $"Flash write cancelled before segment {i} after earlier flash segments were written.",
                                    new RecoveryReport("flash.write", req.Offset, ctx.Image.TotalBytes, segOffsets[i],
                                        "Earlier segments were erased/written; verify flash contents and re-program cleanly.")));
                            }
                            if (res.IsFailure)
                            {
                                var err = res.Error!;
                                if (i > 0 && !err.OutcomeUnknown)
                                {
                                    err = CommandError.UnknownOutcome("flash_multisegment_partial_write",
                                        $"Segment {i} failed after earlier flash segments were written: {err.Message}",
                                        new RecoveryReport("flash.write", req.Offset, ctx.Image.TotalBytes, segOffsets[i],
                                            "Earlier segments were erased/written; verify flash contents and re-program cleanly."));
                                }
                                return CommandResult<FlashWriteReceipt>.Fail(err);
                            }
                        }

                        long reportedOffset = segments.Count == 1 ? segOffsets[0] : req.Offset;
                        return CommandResult<FlashWriteReceipt>.Ok(
                            new FlashWriteReceipt(geom, reportedOffset, ctx.Image.TotalBytes, req.Verify, ctx.Image.PayloadSha256));
                    },
                    ct).ConfigureAwait(false);
            });

    private async Task<CommandResult<FlashDumpReceipt>> DumpFlashAsync(FlashDumpRequest req, CancellationToken ct)
    {
        if (req.Length <= 0)
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("invalid_dump_length", "Dump length must be positive."));
        if (req.Offset < 0)
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("invalid_offset", "Dump offset must be non-negative."));

        var safeOut = ResolveSafeLocalPath(req.OutputPath, "dump_output");
        if (safeOut.IsFailure)
            return CommandResult<FlashDumpReceipt>.Fail(safeOut.Error!);

        string resolvedOutputPath = safeOut.Value!;
        if (!allowDumpOverwrite && File.Exists(resolvedOutputPath))
        {
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("dump_target_exists",
                $"Refusing to overwrite existing dump target '{req.OutputPath}'."));
        }

        if (!req.SkipLoadBridge)
        {
            var bridgeAuth = authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load");
            if (bridgeAuth.IsFailure)
                return CommandResult<FlashDumpReceipt>.Fail(bridgeAuth.Error!);

            if (!string.IsNullOrWhiteSpace(req.BridgePath))
            {
                var safeBridge = ResolveSafeLocalPath(req.BridgePath, "bridge", allowGitRef: true);
                if (safeBridge.IsFailure)
                    return CommandResult<FlashDumpReceipt>.Fail(safeBridge.Error!);
            }
        }

        var epRes = await ResolveEndpointAsync(req.Connection, ct).ConfigureAwait(false);
        if (epRes.IsFailure)
            return CommandResult<FlashDumpReceipt>.Fail(epRes.Error!);

        return await ExecuteWithSpiAsync(epRes.Value!, req.Connection, req.BridgePath, req.SkipLoadBridge,
            async (engine, geom, token) =>
            {
                if (req.Offset > geom.SizeBytes || req.Length > geom.SizeBytes - req.Offset)
                {
                    return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("flash_range_out_of_bounds",
                        $"Dump range [{req.Offset}..{req.Offset + (long)req.Length}) exceeds flash size {geom.SizeBytes}."));
                }

                string tempPath = $"{resolvedOutputPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    string? parentDir = Path.GetDirectoryName(resolvedOutputPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    var channel = Channel.CreateBounded<(byte[] Buffer, int Length)>(new BoundedChannelOptions(4)
                    {
                        SingleWriter = true,
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.Wait,
                    });

                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task<CommandResult<Unit>> producer = Task.Run(async () =>
                    {
                        var res = await engine.StreamReadToChannelAsync(
                            geom, req.Offset, req.Length, channel.Writer, null, linkedCts.Token).ConfigureAwait(false);
                        if (res.IsFailure)
                            await linkedCts.CancelAsync().ConfigureAwait(false);
                        return res;
                    }, CancellationToken.None);

                    long bytesWritten = 0;
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    Exception? consumerException = null;
                    Task consumer = Task.Run(async () =>
                    {
                        try
                        {
                            await using var fs = new FileStream(
                                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                bufferSize: 16384, useAsync: true);
                            await foreach (var (buffer, length) in channel.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
                            {
                                try
                                {
                                    await fs.WriteAsync(buffer.AsMemory(0, length), linkedCts.Token).ConfigureAwait(false);
                                    hasher.AppendData(buffer.AsSpan(0, length));
                                    bytesWritten += length;
                                }
                                finally
                                {
                                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                                }
                            }
                            await fs.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            consumerException = ex;
                            await linkedCts.CancelAsync().ConfigureAwait(false);
                            throw;
                        }
                    }, CancellationToken.None);

                    try
                    {
                        await Task.WhenAll(producer, consumer).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (consumerException is not null)
                        {
                            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Execution("flash_dump_io_failed",
                                $"Failed writing flash dump to '{req.OutputPath}': {consumerException.Message}"));
                        }

                        var prodRes = producer.IsCompletedSuccessfully ? producer.Result : null;
                        if (prodRes is { IsFailure: true })
                            return CommandResult<FlashDumpReceipt>.Fail(prodRes.Error!);

                        return CommandResult<FlashDumpReceipt>.Fail(CommandError.Execution("flash_dump_failed",
                            $"Flash dump failed: {ex.Message}"));
                    }
                    finally
                    {
                        while (channel.Reader.TryRead(out var leftover))
                            System.Buffers.ArrayPool<byte>.Shared.Return(leftover.Buffer);
                    }

                    var readRes = await producer.ConfigureAwait(false);
                    if (readRes.IsFailure)
                        return CommandResult<FlashDumpReceipt>.Fail(readRes.Error!);

                    File.Move(tempPath, resolvedOutputPath, overwrite: allowDumpOverwrite);
                    string hash = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    return CommandResult<FlashDumpReceipt>.Ok(new FlashDumpReceipt(geom, req.Offset, (int)bytesWritten, resolvedOutputPath, hash));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return CommandResult<FlashDumpReceipt>.Fail(CommandError.Execution("flash_dump_io_failed",
                        $"Failed writing flash dump target '{req.OutputPath}': {ex.Message}"));
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }, ct).ConfigureAwait(false);
    }

    private Task<CommandResult<Unit>> EraseFlashAsync(FlashEraseRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.erase"))
            .BindAsync(_ => req.SkipLoadBridge
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .EnsureAsync(_ => req.Offset >= 0 && (req.BulkErase || req.Length > 0),
                CommandError.Validation("invalid_erase_range", "Erase offset must be non-negative and length must be positive unless bulk erase is selected."))
            .BindAsync(_ => !req.SkipLoadBridge && !string.IsNullOrWhiteSpace(req.BridgePath)
                ? ResolveSafeLocalPath(req.BridgePath!, "bridge", allowGitRef: true).Map(_ => Unit.Value)
                : CommandResult<Unit>.Ok(Unit.Value))
            .BindAsync(_ => ResolveEndpointAsync(req.Connection, ct))
            .BindAsync(ep => ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                (engine, geom, token) =>
                    SpiFlashEngine.PlanWrite(geom, req.Offset, req.BulkErase ? geom.SizeBytes : req.Length, req.BulkErase)
                        .BindValueTaskAsync(plan => engine.EraseAsync(geom, plan, req.UnprotectFirst, null, token)),
                ct));

    private Task<CommandResult<Unit>> ProtectFlashAsync(FlashProtectRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.protect"))
            .BindAsync(_ => req.SkipLoadBridge
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .BindAsync(_ => !req.SkipLoadBridge && !string.IsNullOrWhiteSpace(req.BridgePath)
                ? ResolveSafeLocalPath(req.BridgePath!, "bridge", allowGitRef: true).Map(_ => Unit.Value)
                : CommandResult<Unit>.Ok(Unit.Value))
            .BindAsync(_ => ResolveEndpointAsync(req.Connection, ct))
            .BindAsync(ep => ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                (engine, geom, token) => engine.SetProtectionAsync(geom, req.Protect, token),
                ct));

    private Task<CommandResult<Unit>> ResetDeviceAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.VolatileWrite, "device.reset"))
            .BindAsync(_ => ResolveEndpointAsync(conn, ct))
            .BindAsync(ep => ExecuteWithJtagAsync(ep, conn, (session, token) =>
                ResolveTargetDeviceAsync(ep.Catalog, ep.Part, conn, session, token)
                    .BindAsync(target => target.Device.ResetAsync(token))
                    .AsTask(), ct));

    private Task<CommandResult<DeviceInspectResponse>> InspectDeviceAsync(DeviceInspectRequest req, CancellationToken ct)
    {
        string aspect = (req.Aspect ?? "status").Trim().ToLowerInvariant();
        return Task.FromResult(CommandResult<string>.Ok(aspect))
            .EnsureAsync(a => a is "dna" or "status" or "register",
                CommandError.Validation("unknown_inspect_aspect", $"Unknown inspect aspect '{req.Aspect}'."))
            .BindAsync(a => ResolveEndpointAsync(req.Connection, ct).MapAsync(ep => (Aspect: a, Endpoint: ep)))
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
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.RawJtag, "svf.run"))
            .BindAsync(_ => ResolveSafeLocalPath(req.SvfPath, "svf", allowGitRef: true))
            .BindAsync(async safePath =>
            {
                CommandResult<byte[]> rawRes = GitBitstreamSource.IsGitRefPath(safePath)
                    ? (await GitBitstreamSource.ReadBlobAsync(
                            safePath, workspaceRoot, ImageFormatRegistry.DefaultMaxDecompressedBytes,
                            workspaceRoot is not null, ct).ConfigureAwait(false))
                        .Map(b => b.RawBytes)
                    : await ImageFormatRegistry.ReadBoundedFileAsync(
                            safePath, ImageFormatRegistry.DefaultMaxDecompressedBytes,
                            "missing_svf_path", "svf_not_found", "svf_too_large", "svf_read_failed", ct)
                        .ConfigureAwait(false);
                return rawRes;
            })
            .BindAsync(rawBytes =>
            {
                string sha = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
                var shaCheck = VerifyExpectedSha256(sha, req.ExpectedSha256);
                if (shaCheck.IsFailure)
                    return CommandResult<(SvfPlan Plan, string Sha)>.Fail(shaCheck.Error!);
                string text = System.Text.Encoding.UTF8.GetString(rawBytes);
                return SvfParser.Parse(text).Map(plan => (Plan: plan, Sha: sha));
            })
            .BindAsync(parsed => req.DryRun
                ? Task.FromResult(CommandResult<SvfRunReceipt>.Ok(new SvfRunReceipt(parsed.Plan.Operations.Count, parsed.Sha)))
                : ResolveEndpointAsync(req.Connection, ct).BindAsync(ep =>
                    ExecuteWithJtagAsync(ep, req.Connection, (session, token) =>
                        SvfExecutor.ExecuteAsync(parsed.Plan, session.Transport, token)
                            .MapAsync(ops => new SvfRunReceipt(ops, parsed.Sha))
                            .AsTask(), ct)));

    private Task<CommandResult<Unit>> ProgramOtpAsync(OtpWriteRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", req.ConfirmationToken))
            .BindAsync(_ => ParseImageAsync(req.ImagePath, null, ct))
            .EnsureAsync(image => image.Format != ImageFormat.Svf,
                CommandError.Validation("svf_not_valid_for_otp", "SVF script must be executed via 'svf.run', not 'otp.write'."))
            .BindAsync(image => !image.TryToContiguousBytes(out byte[] otpPayload, out CommandError? spanErr)
                ? Task.FromResult(CommandResult<(byte[] Payload, ResolvedEndpoint Endpoint)>.Fail(spanErr!))
                : ResolveEndpointAsync(req.Connection, ct).MapAsync(ep => (Payload: otpPayload, Endpoint: ep)))
            .BindAsync(ctx => ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                    .EnsureAsync(
                        target => target.Device is IOtpProgrammable,
                        target => CommandError.Validation("otp_unsupported", $"Device '{target.Device.Part.Id}' does not support OTP."))
                    .BindAsync(target => ((IOtpProgrammable)target.Device).ProgramOtpAsync(ctx.Payload, req.ConfirmationToken, token))
                    .AsTask(), ct));

    private async ValueTask<CommandResult<OpenSession>> OpenJtagSessionAsync(
        AdapterConnectionOptions conn,
        CableDescriptor cable,
        uint clockHz,
        CancellationToken ct)
    {
        if (conn.UseDfu)
        {
            return CommandResult<OpenSession>.Fail(CommandError.Validation("dfu_operation_unsupported",
                "DFU mode is only valid for 'flash.write'."));
        }

        if (workspaceRoot is not null && !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath))
        {
            return CommandResult<OpenSession>.Fail(CommandError.Authorization("libftdi_override_disabled",
                "Specifying an arbitrary native --libftdi path is disallowed in restricted workspace hosts."));
        }

        string? safeTracePath = null;
        if (!string.IsNullOrWhiteSpace(conn.TracePath))
        {
            var traceRes = ResolveSafeLocalPath(conn.TracePath, "trace");
            if (traceRes.IsFailure)
                return CommandResult<OpenSession>.Fail(traceRes.Error!);
            safeTracePath = traceRes.Value!;
        }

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
            int iface = cable.DriverKind == "ch347"
                ? ParseCh347Interface(conn.InterfaceChannel ?? cable.DefaultInterface, cable.Id)
                : ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface) - 1;
            var usbRes = UsbDeviceEnumerator.OpenUsbDevice(vid, pid, iface, conn.Serial, conn.BusNumber, conn.DeviceAddress);
            transportRes = await usbRes.BindValueTaskAsync<IBatchedJtagTransport>(async usb =>
            {
                if (cable.DriverKind == "ftdi-mpsse")
                {
                    var mpsse = new FtdiMpsseUsbTransport(usb, cable.Id, iface + 1);
                    try
                    {
                        var initRes = await mpsse.InitializeAsync(
                                clockHz, ct,
                                cable.MpsseLowVal ?? 0x08,
                                cable.MpsseLowDir ?? 0x0B,
                                cable.MpsseHighVal,
                                cable.MpsseHighDir)
                            .ConfigureAwait(false);
                        if (initRes.IsFailure)
                        {
                            await mpsse.DisposeAsync().ConfigureAwait(false);
                            return CommandResult<IBatchedJtagTransport>.Fail(initRes.Error!);
                        }
                        return CommandResult<IBatchedJtagTransport>.Ok(mpsse);
                    }
                    catch
                    {
                        await mpsse.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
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

        if (transportRes.IsFailure)
            return CommandResult<OpenSession>.Fail(transportRes.Error!);

        IBatchedJtagTransport rawTransport = transportRes.Value!;
        FileStream? traceFs = null;
        StreamWriter? traceWriter = null;
        try
        {
            var clockRes = await rawTransport.SetClockHzAsync(clockHz, ct).ConfigureAwait(false);
            if (clockRes.IsFailure)
            {
                await rawTransport.DisposeAsync().ConfigureAwait(false);
                return CommandResult<OpenSession>.Fail(clockRes.Error!);
            }

            IBatchedJtagTransport finalTransport = rawTransport;
            if (!string.IsNullOrWhiteSpace(safeTracePath))
            {
                try
                {
                    string? traceDir = Path.GetDirectoryName(safeTracePath);
                    if (!string.IsNullOrEmpty(traceDir))
                        Directory.CreateDirectory(traceDir);
                    traceFs = new FileStream(safeTracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    traceWriter = new StreamWriter(traceFs) { AutoFlush = true };
                    finalTransport = new TracingJtagTransport(rawTransport, traceWriter, conn.BoardId ?? conn.PartId ?? "target", ownsWriter: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    try { traceWriter?.Dispose(); } catch { }
                    try { traceFs?.Dispose(); } catch { }
                    await rawTransport.DisposeAsync().ConfigureAwait(false);
                    return CommandResult<OpenSession>.Fail(CommandError.Validation("trace_file_failed",
                        $"Failed opening JTAG trace file '{conn.TracePath}': {ex.Message}"));
                }
            }
            return CommandResult<OpenSession>.Ok(new OpenSession(finalTransport, simFlash));
        }
        catch
        {
            try { traceWriter?.Dispose(); } catch { }
            try { traceFs?.Dispose(); } catch { }
            await rawTransport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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

    private ValueTask<CommandResult<ISpiTransport>> OpenSpiFromSessionAsync(
        HostAuthorizationPolicy policy,
        string? workspaceDir,
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        OpenSession session,
        CancellationToken ct)
    {
        if (!skipLoadBridge)
        {
            var bridgeAuth = policy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load");
            if (bridgeAuth.IsFailure)
                return ValueTask.FromResult(CommandResult<ISpiTransport>.Fail(bridgeAuth.Error!));
        }

        string? safeBridgePath = bridgePath;
        if (!skipLoadBridge && !string.IsNullOrWhiteSpace(bridgePath))
        {
            var pathRes = ResolveSafeLocalPath(bridgePath, "bridge", allowGitRef: true);
            if (pathRes.IsFailure)
                return ValueTask.FromResult(CommandResult<ISpiTransport>.Fail(pathRes.Error!));
            safeBridgePath = pathRes.Value!;
        }

        return ResolveTargetDeviceAsync(catalog, declaredPart, conn, session, ct)
            .EnsureAsync(
                target => target.Device is ISpiBridgeProvider,
                target => CommandError.Validation("spi_bridge_unsupported", $"Device '{target.Device.Part.Id}' does not support SPI flash bridging."))
            .BindAsync(target =>
            {
                var device = target.Device;
                var bridgeProvider = (ISpiBridgeProvider)device;
                CommandResult<ReadOnlyMemory<byte>?> bridgeBytesRes =
                    !skipLoadBridge && (!string.IsNullOrWhiteSpace(safeBridgePath) || !string.IsNullOrWhiteSpace(device.Part.DefaultBridgeName))
                        ? BridgeBitstreamStore.ResolveAndParse(
                                safeBridgePath,
                                device.Part.DefaultBridgeName,
                                gitWorkingDirectory: workspaceDir,
                                restrictGitRootToWorkingDir: workspaceDir is not null)
                            .Bind(img => img.TryToContiguousBytes(out byte[] bridgeBytes, out CommandError? spanErr)
                                ? CommandResult<ReadOnlyMemory<byte>?>.Ok((ReadOnlyMemory<byte>?)bridgeBytes)
                                : CommandResult<ReadOnlyMemory<byte>?>.Fail(spanErr!))
                        : CommandResult<ReadOnlyMemory<byte>?>.Ok(null);

                return bridgeBytesRes.BindValueTaskAsync(bridgeBytes =>
                    bridgeProvider.OpenSpiBridgeAsync(new BridgeSelection(safeBridgePath, skipLoadBridge), bridgeBytes, null, ct));
            });
    }

    private static int ParseCh347Interface(string? channel, string cableId)
    {
        if (!string.IsNullOrWhiteSpace(channel) && int.TryParse(channel.Trim(), out int idx) && idx >= 0)
            return idx;
        return cableId.Contains("ch347f", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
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
        HostAuthorizationPolicy authPolicy,
        CommandDescriptor descriptor,
        Func<TRequest, CancellationToken, Task<CommandResult<TResponse>>> handler,
        Func<TRequest, string?>? confirmationTokenSelector = null)
        : ITypedCommand<TRequest, TResponse>
    {
        public CommandDescriptor Descriptor => descriptor;
        public async Task<CommandResult<TResponse>> ExecuteAsync(TRequest request, CancellationToken cancellationToken)
        {
            var auth = authPolicy.Authorize(
                descriptor.RequiredTier,
                descriptor.Id,
                confirmationTokenSelector?.Invoke(request));
            if (auth.IsFailure)
            {
                var err = auth.Error!;
                Log.Warn($"Rejected {descriptor.Id}: {err.Message}",
                    ("command", descriptor.Id),
                    ("code", err.Code),
                    ("phase", err.Phase ?? "authorize"));
                return CommandResult<TResponse>.Fail(err);
            }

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
