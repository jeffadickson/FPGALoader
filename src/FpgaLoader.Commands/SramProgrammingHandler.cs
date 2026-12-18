using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Devices;
using LogForge.StaticLogger;
using RailwayForge;

namespace FpgaLoader.Commands;

/// <summary>Previews and executes volatile SRAM loads.</summary>
internal sealed class SramProgrammingHandler(
    HostAuthorizationPolicy authPolicy,
    ProgrammingPlanCompiler planner,
    AdapterSessionFactory sessions)
{
    internal Task<CommandResult<SramLoadReceipt>> LoadSramAsync(SramLoadRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.VolatileWrite, "sram.load"))
            .BindAsync(_ => planner.CompilePlanCoreAsync(new PlanCompileRequest("sram.load", req.Connection, req.ImagePath, req.FileType, ExpectedSha256: req.ExpectedSha256, SkipReset: req.SkipReset), ct))
            .BindAsync(ctx => ctx.Image is null
                ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Fail(
                    CommandError.Validation("missing_image_path", "SRAM bitstream path must not be empty."))
                : !ctx.Image.TryToContiguousBytes(out byte[] payload, out CommandError? error)
                    ? CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Fail(error!)
                    : CommandResult<(ProgrammingPlan Plan, ResolvedEndpoint Endpoint, ParsedImage Image, byte[] Payload)>.Ok(
                        (ctx.Plan, ctx.Endpoint, ctx.Image, payload)))
            .BindAsync(ctx => req.DryRun
                ? Task.FromResult(CommandResult<SramLoadReceipt>.Ok(new SramLoadReceipt(
                    ctx.Endpoint.Part?.Id ?? "auto",
                    null, 0, ctx.Image.PayloadSha256, null,
                    Verified: false, DryRun: true, PlannedBytes: ctx.Payload.Length)))
                : sessions.ExecuteWithJtagAsync(ctx.Endpoint, req.Connection, (session, token) =>
                    AdapterSessionFactory.ResolveTargetDeviceAsync(ctx.Endpoint.Catalog, ctx.Endpoint.Part, req.Connection, session, token)
                        .EnsureAsync(
                            target => target.Device is ISramProgrammable,
                            target => CommandError.Validation("sram_not_supported_by_driver",
                                $"Driver for '{target.Device.Part.Id}' ({target.Device.Qualification}) does not implement SRAM loading yet."))
                        .BindAsync(async target =>
                        {
                            using var sramStage = Log.Stage("sram.program",
                                ("part", target.Device.Part.Id),
                                ("bytes", (long)ctx.Payload.Length));
                            bool msbFirst = ctx.Image.BitOrder != ImageBitOrder.LsbFirst;
                            var load = target.Device is GowinDevice gowin
                                ? gowin.LoadSramAsync(ctx.Payload, msbFirst, null, token, ctx.Image.GowinUserCode)
                                : ((ISramProgrammable)target.Device).LoadSramAsync(ctx.Payload, msbFirst, null, token);
                            return await load
                                .TapAsync(receipt => Log.Metric("sram.bytes_loaded", receipt.BytesTransferred, "bytes", ("part", receipt.PartId)))
                                .WithContextAsync("load SRAM bitstream",
                                    ErrorMetadata.Of("part", target.Device.Part.Id),
                                    ErrorMetadata.Of("bytes", ctx.Payload.Length))
                                .ConfigureAwait(false);
                        })
                        .AsTask(), ct));
}
