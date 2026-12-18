using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using RailwayForge;

namespace FpgaLoader.Commands;

/// <summary>Resolves catalog metadata and canonical adapter identities without opening a session.</summary>
internal sealed class EndpointResolver(IUsbBackend backend, ProgrammerFiles files, string? workspaceRoot, string? trustedCatalogOverlayPath)
{
    private const int MaxCatalogOverlayBytes = 8 * 1024 * 1024;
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

            if (ProgrammerFiles.HasReparsePoint(trustedCatalogOverlayPath, stopAt))
            {
                return CommandResult<HardwareCatalog>.Fail(CommandError.Authorization("symlink_not_allowed",
                    $"Symbolic link or junction detected in overlay path '{overlayPath}'."));
            }
            safeOverlay = trustedCatalogOverlayPath;
        }
        else
        {
            var safePath = files.ResolveSafeLocalPath(overlayPath, "overlay");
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

    internal Task<CommandResult<CatalogListResponse>> ListCatalogAsync(CatalogListRequest req, CancellationToken ct) =>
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

    internal Task<CommandResult<UsbDeviceInfo[]>> ScanUsbAsync(UsbScanRequest req, CancellationToken ct) =>
        LoadCatalogAsync(req.CatalogOverlayPath, ct).BindAsync(cat =>
        {
            if (req.Simulate)
            {
                return CommandResult<UsbDeviceInfo[]>.Ok([
                    new UsbDeviceInfo(0x0403, 0x6010, 1, 2, "FTDI", "Simulated Dual RS232-HS", "SIM0001", "ft2232")
                ]);
            }
            return backend.Scan(cat).Map(list => list.ToArray());
        });

    internal async Task<CommandResult<ResolvedEndpoint>> ResolveEndpointAsync(AdapterConnectionOptions conn, CancellationToken ct)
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
                    $"Clock {ctx.ClockHz} Hz must be positive and at most {ctx.Cable.MaxClockHz} Hz."))
            .Ensure(ctx => conn.UseDfu || ctx.Cable.DriverKind is not ("ftdi-mpsse" or "ftdi-legacy") ||
                    ctx.ClockHz >= FtdiMpsseCodec.MinimumClockHz(),
                _ => CommandError.Validation("invalid_clock", "MPSSE requires at least 458 Hz."))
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

    internal static int ParseCh347Interface(string? channel, string cableId)
    {
        if (!string.IsNullOrWhiteSpace(channel) && int.TryParse(channel.Trim(), out int idx) && idx >= 0)
            return idx;
        return cableId.Contains("ch347f", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
    }

    internal static int ParseFtdiInterface(string? channel) =>
        (channel ?? "A").Trim().ToUpperInvariant() switch
        {
            "A" or "0" or "1" => 1,
            "B" or "2" => 2,
            "C" or "3" => 3,
            "D" or "4" => 4,
            _ => 1,
        };
}
