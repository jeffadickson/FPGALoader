using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Formats;
using LogForge.StaticLogger;
using RailwayForge;

namespace FpgaLoader.Commands;

/// <summary>Compiles offline plans shared by previews and execution.</summary>
internal sealed class ProgrammingPlanCompiler(EndpointResolver resolver, ProgrammerFiles files)
{
    // FPL-010/012. Never inherit bench status from a cable or board declaration.
    private CommandError? ValidateProfile(PlanCompileRequest req, ResolvedEndpoint ep)
    {
        var conn = req.Connection;
        if (req.Operation == "otp.write")
            return CommandError.Validation("otp_unsupported", "No OTP driver is qualified.");
        if (req.Operation == "device.reset" && ep.Part is { Family: not ("gowin" or "xilinx-7" or "xilinx-usp" or "lattice-ecp5") })
            return CommandError.Validation("generic_reload_unsupported", "No reset driver for this family.");
        if (req.Operation == "sram.load" && req.SkipReset)
            return CommandError.Validation("skip_reset_unsupported", "SRAM loading requires reset.");
        if (req.Operation.StartsWith("flash.", StringComparison.Ordinal))
        {
            if (req.FlashOffset < 0)
                return CommandError.Validation("invalid_offset", "Flash offset must be non-negative.");
            if (!string.IsNullOrWhiteSpace(req.TargetFlash) &&
                !string.Equals(req.TargetFlash.Trim(), "primary", StringComparison.OrdinalIgnoreCase))
                return CommandError.Validation("unsupported_target_flash", "Only primary flash is supported.");
            if (conn.GowinMode011 && (conn.UseDfu || req.SkipLoadBridge || !string.IsNullOrWhiteSpace(req.BridgePath)))
                return CommandError.Validation("bridge_conflict", "Native forwarding cannot use DFU or a bridge image.");
            if (!conn.UseDfu)
            {
                bool hasExplicitBridge = req.SkipLoadBridge || !string.IsNullOrWhiteSpace(req.BridgePath);
                if (ep.SpiError(conn, hasExplicitBridge) is { } unsupported) return unsupported;
                if (!req.SkipLoadBridge && string.IsNullOrWhiteSpace(req.BridgePath) &&
                    !string.IsNullOrWhiteSpace(ep.Part?.DefaultBridgeName))
                    return files.ParseBridge(null, ep.Part.DefaultBridgeName).Error;
                if (!string.IsNullOrWhiteSpace(req.BridgePath))
                {
                    var path = files.ResolveSafeLocalPath(req.BridgePath, "bridge", allowGitRef: true);
                    if (path.IsFailure) return path.Error;
                    if (!req.SkipLoadBridge)
                    {
                        var bridge = files.ParseBridge(path.Value, null);
                        if (bridge.IsFailure) return bridge.Error;
                    }
                }
                return null;
            }
            if (req.FlashOffset != 0 || req.Verify || req.BulkErase || req.UnprotectFirst ||
                req.SkipLoadBridge || !string.IsNullOrWhiteSpace(req.BridgePath))
                return CommandError.Validation("dfu_flag_unsupported",
                    "DFU does not support offset, verify, bulk erase, unprotect or bridge options.");
            if (ep.IsSimulated(conn))
                return CommandError.Validation("dfu_simulation_unsupported", "No simulated DFU bootloader is available.");
            if ((conn.VendorId ?? ep.Board?.DfuVid ?? ep.Cable.VendorId ?? 0) == 0 ||
                (conn.ProductId ?? ep.Board?.DfuPid ?? ep.Cable.ProductId ?? 0) == 0)
                return CommandError.Validation("missing_dfu_usb_id", "DFU requires nonzero VID and PID.");
            return null;
        }
        if (!ep.IsSimulated(conn) && ep.Cable.DriverKind is not
            ("xvc" or "remote-bitbang" or "ftdi-legacy" or "ftdi-mpsse" or "ch347" or "dirty-jtag" or "cmsis-dap" or "usb-blaster"))
            return CommandError.Validation("jtag_driver_unavailable", $"No JTAG session driver for {ep.Cable.Id}.");
        return null;
    }

    private static CommandError? ValidatePayload(PlanCompileRequest req, ParsedImage? image)
    {
        // Image-free plan.compile queries describe capabilities only.
        if (image is null || req.Operation is not ("flash.write" or "sram.load")) return null;
        if (image.Format == ImageFormat.Svf)
            return CommandError.Validation(req.Operation == "sram.load" ? "svf_not_valid_for_sram" : "svf_not_valid_for_flash",
                "Use svf.run to execute an SVF script.");
        if (image.TotalBytes <= 0 || image.Segments.Count == 0)
            return CommandError.Validation("empty_image", "No payload bytes.");
        if (req.Operation == "sram.load")
            return null;
        foreach (var segment in image.Segments)
            if (req.FlashOffset > long.MaxValue - segment.BaseAddress - segment.Data.LongLength)
                return CommandError.Validation("offset_overflow", "Flash segment end exceeds signed address range.");
        if (req.Connection.UseDfu && (image.Segments.Count != 1 || image.Segments[0].BaseAddress != 0))
            return CommandError.Validation("dfu_nonzero_offset_unsupported", "DFU requires one segment starting at zero.");
        return null;
    }

