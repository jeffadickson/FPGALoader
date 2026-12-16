using System.Security.Cryptography;
using System.Threading.Channels;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>Handles persistent memory operations and dump publication.</summary>
internal sealed class FlashProgrammingHandler(
    HostAuthorizationPolicy authPolicy,
    ProgrammingPlanCompiler planner,
    EndpointResolver resolver,
    AdapterSessionFactory sessions,
    ProgrammerFiles files,
    AdapterSessionPool AdapterPool,
    bool allowDumpOverwrite)
{
    internal Task<CommandResult<FlashWriteReceipt>> WriteFlashAsync(FlashWriteRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.write"))
            .BindAsync(_ => req.SkipLoadBridge || req.Connection.UseDfu
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .BindAsync(_ => planner.CompilePlanCoreAsync(new PlanCompileRequest("flash.write", req.Connection, req.ImagePath, req.FileType,
                req.Offset, req.BulkErase, req.Verify, req.ExternalFlash, req.ExpectedSha256,
                req.UnprotectFirst, req.TargetFlash, req.BridgePath, req.SkipLoadBridge), ct))
            .EnsureAsync(ctx => ctx.Image is not null,
                CommandError.Validation("missing_image_path", "Flash image path must not be empty."))
            .MapAsync(ctx => (ctx.Plan, ctx.Endpoint, Image: ctx.Image!))
            .BindAsync(async ctx =>
            {
                // The compiler checks each exclusive end before an adapter can open.
                var segments = ctx.Image.Segments;
                var segOffsets = segments.Select(segment => checked(req.Offset + segment.BaseAddress)).ToArray();
                if (req.DryRun)
                {
                    return CommandResult<FlashWriteReceipt>.Ok(new FlashWriteReceipt(
                        null, req.Offset, 0, false, ctx.Image.PayloadSha256,
                        DryRun: true, PlannedBytes: ctx.Image.TotalBytes, VerificationRequested: req.Verify));
                }

                if (req.Connection.UseDfu)
                {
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
                        using var dfuStage = Log.Stage("flash.dfu.download",
                            ("vid", $"0x{dfuVid:X4}"),
                            ("pid", $"0x{dfuPid:X4}"),
                            ("alt", (int)alt),
                            ("bytes", (long)dfuPayload.Length));
                        var usbRes = UsbDeviceEnumerator.OpenUsbDevice(dfuVid, dfuPid, interfaceNumber: 0,
                            req.Connection.Serial, req.Connection.BusNumber, req.Connection.DeviceAddress);
                        if (usbRes.IsFailure)
                        {
                            return CommandResult<FlashWriteReceipt>.Fail(usbRes.Error!
                                .WithContext("DFU flash download", ErrorMetadata.Of("alt", (int)alt), ErrorMetadata.Of("bytes", dfuPayload.Length)));
                        }
                        await using var usbIo = usbRes.Value!;
                        await using var dfu = new UsbDfuTransport(usbIo);
                        var dl = await dfu.DownloadAsync(alt, dfuPayload, null, token).ConfigureAwait(false);
                        if (dl.IsFailure)
                        {
                            return CommandResult<FlashWriteReceipt>.Fail(dl.Error!
                                .WithContext("DFU flash download", ErrorMetadata.Of("alt", (int)alt), ErrorMetadata.Of("bytes", dfuPayload.Length)));
                        }
                        Log.Metric("flash.bytes_written", dfuPayload.Length, "bytes", ("transport", "dfu"));
                        return CommandResult<FlashWriteReceipt>.Ok(new FlashWriteReceipt(null, 0, dfuPayload.Length, Verified: false, ctx.Image.PayloadSha256));
                    }, ct).ConfigureAwait(false);
                }

                return await sessions.ExecuteWithSpiAsync(ctx.Endpoint, req.Connection, req.BridgePath, req.SkipLoadBridge,
                    async (engine, geom, token) =>
                    {
                        using var writeStage = Log.Stage("flash.spi.write",
                            ("segments", segments.Count),
                            ("bytes", ctx.Image.TotalBytes),
                            ("verify", req.Verify),
                            ("bulkErase", req.BulkErase));

                        // Pre-validate every segment before erasing or writing segment 0.
                        for (int i = 0; i < segments.Count; i++)
                        {
                            var planCheck = SpiFlashEngine.PlanWrite(geom, segOffsets[i], segments[i].Data.Length, bulkErase: i == 0 && req.BulkErase);
                            if (planCheck.IsFailure)
                            {
                                return CommandResult<FlashWriteReceipt>.Fail(planCheck.Error!
                                    .WithContext("plan flash segment",
                                        ErrorMetadata.Of("segment", i),
                                        ErrorMetadata.Of("offset", $"0x{segOffsets[i]:X}")));
                            }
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
                                        "Earlier segments were erased/written; verify flash contents and re-program cleanly."))
                                    .WithContext("write flash segment",
                                        ErrorMetadata.Of("segment", i),
                                        ErrorMetadata.Of("offset", $"0x{segOffsets[i]:X}"),
                                        ErrorMetadata.Of("bytes", segments[i].Data.Length)));
                            }
                            if (res.IsFailure)
                            {
                                var err = res.Error!;
                                if (i > 0 && !err.OutcomeUnknown)
                                {
                                    err = CommandError.UnknownOutcome("flash_multisegment_partial_write",
                                        $"Segment {i} failed after earlier flash segments were written: {err.Message}",
                                        new RecoveryReport("flash.write", req.Offset, ctx.Image.TotalBytes, segOffsets[i],
                                            "Earlier segments were erased/written; verify flash contents and re-program cleanly.")) with
                                    {
                                        Context = err.Context
                                    };
                                }
                                return CommandResult<FlashWriteReceipt>.Fail(err.WithContext("write flash segment",
                                    ErrorMetadata.Of("segment", i),
                                    ErrorMetadata.Of("offset", $"0x{segOffsets[i]:X}"),
                                    ErrorMetadata.Of("bytes", segments[i].Data.Length)));
                            }
                        }

                        long reportedOffset = segments.Count == 1 ? segOffsets[0] : req.Offset;
                        Log.Metric("flash.bytes_written", ctx.Image.TotalBytes, "bytes", ("transport", "spi"), ("verified", req.Verify));
                        return CommandResult<FlashWriteReceipt>.Ok(
                            new FlashWriteReceipt(geom, reportedOffset, ctx.Image.TotalBytes, req.Verify, ctx.Image.PayloadSha256, VerificationRequested: req.Verify));
                    },
                    ct).ConfigureAwait(false);
            });

    internal async Task<CommandResult<FlashDumpReceipt>> DumpFlashAsync(FlashDumpRequest req, CancellationToken ct)
    {
        if (req.Length <= 0)
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("invalid_dump_length", "Dump length must be positive."));
        if (req.Offset < 0)
            return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("invalid_offset", "Dump offset must be non-negative."));

        var safeOut = files.ResolveSafeLocalPath(req.OutputPath, "dump_output");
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
                var safeBridge = files.ResolveSafeLocalPath(req.BridgePath, "bridge", allowGitRef: true);
                if (safeBridge.IsFailure)
                    return CommandResult<FlashDumpReceipt>.Fail(safeBridge.Error!);
            }
        }

        var epRes = await resolver.ResolveEndpointAsync(req.Connection, ct).ConfigureAwait(false);
        if (epRes.IsFailure)
            return CommandResult<FlashDumpReceipt>.Fail(epRes.Error!);

        return await sessions.ExecuteWithSpiAsync(epRes.Value!, req.Connection, req.BridgePath, req.SkipLoadBridge,
            async (engine, geom, token) =>
            {
                using var dumpStage = Log.Stage("flash.spi.dump",
                    ("offset", req.Offset),
                    ("length", (long)req.Length));
                if (req.Offset > geom.SizeBytes || req.Length > geom.SizeBytes - req.Offset)
                {
                    return CommandResult<FlashDumpReceipt>.Fail(CommandError.Validation("flash_range_out_of_bounds",
                        $"Dump range [{req.Offset}..{req.Offset + (long)req.Length}) exceeds flash size {geom.SizeBytes}."));
                }

                string tempPath = $"{resolvedOutputPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    string? parentDir = Path.GetDirectoryName(resolvedOutputPath);
                    if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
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
                        {
                            return CommandResult<FlashDumpReceipt>.Fail(prodRes.Error!
                                .WithContext("dump SPI flash",
                                    ErrorMetadata.Of("offset", $"0x{req.Offset:X}"),
                                    ErrorMetadata.Of("length", req.Length)));
                        }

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
                    {
                        return CommandResult<FlashDumpReceipt>.Fail(readRes.Error!
                            .WithContext("dump SPI flash",
                                ErrorMetadata.Of("offset", $"0x{req.Offset:X}"),
                                ErrorMetadata.Of("length", req.Length)));
                    }

                    File.Move(tempPath, resolvedOutputPath, overwrite: allowDumpOverwrite);
                    string hash = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    Log.Metric("flash.bytes_dumped", bytesWritten, "bytes");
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

    internal Task<CommandResult<Unit>> EraseFlashAsync(FlashEraseRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.erase"))
            .BindAsync(_ => req.SkipLoadBridge
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .EnsureAsync(_ => req.Offset >= 0 && (req.BulkErase || req.Length > 0),
                CommandError.Validation("invalid_erase_range", "Erase offset must be non-negative and length must be positive unless bulk erase is selected."))
            .BindAsync(_ => !req.SkipLoadBridge && !string.IsNullOrWhiteSpace(req.BridgePath)
                ? files.ResolveSafeLocalPath(req.BridgePath!, "bridge", allowGitRef: true).Map(_ => Unit.Value)
                : CommandResult<Unit>.Ok(Unit.Value))
            .BindAsync(_ => resolver.ResolveEndpointAsync(req.Connection, ct))
            .BindAsync(ep => sessions.ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                async (engine, geom, token) =>
                {
                    using var eraseStage = Log.Stage("flash.spi.erase",
                        ("offset", req.Offset),
                        ("length", req.BulkErase ? geom.SizeBytes : req.Length),
                        ("bulkErase", req.BulkErase));
                    return await SpiFlashEngine.PlanWrite(geom, req.Offset, req.BulkErase ? geom.SizeBytes : req.Length, req.BulkErase)
                        .BindValueTaskAsync(plan => engine.EraseAsync(geom, plan, req.UnprotectFirst, null, token))
                        .WithContextAsync("erase SPI flash",
                            ErrorMetadata.Of("offset", $"0x{req.Offset:X}"),
                            ErrorMetadata.Of("bulkErase", req.BulkErase))
                        .ConfigureAwait(false);
                },
                ct));

    internal Task<CommandResult<Unit>> ProtectFlashAsync(FlashProtectRequest req, CancellationToken ct) =>
        Task.FromResult(authPolicy.Authorize(AuthorizationTier.PersistentWrite, "flash.protect"))
            .BindAsync(_ => req.SkipLoadBridge
                ? CommandResult<Unit>.Ok(Unit.Value)
                : authPolicy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load"))
            .BindAsync(_ => !req.SkipLoadBridge && !string.IsNullOrWhiteSpace(req.BridgePath)
                ? files.ResolveSafeLocalPath(req.BridgePath!, "bridge", allowGitRef: true).Map(_ => Unit.Value)
                : CommandResult<Unit>.Ok(Unit.Value))
            .BindAsync(_ => resolver.ResolveEndpointAsync(req.Connection, ct))
            .BindAsync(ep => sessions.ExecuteWithSpiAsync(ep, req.Connection, req.BridgePath, req.SkipLoadBridge,
                async (engine, geom, token) =>
                {
                    using var protectStage = Log.Stage("flash.spi.protect", ("protect", req.Protect));
                    return await engine.SetProtectionAsync(geom, req.Protect, token)
                        .WithContextAsync("set SPI flash protection", ErrorMetadata.Of("protect", req.Protect))
                        .ConfigureAwait(false);
                },
                ct));
}
