using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Memory;

/// <summary>Resolved SPI NOR flash geometry from JEDEC ID, JESD216 SFDP, and catalog quirks.</summary>
public sealed record SpiFlashGeometry(
    byte ManufacturerId,
    byte MemoryType,
    byte CapacityCode,
    string VendorName,
    string ModelName,
    long SizeBytes,
    int PageSizeBytes,
    int SectorSizeBytes,
    byte SectorEraseOpcode,
    bool RequiresGlobalBlockUnlock,
    bool Supports4ByteAddressing,
    bool SfdpDiscovered,
    byte StatusRegister);

/// <summary>Planned erase and program transactions validated offline before mutating flash (FPL-007).</summary>
public sealed record SpiFlashWritePlan(
    long Offset,
    long PayloadBytes,
    bool BulkErase,
    IReadOnlyList<(long Address, int SizeBytes, byte Opcode)> EraseOperations,
    int PageProgramCount);

/// <summary>
/// Clean-room SPI NOR flash engine implementing JEDEC 0x9F + JESD216 SFDP discovery, minimal sector erase planning,
/// protection control, verification, and <c>OutcomeUnknown</c> recovery tracking (FPL-002, FPL-007).
/// </summary>
public sealed class SpiFlashEngine
{
    private const byte CmdReadJedecId = 0x9F;
    private const byte CmdReadSfdp = 0x5A;
    private const byte CmdReadStatus1 = 0x05;
    private const byte CmdWriteEnable = 0x06;
    private const byte CmdWriteStatus1 = 0x01;
    private const byte CmdGlobalBlockUnlock = 0x98;
    private const byte CmdReadData3B = 0x03;
    private const byte CmdReadData4B = 0x13;
    private const byte CmdPageProgram3B = 0x02;
    private const byte CmdPageProgram4B = 0x12;
    private const byte CmdBulkErase = 0xC7;
    private const byte CmdEnter4B = 0xB7;
    private const byte CmdExit4B = 0xE9;

    private static readonly byte[] CmdReadJedecBytes = [CmdReadJedecId];
    private static readonly byte[] CmdReadSfdpBytes = [CmdReadSfdp, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] CmdReadStatus1Bytes = [CmdReadStatus1];
    private static readonly byte[] CmdWriteEnableBytes = [CmdWriteEnable];
    private static readonly byte[] CmdGlobalBlockUnlockBytes = [CmdGlobalBlockUnlock];
    private static readonly byte[] CmdBulkEraseBytes = [CmdBulkErase];
    private static readonly byte[] CmdEnter4BBytes = [CmdEnter4B];
    private static readonly byte[] CmdExit4BBytes = [CmdExit4B];

    private readonly ISpiTransport spi;
    private readonly HardwareCatalog catalog;

    /// <summary>Initializes an SPI flash engine over an <see cref="ISpiTransport"/>.</summary>
    public SpiFlashEngine(ISpiTransport spi, HardwareCatalog? catalog = null)
    {
        this.spi = spi ?? throw new ArgumentNullException(nameof(spi));
        this.catalog = catalog ?? HardwareCatalog.Default;
    }