    internal Task<CommandResult<ProgrammingPlan>> CompilePlanAsync(PlanCompileRequest req, CancellationToken ct) =>
        CompilePlanCoreAsync(req, ct).BindAsync(x =>
            req.Operation == "sram.load" && x.Image is not null && !x.Image.TryToContiguousBytes(out _, out var error)
                ? CommandResult<ProgrammingPlan>.Fail(error!)
                : CommandResult<ProgrammingPlan>.Ok(x.Plan));

    internal async Task<CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image)>> CompilePlanCoreAsync(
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

        var epRes = await resolver.ResolveEndpointAsync(req.Connection, ct).ConfigureAwait(false);
        Result<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image), CommandError> compiled = await epRes
            .ToRailwayResult()
            .Ensure(ep => !(req.Connection.UseDfu && req.Operation != "flash.write"),
                _ => CommandError.Validation("dfu_operation_unsupported", "DFU mode is only valid for 'flash.write'."))
            .Ensure(ep => !(req.Operation == "flash.write" && !req.Connection.UseDfu && ep.Board is { HasExternalFlash: false } && !req.ExternalFlash),
                ep => CommandError.Validation("no_external_flash", $"Board '{ep.Board!.Id}' declares no external flash."))
            .Ensure(ep => !(req.Operation == "sram.load" && ep.Part is not null &&
                            (!ep.Part.Capabilities.HasFlag(DeviceCapabilities.SramLoad) ||
                             ep.Part.Family is not ("gowin" or "xilinx-7" or "xilinx-usp" or "lattice-ecp5"))),
                ep => CommandError.Validation("sram_not_supported_by_driver",
                    $"Part '{ep.Part!.Id}' ({ep.Part.Family}) does not support volatile SRAM loading in the current driver set."))
            .BindAsync(async ep =>
            {
                if (ValidateProfile(req, ep) is { } unsupported)
                    return new Result<(ProgrammingPlan, ResolvedEndpoint, ParsedImage?), CommandError>(unsupported);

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
                    : (await files.ParseImageAsync(req.ImagePath, req.FileType, ct).ConfigureAwait(false))
                        .ToRailwayResult()
                        .Ensure(
                            img => ProgrammerFiles.VerifyExpectedSha256(img.PayloadSha256, req.ExpectedSha256).IsSuccess,
                            img => ProgrammerFiles.VerifyExpectedSha256(img.PayloadSha256, req.ExpectedSha256).Error!)
                        .Map(img => (ParsedImage?)img);

                return imgRes.Bind(image =>
                {
                    if (ValidatePayload(req, image) is { } error)
                        return new Result<(ProgrammingPlan, ResolvedEndpoint, ParsedImage?), CommandError>(error);
                    string backend = req.Connection.UseDfu ? "dfu" :
                        ep.IsSimulated(req.Connection) ? "simulated" : ep.Cable.DriverKind;
                    if (req.Connection.GowinMode011 && backend != "simulated" && req.Operation.StartsWith("flash.", StringComparison.Ordinal))
                        backend += "-gw2a-011";
                    string profile = $"{ep.Part?.Family ?? "auto"}/{req.Operation}/{backend}";
                    var qual = backend == "simulated" ? QualificationLevel.Simulated : QualificationLevel.Experimental;
                    // An offline VID/PID cannot distinguish an FT2232H from an
                    // emulated interface that accepts but ignores clock commands.
                    bool pendingClock = ep.Cable.DriverKind == "ftdi-mpsse" && !ep.IsSimulated(req.Connection);
                    string timing = pendingClock
                        ? req.Connection.FrequencyHz is uint hz ? $"requested ceiling {hz} Hz, pending adapter check" : "adapter default, TCK unknown"
                        : $"{ep.ClockHz} Hz";
                    var plan = new ProgrammingPlan(
                        req.Operation, tier, ep.AdapterKey, ep.Cable, ep.Part, ep.Board, pendingClock ? null : ep.ClockHz,
                        image?.Format.ToString(), image?.TotalBytes, image?.PayloadSha256,
                        req.Operation.StartsWith("flash.", StringComparison.Ordinal) ? req.FlashOffset : null,
                        req.Verify, req.BulkErase, qual,
                        $"Plan [{req.Operation}] via {ep.Cable.Id} @ {timing} ({qual})")
                        { Profile = profile, RequestedClockHz = req.Connection.FrequencyHz };
                    return new Result<(ProgrammingPlan, ResolvedEndpoint, ParsedImage?), CommandError>((plan, ep, image));
                });
            })
            .ConfigureAwait(false);

        return CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage? Image)>
            .FromRailwayResult(compiled)
            .Tap(res => Log.Debug($"Compiled plan for {req.Operation}",
                ("operation", req.Operation),
                ("profile", res.Plan.Profile),
                ("bytes", res.Image?.TotalBytes ?? 0L),
                ("clockHz", (long)res.Endpoint.ClockHz)))
            .WithContext("compile programming plan", ErrorMetadata.Of("operation", req.Operation));
    }
}
