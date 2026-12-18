using System.Security.Cryptography;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using LogForge.StaticLogger;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>Discovers targets and dispatches device-level operations.</summary>
internal sealed class DeviceDiscoveryHandler(
    HostAuthorizationPolicy authPolicy,
    EndpointResolver resolver,
    AdapterSessionFactory sessions,
    ProgrammerFiles files,
    string? workspaceRoot)
{
    internal Task<CommandResult<DoctorReport>> DoctorAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        resolver.ResolveEndpointAsync(conn, ct).BindAsync(ep =>
            sessions.ExecuteWithJtagAsync(ep, conn, (session, token) =>
                JtagChainController.DiscoverChainAsync(session.Transport, token)
                    .TapAsync(taps => Log.Debug($"Doctor detected {taps.Count} JTAG TAP(s)",
                        ("adapter", ep.AdapterKey),
                        ("tapCount", taps.Count)))
                    .MapAsync(taps => new DoctorReport(
                        ep.AdapterKey,
                        session.Transport.Capabilities,
                        taps,
                        $"Adapter '{ep.Cable.Id}' healthy; detected {taps.Count} TAP(s)."))
                    .AsTask(), ct));

    internal Task<CommandResult<DetectResponse>> DetectAsync(DetectRequest req, CancellationToken ct) =>
        resolver.ResolveEndpointAsync(req.Connection, ct).BindAsync(ep =>
            req.IncludeFlash && !ep.IsSimulated(req.Connection) &&
                authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load").Error is { } denied
                ? Task.FromResult(CommandResult<DetectResponse>.Fail(denied)) :
            req.IncludeFlash && ep.SpiError(req.Connection) is { } unavailable
                ? Task.FromResult(CommandResult<DetectResponse>.Fail(unavailable)) :
            sessions.ExecuteWithJtagAsync(ep, req.Connection, (session, token) =>
                JtagChainController.DiscoverChainAsync(session.Transport, token)
                    .BindAsync(async taps =>
                    {
                        var matched = taps
                            .Select(t => t.IdCode is uint id ? (ep.Catalog.MatchPartByIdCode(id)?.Id ?? $"unknown(0x{id:X8})") : "BYPASS")
                            .ToArray();
                        Log.Debug($"Detected {taps.Count} JTAG TAP(s)",
                            ("tapCount", taps.Count),
                            ("includeFlash", req.IncludeFlash));

                        if (!req.IncludeFlash)
                            return CommandResult<DetectResponse>.Ok(new DetectResponse(taps, matched, null));

                        if (!ep.IsSimulated(req.Connection))
                        {
                            // Selecting PROGRAM_SPI changes the active instruction on a live target.
                            var opened = await sessions.OpenSpiFromSessionAsync(authPolicy,
                                ep.Catalog, ep.Part, req.Connection, null, false, session, token).ConfigureAwait(false);
                            if (opened.IsFailure) return CommandResult<DetectResponse>.Fail(opened.Error!);
                            await using var forwarding = opened.Value!;
                            return await new SpiFlashEngine(forwarding, ep.Catalog).DetectAsync(token)
                                .MapAsync(flash => new DetectResponse(taps, matched, flash)).ConfigureAwait(false);
                        }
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

    internal Task<CommandResult<Unit>> ResetDeviceAsync(AdapterConnectionOptions conn, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.VolatileWrite, "device.reset"))
            .BindAsync(_ => resolver.ResolveEndpointAsync(conn, ct))
            .BindAsync(ep => sessions.ExecuteWithJtagAsync(ep, conn, (session, token) =>
                AdapterSessionFactory.ResolveTargetDeviceAsync(ep.Catalog, ep.Part, conn, session, token)
                    .BindAsync(target => target.Device.ResetAsync(token))
                    .WithContextAsync("reset target device")
                    .AsTask(), ct));

    internal Task<CommandResult<DeviceInspectResponse>> InspectDeviceAsync(DeviceInspectRequest req, CancellationToken ct)
    {
        string aspect = (req.Aspect ?? "status").Trim().ToLowerInvariant();
        return Task.FromResult(CommandResult<string>.Ok(aspect))
            .EnsureAsync(a => a is "dna" or "status" or "register",
                CommandError.Validation("unknown_inspect_aspect", $"Unknown inspect aspect '{req.Aspect}'."))
            .BindAsync(a => resolver.ResolveEndpointAsync(req.Connection, ct).MapAsync(ep => (Aspect: a, Endpoint: ep)))
            .BindAsync(ctx => sessions.ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                AdapterSessionFactory.ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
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
                    .WithContextAsync("inspect target device", ErrorMetadata.Of("aspect", ctx.Aspect))
                    .AsTask(), ct));
    }

    internal Task<CommandResult<SvfRunReceipt>> RunSvfAsync(SvfRunRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.RawJtag, "svf.run"))
            .BindAsync(_ => files.ResolveSafeLocalPath(req.SvfPath, "svf", allowGitRef: true))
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
                var shaCheck = ProgrammerFiles.VerifyExpectedSha256(sha, req.ExpectedSha256);
                if (shaCheck.IsFailure)
                    return CommandResult<(SvfPlan Plan, string Sha)>.Fail(shaCheck.Error!);
                string text = System.Text.Encoding.UTF8.GetString(rawBytes);
                return SvfParser.Parse(text).Map(plan => (Plan: plan, Sha: sha));
            })
            .BindAsync(parsed => req.DryRun
                ? Task.FromResult(CommandResult<SvfRunReceipt>.Ok(new SvfRunReceipt(0, parsed.Sha, DryRun: true, PlannedOperations: parsed.Plan.Operations.Count)))
                : resolver.ResolveEndpointAsync(req.Connection, ct).BindAsync(ep =>
                    sessions.ExecuteWithJtagAsync(ep, req.Connection, async (session, token) =>
                    {
                        using var svfStage = Log.Stage("svf.execute", ("operations", parsed.Plan.Operations.Count));
                        return await SvfExecutor.ExecuteAsync(parsed.Plan, session.Transport, token)
                            .MapAsync(ops => new SvfRunReceipt(ops, parsed.Sha))
                            .WithContextAsync("execute SVF script", ErrorMetadata.Of("operations", parsed.Plan.Operations.Count))
                            .ConfigureAwait(false);
                    }, ct)));

    internal Task<CommandResult<Unit>> ProgramOtpAsync(OtpWriteRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.IrreversibleFuse, "otp.write", req.ConfirmationToken))
            .BindAsync(_ => files.ParseImageAsync(req.ImagePath, null, ct))
            .EnsureAsync(image => image.Format != ImageFormat.Svf,
                CommandError.Validation("svf_not_valid_for_otp", "SVF script must be executed via 'svf.run', not 'otp.write'."))
            .BindAsync(_ => CommandResult<Unit>.Fail(
                CommandError.Validation("otp_unsupported", "No OTP driver is qualified.")));
}