    /// <summary>Probes JEDEC ID, optional JESD216 SFDP table, and status register read-only.</summary>
    public ValueTask<CommandResult<SpiFlashGeometry>> DetectAsync(CancellationToken cancellationToken) =>
        spi.TransferAsync(CmdReadJedecBytes, 3, SpiTransferMode.Single, cancellationToken)
            .EnsureAsync(
                id => id.Length >= 3
                      && !(id[0] == 0xFF && id[1] == 0xFF && id[2] == 0xFF)
                      && !(id[0] == 0x00 && id[1] == 0x00 && id[2] == 0x00),
                CommandError.Execution("no_spi_flash",
                    "No SPI flash responded to JEDEC 0x9F probe (received all 0xFF/0x00)."))
            .BindAsync(async id =>
            {
                byte mfg = id[0];
                byte type = id[1];
                byte cap = id[2];
                ushort typeCap = (ushort)((type << 8) | cap);

                var quirk = catalog.FindFlashQuirk(mfg, typeCap);
                byte sr = (await spi.TransferAsync(CmdReadStatus1Bytes, 1, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false))
                    .Map(rx => rx.Length >= 1 ? rx[0] : (byte)0)
                    .Recover((byte)0);

                // Try JESD216 SFDP (0x5A + 3-byte addr 0x000000 + 1 dummy byte)
                SfdpParameters? sfdp = (await spi.TransferAsync(CmdReadSfdpBytes, 256, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false))
                    .Bind(buf => SfdpParser.Parse(buf))
                    .Map(p => (SfdpParameters?)p)
                    .Recover((SfdpParameters?)null);

                long sizeBytes = quirk?.OverrideSizeBytes
                    ?? sfdp?.SizeBytes
                    ?? InferSizeFromJedecCapacity(cap);

                int pageSize = quirk?.PageSizeBytes ?? sfdp?.PageSizeBytes ?? 256;
                int sectorSize = quirk?.SectorSizeBytes ?? (sfdp?.EraseTypes.FirstOrDefault()?.SizeBytes ?? 4096);
                byte defaultSectorOpcode = sectorSize switch
                {
                    65536 => 0xD8,
                    32768 => 0x52,
                    _ => 0x20,
                };
                byte sectorOpcode = sfdp?.EraseTypes.FirstOrDefault(e => e.SizeBytes == sectorSize)?.Opcode ?? defaultSectorOpcode;
                bool supports4B = quirk?.Supports4ByteAddressing ?? (sfdp?.Supports4ByteAddressing ?? (sizeBytes > 16 * 1024 * 1024));

                return CommandResult<SpiFlashGeometry>.Ok(new SpiFlashGeometry(
                    ManufacturerId: mfg,
                    MemoryType: type,
                    CapacityCode: cap,
                    VendorName: quirk?.VendorName ?? $"JEDEC 0x{mfg:X2}",
                    ModelName: quirk?.ModelName ?? $"0x{typeCap:X4}",
                    SizeBytes: sizeBytes,
                    PageSizeBytes: pageSize,
                    SectorSizeBytes: sectorSize,
                    SectorEraseOpcode: sectorOpcode,
                    RequiresGlobalBlockUnlock: quirk?.RequiresGlobalBlockUnlock ?? false,
                    Supports4ByteAddressing: supports4B,
                    SfdpDiscovered: sfdp is not null,
                    StatusRegister: sr));
            })
            .WithContextAsync("probe SPI flash JEDEC ID");

    /// <summary>Computes minimal sector erase and page program plan, validating bounds before any write.</summary>
    public static CommandResult<SpiFlashWritePlan> PlanWrite(
        SpiFlashGeometry geometry,
        long offset,
        long payloadBytes,
        bool bulkErase)
    {
        Result<SpiFlashWritePlan, CommandError> res = new Result<SpiFlashGeometry, CommandError>(geometry)
            .Ensure(g => g.SectorSizeBytes > 0 && g.PageSizeBytes > 0,
                CommandError.Validation("invalid_flash_geometry", "Flash page and sector sizes must be positive."))
            .Ensure(_ => offset >= 0 && payloadBytes > 0,
                CommandError.Validation("invalid_flash_range", "Flash offset must be >= 0 and length > 0."))
            .Ensure(g => offset <= g.SizeBytes && payloadBytes <= g.SizeBytes - offset,
                g => CommandError.Validation("flash_range_overflow",
                    $"Range [0x{offset:X}, +{payloadBytes}) exceeds flash size {g.SizeBytes} bytes."))
            .Ensure(g => !(g.SizeBytes > 16 * 1024 * 1024 && !g.Supports4ByteAddressing),
                g => CommandError.Validation("flash_4byte_unsupported",
                    $"Flash exceeds 16 MiB ({g.SizeBytes} bytes) but does not declare 4-byte addressing."))
            .Bind(g =>
            {
                try
                {
                    var erases = new List<(long Address, int SizeBytes, byte Opcode)>();
                    if (!bulkErase)
                    {
                        long sectorSize = g.SectorSizeBytes;
                        long firstSector = (offset / sectorSize) * sectorSize;
                        long end = checked(offset + payloadBytes);
                        long sectorCount = checked((end - firstSector + sectorSize - 1) / sectorSize);
                        if (sectorCount > 262_144)
                        {
                            return new Result<SpiFlashWritePlan, CommandError>(CommandError.Validation("flash_plan_too_large",
                                $"Erase plan exceeds maximum 262144 sectors ({sectorCount})."));
                        }
                        for (long addr = firstSector; addr < end; addr += sectorSize)
                            erases.Add((addr, checked((int)sectorSize), g.SectorEraseOpcode));
                    }

                    long pageCount = checked((payloadBytes + g.PageSizeBytes - 1) / g.PageSizeBytes);
                    int pages = checked((int)Math.Min(int.MaxValue, pageCount));
                    return new Result<SpiFlashWritePlan, CommandError>(new SpiFlashWritePlan(offset, payloadBytes, bulkErase, erases, pages));
                }
                catch (OverflowException ex)
                {
                    return new Result<SpiFlashWritePlan, CommandError>(CommandError.Validation("flash_plan_overflow",
                        $"Flash write plan arithmetic overflow: {ex.Message}"));
                }
            });

        return CommandResult<SpiFlashWritePlan>.FromRailwayResult(res);
    }

    /// <summary>Reads <paramref name="length"/> bytes from flash starting at <paramref name="offset"/>.</summary>
    public ValueTask<CommandResult<byte[]>> ReadAsync(
        SpiFlashGeometry geometry,
        long offset,
        int length,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        ReadCoreAsync(geometry, offset, length, progress, cancellationToken)
            .WithContextAsync("read SPI flash");

    private async ValueTask<CommandResult<byte[]>> ReadCoreAsync(
        SpiFlashGeometry geometry,
        long offset,
        int length,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (offset < 0 || length <= 0 || offset > geometry.SizeBytes || length > geometry.SizeBytes - offset)
            return CommandResult<byte[]>.Fail(CommandError.Validation("invalid_flash_read_range", "Read range exceeds flash bounds."));

        bool use4B = offset + length > 16 * 1024 * 1024;
        bool entered4B = false;
        if (use4B)
        {
            var enter4B = await spi.TransferAsync(CmdEnter4BBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (enter4B.IsFailure) return CommandResult<byte[]>.Fail(enter4B.Error!);
            entered4B = true;
        }

        try
        {
            byte[] output = new byte[length];
            const int chunkMax = 4096;
            int done = 0;
            while (done < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = Math.Min(chunkMax, length - done);
                byte[] cmd = BuildAddressCommand(use4B ? CmdReadData4B : CmdReadData3B, offset + done, use4B);
                var rx = await spi.TransferAsync(cmd, chunk, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (rx.IsFailure)
                    return CommandResult<byte[]>.Fail(rx.Error!);
                if (rx.Value!.Length < chunk)
                {
                    return CommandResult<byte[]>.Fail(CommandError.Execution("short_spi_read",
                        $"SPI read at 0x{offset + done:X} returned {rx.Value.Length} bytes, expected {chunk}."));
                }
                rx.Value.AsSpan(0, chunk).CopyTo(output.AsSpan(done));
                done += chunk;
                progress?.Report(new ProgrammingProgress(OperationPhase.Dumping, done, length, $"Reading flash {done}/{length} bytes"));
            }

            return CommandResult<byte[]>.Ok(output);
        }
        finally
        {
            if (entered4B)
                await TryExit4ByteModeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Streams flash chunks into a bounded <see cref="ChannelWriter{T}"/> for overlapped I/O and hashing.
    /// Buffers are rented from <see cref="System.Buffers.ArrayPool{T}.Shared"/>; consumers must return each buffer in a finally block.
    /// Always completes the writer upon completion, failure, or cancellation.
    /// </summary>
    public Task<CommandResult<Unit>> StreamReadToChannelAsync(
        SpiFlashGeometry geometry,
        long offset,
        int length,
        ChannelWriter<(byte[] Buffer, int Length)> writer,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        StreamReadToChannelCoreAsync(geometry, offset, length, writer, progress, cancellationToken)
            .WithContextAsync("read SPI flash");

    private async Task<CommandResult<Unit>> StreamReadToChannelCoreAsync(
        SpiFlashGeometry geometry,
        long offset,
        int length,
        ChannelWriter<(byte[] Buffer, int Length)> writer,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(writer);

        if (offset < 0 || length <= 0 || offset > geometry.SizeBytes || length > geometry.SizeBytes - offset)
        {
            writer.TryComplete();
            return CommandResult<Unit>.Fail(CommandError.Validation("invalid_flash_read_range", "Read range exceeds flash bounds."));
        }

        bool entered4B = false;
        try
        {
            bool use4B = offset + length > 16 * 1024 * 1024;
            if (use4B)
            {
                var enter4B = await spi.TransferAsync(CmdEnter4BBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (enter4B.IsFailure)
                    return CommandResult<Unit>.Fail(enter4B.Error!);
                entered4B = true;
            }

            const int chunkMax = 4096;
            int done = 0;
            while (done < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = Math.Min(chunkMax, length - done);
                byte[] cmd = BuildAddressCommand(use4B ? CmdReadData4B : CmdReadData3B, offset + done, use4B);
                var rx = await spi.TransferAsync(cmd, chunk, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (rx.IsFailure)
                    return CommandResult<Unit>.Fail(rx.Error!);
                if (rx.Value!.Length < chunk)
                {
                    return CommandResult<Unit>.Fail(CommandError.Execution("short_spi_read",
                        $"SPI read at 0x{offset + done:X} returned {rx.Value.Length} bytes, expected {chunk}."));
                }

                byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(chunk);
                bool handedOff = false;
                try
                {
                    rx.Value.AsSpan(0, chunk).CopyTo(rented);
                    await writer.WriteAsync((rented, chunk), cancellationToken).ConfigureAwait(false);
                    handedOff = true;
                }
                finally
                {
                    if (!handedOff)
                        System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                }

                done += chunk;
                progress?.Report(new ProgrammingProgress(OperationPhase.Dumping, done, length, $"Reading flash {done}/{length} bytes"));
            }

            return CommandResult<Unit>.Ok(Unit.Value);
        }
        finally
        {
            if (entered4B)
                await TryExit4ByteModeAsync().ConfigureAwait(false);
            writer.TryComplete();
        }
    }

    /// <summary>Erases the planned flash sectors or full chip.</summary>
    public ValueTask<CommandResult<Unit>> EraseAsync(
        SpiFlashGeometry geometry,
        SpiFlashWritePlan plan,
        bool unprotectFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        EraseCoreAsync(geometry, plan, unprotectFirst, progress, cancellationToken)
            .WithContextAsync("erase SPI flash");

    private async ValueTask<CommandResult<Unit>> EraseCoreAsync(
        SpiFlashGeometry geometry,
        SpiFlashWritePlan plan,
        bool unprotectFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool protectionMutated = false;
        if (unprotectFirst)
        {
            var unprot = await SetProtectionAsync(geometry, protect: false, cancellationToken).ConfigureAwait(false);
            if (unprot.IsFailure) return unprot;
            protectionMutated = true;
        }

        if (plan.BulkErase)
        {
            bool bulkDispatched = false;
            try
            {
                var wren = await spi.TransferAsync(CmdWriteEnableBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (wren.IsFailure)
                {
                    return protectionMutated
                        ? CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_erase_ambiguous",
                            $"Bulk erase write-enable failed after unprotecting flash: {wren.Error!.Message}",
                            new RecoveryReport("flash.erase", 0, geometry.SizeBytes, null,
                                "Block protection was modified; inspect status/contents before retrying.")))
                        : CommandResult<Unit>.Fail(wren.Error!);
                }

                bulkDispatched = true;
                var bulk = await spi.TransferAsync(CmdBulkEraseBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (bulk.IsFailure)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_bulk_erase_ambiguous",
                        $"Bulk erase failed after command dispatch: {bulk.Error!.Message}",
                        new RecoveryReport("flash.erase", 0, geometry.SizeBytes, null,
                            "Inspect flash contents via dump/detect before retrying bulk erase.")));
                }

                var wait = await WaitReadyAsync("flash.erase", 0, geometry.SizeBytes, null, cancellationToken, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
                if (wait.IsFailure) return wait;
                progress?.Report(new ProgrammingProgress(OperationPhase.Erasing, 1, 1, "Bulk erase complete"));
                return CommandResult<Unit>.Ok(Unit.Value);
            }
            catch (OperationCanceledException) when (bulkDispatched || protectionMutated)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_bulk_erase_cancelled",
                    "Bulk erase cancelled after mutating flash state.",
                    new RecoveryReport("flash.erase", 0, geometry.SizeBytes, null,
                        "Inspect flash contents and status register before retrying bulk erase.")));
            }
        }

        bool use4B = plan.Offset + plan.PayloadBytes > 16 * 1024 * 1024;
        bool entered4B = false;
        if (use4B)
        {
            try
            {
                var enter4B = await spi.TransferAsync(CmdEnter4BBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (enter4B.IsFailure)
                    return UnknownIfMutated(protectionMutated ? 0 : null, "flash.erase", plan.Offset, plan.PayloadBytes, enter4B.Error!);
                entered4B = true;
            }
            catch (OperationCanceledException) when (protectionMutated)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_erase_cancelled",
                    "Flash erase cancelled after clearing block protection.",
                    new RecoveryReport("flash.erase", plan.Offset, plan.PayloadBytes, null,
                        "Block protection was modified; inspect status/contents before retrying.")));
            }
        }

        long? lastConfirmed = null;
        bool sectorDispatched = false;
        long currentSectorAddr = plan.Offset;
        long currentSectorSize = plan.PayloadBytes;
        try
        {
            for (int i = 0; i < plan.EraseOperations.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (lastConfirmed.HasValue || protectionMutated)
                    {
                        return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_erase_cancelled",
                            lastConfirmed.HasValue
                                ? $"Sector erase cancelled after erasing up to 0x{lastConfirmed.Value:X}."
                                : "Sector erase cancelled after clearing block protection.",
                            new RecoveryReport("flash.erase", lastConfirmed ?? plan.Offset, plan.PayloadBytes, lastConfirmed,
                                "Inspect flash status and partially erased sectors before retrying.")));
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var (addr, size, opcode) = plan.EraseOperations[i];
                currentSectorAddr = addr;
                currentSectorSize = size;
                byte eraseOpcode = use4B ? To4ByteEraseOpcode(opcode) : opcode;
                var wren = await spi.TransferAsync(CmdWriteEnableBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (wren.IsFailure)
                    return UnknownIfMutated(lastConfirmed ?? (protectionMutated ? plan.Offset : null), "flash.erase", plan.Offset, plan.PayloadBytes, wren.Error!);

                byte[] cmd = BuildAddressCommand(eraseOpcode, addr, use4B);
                sectorDispatched = true;
                var eraseRes = await spi.TransferAsync(cmd, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                if (eraseRes.IsFailure)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_sector_erase_ambiguous",
                        $"Sector erase at 0x{addr:X} failed after dispatch: {eraseRes.Error!.Message}",
                        new RecoveryReport("flash.erase", addr, size, lastConfirmed,
                            "Read affected sector before retrying; do not auto-replay.")));
                }

                var wait = await WaitReadyAsync("flash.erase", addr, size, lastConfirmed, cancellationToken).ConfigureAwait(false);
                if (wait.IsFailure) return wait;
                sectorDispatched = false;
                lastConfirmed = addr + size;
                progress?.Report(new ProgrammingProgress(OperationPhase.Erasing, i + 1, plan.EraseOperations.Count,
                    $"Erased sector {i + 1}/{plan.EraseOperations.Count}"));
            }

            return CommandResult<Unit>.Ok(Unit.Value);
        }
        catch (OperationCanceledException) when (sectorDispatched || lastConfirmed.HasValue || protectionMutated)
        {
            return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_erase_cancelled",
                sectorDispatched
                    ? $"Sector erase at 0x{currentSectorAddr:X} cancelled after command dispatch."
                    : lastConfirmed.HasValue
                        ? $"Sector erase cancelled after erasing up to 0x{lastConfirmed.Value:X}."
                        : "Sector erase cancelled after clearing block protection.",
                new RecoveryReport("flash.erase", currentSectorAddr, currentSectorSize, lastConfirmed,
                    "Inspect flash status and affected sectors before retrying; do not auto-replay.")));
        }
        finally
        {
            if (entered4B)
                await TryExit4ByteModeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Erases, programs, and optionally verifies <paramref name="payload"/> in flash (FPL-002, FPL-007).</summary>
    public ValueTask<CommandResult<Unit>> WriteAndVerifyAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        bool bulkErase,
        bool unprotectFirst,
        bool verify,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        WriteAndVerifyCoreAsync(geometry, offset, payload, bulkErase, unprotectFirst, verify, progress, cancellationToken)
            .WithContextAsync("write and verify SPI flash");

    private async ValueTask<CommandResult<Unit>> WriteAndVerifyCoreAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        bool bulkErase,
        bool unprotectFirst,
        bool verify,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var planRes = PlanWrite(geometry, offset, payload.Length, bulkErase);
        if (planRes.IsFailure) return CommandResult<Unit>.Fail(planRes.Error!);
        var plan = planRes.Value!;

        // Preserve any non-0xFF adjacent data inside unaligned boundary sectors prior to erase.
        byte[]? preservedPrefix = null;
        byte[]? preservedSuffix = null;
        long prefixOffset = 0;
        long suffixOffset = 0;
        if (!bulkErase && plan.EraseOperations.Count > 0)
        {
            long firstSector = plan.EraseOperations[0].Address;
            if (offset > firstSector)
            {
                int prefixLen = (int)(offset - firstSector);
                var preRead = await ReadAsync(geometry, firstSector, prefixLen, null, cancellationToken).ConfigureAwait(false);
                if (preRead.IsFailure) return CommandResult<Unit>.Fail(preRead.Error!);
                if (!BitstreamSimd.IsAllErased(preRead.Value))
                {
                    preservedPrefix = preRead.Value;
                    prefixOffset = firstSector;
                }
            }

            var lastSector = plan.EraseOperations[^1];
            long writeEnd = offset + payload.Length;
            long lastSectorEnd = lastSector.Address + lastSector.SizeBytes;
            if (writeEnd < lastSectorEnd)
            {
                int suffixLen = (int)(lastSectorEnd - writeEnd);
                var sufRead = await ReadAsync(geometry, writeEnd, suffixLen, null, cancellationToken).ConfigureAwait(false);
                if (sufRead.IsFailure) return CommandResult<Unit>.Fail(sufRead.Error!);
                if (!BitstreamSimd.IsAllErased(sufRead.Value))
                {
                    preservedSuffix = sufRead.Value;
                    suffixOffset = writeEnd;
                }
            }
        }

        var eraseRes = await EraseAsync(geometry, plan, unprotectFirst, progress, cancellationToken).ConfigureAwait(false);
        if (eraseRes.IsFailure) return eraseRes;

        bool use4B = offset + payload.Length > 16 * 1024 * 1024;
        bool entered4B = false;
        if (use4B)
        {
            CommandResult<byte[]> enter4B;
            try
            {
                enter4B = await spi.TransferAsync(CmdEnter4BBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_write_cancelled",
                    "Sectors were erased, but flash write was cancelled before Enter-4-Byte.",
                    new RecoveryReport("flash.write", offset, payload.Length, null, "Re-probe flash and inspect erased range.")));
            }
            if (enter4B.IsFailure)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_enter4b_after_erase",
                    $"Sectors were erased, but Enter-4-Byte command failed: {enter4B.Error!.Message}",
                    new RecoveryReport("flash.write", offset, payload.Length, null, "Re-probe flash and inspect erased range.")));
            }
            entered4B = true;
        }

        try
        {
            if (preservedPrefix is not null)
            {
                var preWr = await ProgramPagesAsync(geometry, prefixOffset, preservedPrefix, use4B, erasedPrior: true, null, cancellationToken).ConfigureAwait(false);
                if (preWr.IsFailure) return preWr;
            }

            var wrRes = await ProgramPagesAsync(geometry, offset, payload, use4B, erasedPrior: true, progress, cancellationToken).ConfigureAwait(false);
            if (wrRes.IsFailure) return wrRes;

            if (preservedSuffix is not null)
            {
                var sufWr = await ProgramPagesAsync(geometry, suffixOffset, preservedSuffix, use4B, erasedPrior: true, null, cancellationToken).ConfigureAwait(false);
                if (sufWr.IsFailure) return sufWr;
            }

            if (verify)
            {
                try
                {
                    return await VerifyFlashAsync(geometry, offset, payload, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_verify_cancelled",
                        $"Flash was written at 0x{offset:X}, but verification readback was cancelled.",
                        new RecoveryReport("flash.write", offset, payload.Length, offset + payload.Length,
                            "Flash contents may be valid; re-read to verify before re-erasing.")));
                }
            }

            return CommandResult<Unit>.Ok(Unit.Value);
        }
        finally
        {
            if (entered4B)
                await TryExit4ByteModeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<CommandResult<Unit>> ProgramPagesAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        bool use4B,
        bool erasedPrior,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        int pos = 0;
        long? lastConfirmed = null;
        int maxPacketLen = (use4B ? 5 : 4) + geometry.PageSizeBytes;
        byte[] packet = ArrayPool<byte>.Shared.Rent(maxPacketLen);
        try
        {
            while (pos < payload.Length)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (erasedPrior || lastConfirmed.HasValue)
                    {
                        return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_write_cancelled",
                            $"Flash programming cancelled at 0x{offset + pos:X}.",
                            new RecoveryReport("flash.write", offset + pos, payload.Length - pos, lastConfirmed,
                                "Verify partially programmed flash contents before re-erasing.")));
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                long currentAddr = offset + pos;
                int pageRemain = geometry.PageSizeBytes - (int)(currentAddr % geometry.PageSizeBytes);
                int chunk = Math.Min(pageRemain, payload.Length - pos);

                // Sectors/chip were just erased to 0xFF; blank-check with SIMD and skip programming all-0xFF pages.
                ReadOnlySpan<byte> slice = payload.Span.Slice(pos, chunk);
                if (BitstreamSimd.IsAllErased(slice))
                {
                    pos += chunk;
                    lastConfirmed = offset + pos;
                    progress?.Report(new ProgrammingProgress(OperationPhase.Writing, pos, payload.Length,
                        $"Skipped blank page {pos}/{payload.Length} bytes"));
                    continue;
                }

                CommandResult<byte[]> wren;
                try
                {
                    wren = await spi.TransferAsync(CmdWriteEnableBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (erasedPrior || lastConfirmed.HasValue)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_write_cancelled",
                        $"Flash programming cancelled during WREN at 0x{currentAddr:X}.",
                        new RecoveryReport("flash.write", currentAddr, chunk, lastConfirmed,
                            "Verify partially programmed flash contents before re-erasing.")));
                }
                if (wren.IsFailure)
                    return UnknownIfMutated(erasedPrior ? offset : lastConfirmed, "flash.write", currentAddr, chunk, wren.Error!);

                byte[] header = BuildAddressCommand(use4B ? CmdPageProgram4B : CmdPageProgram3B, currentAddr, use4B);
                int packetLen = header.Length + chunk;
                header.CopyTo(packet, 0);
                slice.CopyTo(packet.AsSpan(header.Length));

                CommandResult<byte[]> prog;
                try
                {
                    prog = await spi.TransferAsync(packet.AsMemory(0, packetLen), 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_write_cancelled",
                        $"Page program at 0x{currentAddr:X} cancelled during transfer.",
                        new RecoveryReport("flash.write", currentAddr, chunk, lastConfirmed,
                            "Verify written range with readback before re-erasing and reprogramming.")));
                }
                if (prog.IsFailure)
                {
                    return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_program_ambiguous",
                        $"Page program at 0x{currentAddr:X} failed after dispatch: {prog.Error!.Message}",
                        new RecoveryReport("flash.write", currentAddr, chunk, lastConfirmed,
                            "Verify written range with readback before re-erasing and reprogramming.")));
                }

                var wait = await WaitReadyAsync("flash.write", currentAddr, chunk, lastConfirmed, cancellationToken).ConfigureAwait(false);
                if (wait.IsFailure) return wait;

                pos += chunk;
                lastConfirmed = offset + pos;
                progress?.Report(new ProgrammingProgress(OperationPhase.Writing, pos, payload.Length,
                    $"Programmed {pos}/{payload.Length} bytes"));
            }

            return CommandResult<Unit>.Ok(Unit.Value);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private async ValueTask<CommandResult<Unit>> VerifyFlashAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var rd = await ReadAsync(geometry, offset, payload.Length, progress, cancellationToken).ConfigureAwait(false);
        if (rd.IsFailure)
        {
            return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_verify_read_failed",
                $"Flash was written, but verification readback failed: {rd.Error!.Message}",
                new RecoveryReport("flash.write", offset, payload.Length, offset + payload.Length,
                    "Flash contents may be valid; re-read to verify before re-erasing.")));
        }

        byte[] actual = rd.Value!;
        int mismatchIdx = BitstreamSimd.IndexOfFirstMismatch(payload.Span, actual);
        if (mismatchIdx >= 0)
        {
            byte exp = mismatchIdx < payload.Length ? payload.Span[mismatchIdx] : (byte)0;
            byte got = mismatchIdx < actual.Length ? actual[mismatchIdx] : (byte)0;
            return CommandResult<Unit>.Fail(CommandError.Execution("flash_verify_mismatch",
                $"Verification mismatch at offset 0x{offset + mismatchIdx:X} (expected 0x{exp:X2}, read 0x{got:X2})."));
        }

        progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, payload.Length, payload.Length, "Flash verification passed"));
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <summary>Sets or clears block protection (including SST26 global block unlock) while preserving non-BP status bits.</summary>
    public ValueTask<CommandResult<Unit>> SetProtectionAsync(
        SpiFlashGeometry geometry,
        bool protect,
        CancellationToken cancellationToken) =>
        SetProtectionCoreAsync(geometry, protect, cancellationToken)
            .WithContextAsync("configure SPI flash protection");

    private async ValueTask<CommandResult<Unit>> SetProtectionCoreAsync(
        SpiFlashGeometry geometry,
        bool protect,
        CancellationToken cancellationToken)
    {
        var srRes = await spi.TransferAsync(CmdReadStatus1Bytes, 1, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
        if (srRes.IsFailure) return CommandResult<Unit>.Fail(srRes.Error!);
        byte currentSr = srRes.Value!.Length > 0 ? srRes.Value[0] : (byte)0;

        var wren = await spi.TransferAsync(CmdWriteEnableBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
        if (wren.IsFailure) return CommandResult<Unit>.Fail(wren.Error!);

        bool unlocked = false;
        if (!protect && geometry.RequiresGlobalBlockUnlock)
        {
            var ulk = await spi.TransferAsync(CmdGlobalBlockUnlockBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (ulk.IsFailure)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_global_unlock_ambiguous",
                    $"SST26 Global Block Unlock (0x98) failed after dispatch: {ulk.Error!.Message}",
                    new RecoveryReport("flash.protect", 0, 0, null, "Re-probe SST26 block protection before retrying.")));
            }
            unlocked = true;
            if ((currentSr & 0x1C) == 0)
                return CommandResult<Unit>.Ok(Unit.Value);
        }

        // Preserve non-BP bits (e.g., Quad Enable bit 6 on Macronix/ISSI and SRP0 bit 7); clear BP3/TB bit 5 when unprotecting unless Macronix QE=1 mode requires caution.
        byte bpMask = geometry.ManufacturerId == 0xC2 || protect ? (byte)0x1C : (byte)0x3C;
        byte targetSr = (byte)((currentSr & ~bpMask) | (protect ? 0x1C : 0x00));
        CommandResult<byte[]> wren2;
        try
        {
            wren2 = await spi.TransferAsync(CmdWriteEnableBytes, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (unlocked)
        {
            return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_protect_cancelled",
                "Protection update cancelled after SST26 global block unlock.",
                new RecoveryReport("flash.protect", 0, 0, null, "Re-read flash protection state before retrying.")));
        }
        if (wren2.IsFailure)
        {
            return CommandResult<Unit>.Fail(unlocked
                ? CommandError.UnknownOutcome("flash_protect_wren_failed",
                    $"Write-enable before WRSR failed after global block unlock: {wren2.Error!.Message}",
                    new RecoveryReport("flash.protect", 0, 0, null, "Re-read flash status register and protection lock state."))
                : wren2.Error!);
        }

        CommandResult<byte[]> wrsr;
        try
        {
            wrsr = await spi.TransferAsync(new byte[] { CmdWriteStatus1, targetSr }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wrsr_cancelled",
                "WRSR cancelled during dispatch.",
                new RecoveryReport("flash.protect", 0, 0, null, "Re-read flash status register 1 to verify protection bits.")));
        }
        if (wrsr.IsFailure)
        {
            return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wrsr_ambiguous",
                $"WRSR failed after dispatch: {wrsr.Error!.Message}",
                new RecoveryReport("flash.protect", 0, 0, null, "Re-read flash status register 1 to verify protection bits.")));
        }

        return await WaitReadyAsync("flash.protect", 0, 0, null, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask TryExit4ByteModeAsync()
    {
        try
        {
            _ = await spi.TransferAsync(CmdExit4BBytes, 0, SpiTransferMode.Single, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort cleanup exit from 4-byte mode.
        }
    }

    private async ValueTask<CommandResult<Unit>> WaitReadyAsync(
        string opName,
        long addr,
        long len,
        long? lastConfirmed,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        TimeSpan budget = timeout ?? TimeSpan.FromSeconds(5);
        long startedAt = Stopwatch.GetTimestamp();
        int delayMs = 1;

        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_cancelled",
                    $"Operation {opName} at 0x{addr:X} cancelled while awaiting flash WIP completion.",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Hardware write/erase was already dispatched; inspect flash status before retrying.")));
            }

            CommandResult<byte[]> sr;
            try
            {
                sr = await spi.TransferAsync(CmdReadStatus1Bytes, 1, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_cancelled",
                    $"Operation {opName} at 0x{addr:X} cancelled while polling flash WIP bit.",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Hardware write/erase was already dispatched; inspect flash status before retrying.")));
            }

            if (sr.IsFailure || sr.Value!.Length == 0)
            {
                string reason = sr.IsFailure ? sr.Error!.Message : "Empty RDSR response.";
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_poll_failed",
                    $"Status polling failed during {opName} at 0x{addr:X}: {reason}",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Hardware state is ambiguous; probe device and read back range before retrying.")));
            }

            if ((sr.Value[0] & 0x01) == 0)
                return CommandResult<Unit>.Ok(Unit.Value);

            if (Stopwatch.GetElapsedTime(startedAt) >= budget)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_timeout",
                    $"Timed out waiting for flash WIP bit to clear during {opName} at 0x{addr:X} ({budget.TotalSeconds:0.#}s budget).",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Check flash power/clock and read back affected range before retrying.")));
            }

            try
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_cancelled",
                    $"Operation {opName} at 0x{addr:X} cancelled while waiting for flash ready.",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Hardware write/erase was already dispatched; inspect flash status before retrying.")));
            }
            delayMs = Math.Min(delayMs * 2, 10);
        }
    }

    private static byte To4ByteEraseOpcode(byte opcode) => opcode switch
    {
        0x20 => 0x21,
        0x52 => 0x5C,
        0xD8 => 0xDC,
        _ => opcode,
    };

    private static CommandResult<Unit> UnknownIfMutated(long? lastConfirmed, string op, long addr, long len, CommandError err) =>
        lastConfirmed is null
            ? CommandResult<Unit>.Fail(err)
            : CommandResult<Unit>.Fail(CommandError.UnknownOutcome(err.Code, err.Message,
                new RecoveryReport(op, addr, len, lastConfirmed, "Previous sectors/pages were mutated; inspect before retrying.")));

    private static byte[] BuildAddressCommand(byte opcode, long addr, bool fourByte) => fourByte
        ? [opcode, (byte)(addr >> 24), (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr]
        : [opcode, (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr];

    private static long InferSizeFromJedecCapacity(byte cap) =>
        cap is >= 0x10 and <= 0x22 ? 1L << cap : 4 * 1024 * 1024;
}
