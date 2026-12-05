using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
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
        spi.TransferAsync(new byte[] { CmdReadJedecId }, 3, SpiTransferMode.Single, cancellationToken)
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
                byte sr = (await spi.TransferAsync(new byte[] { CmdReadStatus1 }, 1, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false))
                    .Map(rx => rx.Length >= 1 ? rx[0] : (byte)0)
                    .Recover((byte)0);

                // Try JESD216 SFDP (0x5A + 3-byte addr 0x000000 + 1 dummy byte)
                SfdpParameters? sfdp = (await spi.TransferAsync(new byte[] { CmdReadSfdp, 0x00, 0x00, 0x00, 0x00 }, 256, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false))
                    .Bind(buf => SfdpParser.Parse(buf))
                    .Map(p => (SfdpParameters?)p)
                    .Recover((SfdpParameters?)null);

                long sizeBytes = quirk?.OverrideSizeBytes
                    ?? sfdp?.SizeBytes
                    ?? InferSizeFromJedecCapacity(cap);

                int pageSize = quirk?.PageSizeBytes ?? sfdp?.PageSizeBytes ?? 256;
                int sectorSize = quirk?.SectorSizeBytes ?? (sfdp?.EraseTypes.FirstOrDefault()?.SizeBytes ?? 4096);
                byte sectorOpcode = sfdp?.EraseTypes.FirstOrDefault(e => e.SizeBytes == sectorSize)?.Opcode ?? (byte)0x20;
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
            });

    /// <summary>Computes minimal sector erase and page program plan, validating bounds before any write.</summary>
    public static CommandResult<SpiFlashWritePlan> PlanWrite(
        SpiFlashGeometry geometry,
        long offset,
        long payloadBytes,
        bool bulkErase)
    {
        Result<SpiFlashWritePlan, CommandError> res = new Result<SpiFlashGeometry, CommandError>(geometry)
            .Ensure(_ => offset >= 0 && payloadBytes > 0,
                CommandError.Validation("invalid_flash_range", "Flash offset must be >= 0 and length > 0."))
            .Ensure(g => offset + payloadBytes <= g.SizeBytes,
                g => CommandError.Validation("flash_range_overflow",
                    $"Range [0x{offset:X}, 0x{offset + payloadBytes:X}) exceeds flash size {g.SizeBytes} bytes."))
            .Ensure(g => !(g.SizeBytes > 16 * 1024 * 1024 && !g.Supports4ByteAddressing),
                g => CommandError.Validation("flash_4byte_unsupported",
                    $"Flash exceeds 16 MiB ({g.SizeBytes} bytes) but does not declare 4-byte addressing."))
            .Map(g =>
            {
                var erases = new List<(long Address, int SizeBytes, byte Opcode)>();
                if (!bulkErase)
                {
                    long sectorSize = g.SectorSizeBytes;
                    long firstSector = (offset / sectorSize) * sectorSize;
                    long end = offset + payloadBytes;
                    for (long addr = firstSector; addr < end; addr += sectorSize)
                        erases.Add((addr, (int)sectorSize, g.SectorEraseOpcode));
                }

                int pages = (int)((payloadBytes + g.PageSizeBytes - 1) / g.PageSizeBytes);
                return new SpiFlashWritePlan(offset, payloadBytes, bulkErase, erases, pages);
            });

        return CommandResult<SpiFlashWritePlan>.FromRailwayResult(res);
    }

    /// <summary>Reads <paramref name="length"/> bytes from flash starting at <paramref name="offset"/>.</summary>
    public async ValueTask<CommandResult<byte[]>> ReadAsync(
        SpiFlashGeometry geometry,
        long offset,
        int length,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (offset < 0 || length <= 0 || offset + length > geometry.SizeBytes)
            return CommandResult<byte[]>.Fail(CommandError.Validation("invalid_flash_read_range", "Read range exceeds flash bounds."));

        bool use4B = offset + length > 16 * 1024 * 1024;
        if (use4B)
        {
            var enter4B = await spi.TransferAsync(new byte[] { CmdEnter4B }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (enter4B.IsFailure) return CommandResult<byte[]>.Fail(enter4B.Error!);
        }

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
            rx.Value!.AsSpan(0, chunk).CopyTo(output.AsSpan(done));
            done += chunk;
            progress?.Report(new ProgrammingProgress(OperationPhase.Dumping, done, length, $"Reading flash {done}/{length} bytes"));
        }

        return CommandResult<byte[]>.Ok(output);
    }

    /// <summary>Erases the planned flash sectors or full chip.</summary>
    public async ValueTask<CommandResult<Unit>> EraseAsync(
        SpiFlashGeometry geometry,
        SpiFlashWritePlan plan,
        bool unprotectFirst,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (unprotectFirst)
        {
            var unprot = await SetProtectionAsync(geometry, protect: false, cancellationToken).ConfigureAwait(false);
            if (unprot.IsFailure) return unprot;
        }

        if (plan.BulkErase)
        {
            var wren = await spi.TransferAsync(new byte[] { CmdWriteEnable }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (wren.IsFailure) return CommandResult<Unit>.Fail(wren.Error!);
            var bulk = await spi.TransferAsync(new byte[] { CmdBulkErase }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (bulk.IsFailure)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_bulk_erase_ambiguous",
                    $"Bulk erase failed after command dispatch: {bulk.Error!.Message}",
                    new RecoveryReport("flash.erase", 0, geometry.SizeBytes, null,
                        "Inspect flash contents via dump/detect before retrying bulk erase.")));
            }
            var wait = await WaitReadyAsync("flash.erase", 0, geometry.SizeBytes, null, cancellationToken).ConfigureAwait(false);
            if (wait.IsFailure) return wait;
            progress?.Report(new ProgrammingProgress(OperationPhase.Erasing, 1, 1, "Bulk erase complete"));
            return CommandResult<Unit>.Ok(Unit.Value);
        }

        bool use4B = plan.Offset + plan.PayloadBytes > 16 * 1024 * 1024;
        long? lastConfirmed = null;
        for (int i = 0; i < plan.EraseOperations.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (addr, size, opcode) = plan.EraseOperations[i];
            var wren = await spi.TransferAsync(new byte[] { CmdWriteEnable }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (wren.IsFailure)
                return UnknownIfMutated(lastConfirmed, "flash.erase", plan.Offset, plan.PayloadBytes, wren.Error!);

            byte[] cmd = BuildAddressCommand(opcode, addr, use4B);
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
            lastConfirmed = addr + size;
            progress?.Report(new ProgrammingProgress(OperationPhase.Erasing, i + 1, plan.EraseOperations.Count,
                $"Erased sector {i + 1}/{plan.EraseOperations.Count}"));
        }

        return CommandResult<Unit>.Ok(Unit.Value);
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
        CancellationToken cancellationToken)
    {
        bool use4B = offset + payload.Length > 16 * 1024 * 1024;
        return PlanWrite(geometry, offset, payload.Length, bulkErase)
            .BindValueTaskAsync(plan => EraseAsync(geometry, plan, unprotectFirst, progress, cancellationToken))
            .BindAsync(_ => use4B
                ? spi.TransferAsync(new byte[] { CmdEnter4B }, 0, SpiTransferMode.Single, cancellationToken).MapAsync(_ => Unit.Value)
                : ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value)))
            .BindAsync(_ => ProgramPagesAsync(geometry, offset, payload, use4B, progress, cancellationToken))
            .BindAsync(_ => verify
                ? VerifyFlashAsync(geometry, offset, payload, progress, cancellationToken)
                : ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value)));
    }

    private async ValueTask<CommandResult<Unit>> ProgramPagesAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        bool use4B,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken)
    {
        int pos = 0;
        long? lastConfirmed = null;
        while (pos < payload.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long currentAddr = offset + pos;
            int pageRemain = geometry.PageSizeBytes - (int)(currentAddr % geometry.PageSizeBytes);
            int chunk = Math.Min(pageRemain, payload.Length - pos);

            var wren = await spi.TransferAsync(new byte[] { CmdWriteEnable }, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (wren.IsFailure)
                return UnknownIfMutated(lastConfirmed, "flash.write", currentAddr, chunk, wren.Error!);

            byte[] header = BuildAddressCommand(use4B ? CmdPageProgram4B : CmdPageProgram3B, currentAddr, use4B);
            byte[] packet = new byte[header.Length + chunk];
            header.CopyTo(packet, 0);
            payload.Span.Slice(pos, chunk).CopyTo(packet.AsSpan(header.Length));

            var prog = await spi.TransferAsync(packet, 0, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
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

    private ValueTask<CommandResult<Unit>> VerifyFlashAsync(
        SpiFlashGeometry geometry,
        long offset,
        ReadOnlyMemory<byte> payload,
        IProgress<ProgrammingProgress>? progress,
        CancellationToken cancellationToken) =>
        ReadAsync(geometry, offset, payload.Length, progress, cancellationToken)
            .BindAsync(actual =>
            {
                ReadOnlySpan<byte> expected = payload.Span;
                for (int i = 0; i < expected.Length; i++)
                {
                    if (expected[i] != actual[i])
                    {
                        return ValueTask.FromResult(CommandResult<Unit>.Fail(CommandError.Execution("flash_verify_mismatch",
                            $"Verification mismatch at offset 0x{offset + i:X} (expected 0x{expected[i]:X2}, read 0x{actual[i]:X2}).")));
                    }
                }
                progress?.Report(new ProgrammingProgress(OperationPhase.Verifying, payload.Length, payload.Length, "Flash verification passed"));
                return ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
            });

    /// <summary>Sets or clears block protection (including SST26 global block unlock).</summary>
    public ValueTask<CommandResult<Unit>> SetProtectionAsync(
        SpiFlashGeometry geometry,
        bool protect,
        CancellationToken cancellationToken)
    {
        byte targetSr = protect ? (byte)0x1C : (byte)0x00;
        return spi.TransferAsync(new byte[] { CmdWriteEnable }, 0, SpiTransferMode.Single, cancellationToken)
            .BindAsync(_ => !protect && geometry.RequiresGlobalBlockUnlock
                ? spi.TransferAsync(new byte[] { CmdGlobalBlockUnlock }, 0, SpiTransferMode.Single, cancellationToken)
                : ValueTask.FromResult(CommandResult<byte[]>.Ok([])))
            .BindAsync(_ => spi.TransferAsync(new byte[] { CmdWriteEnable }, 0, SpiTransferMode.Single, cancellationToken))
            .BindAsync(_ => spi.TransferAsync(new byte[] { CmdWriteStatus1, targetSr }, 0, SpiTransferMode.Single, cancellationToken))
            .BindAsync(_ => WaitReadyAsync("flash.protect", 0, 0, null, cancellationToken));
    }

    private async ValueTask<CommandResult<Unit>> WaitReadyAsync(
        string opName,
        long addr,
        long len,
        long? lastConfirmed,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 5000; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sr = await spi.TransferAsync(new byte[] { CmdReadStatus1 }, 1, SpiTransferMode.Single, cancellationToken).ConfigureAwait(false);
            if (sr.IsFailure)
            {
                return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_poll_failed",
                    $"Status polling failed during {opName} at 0x{addr:X}: {sr.Error!.Message}",
                    new RecoveryReport(opName, addr, len, lastConfirmed,
                        "Hardware state is ambiguous; probe device and read back range before retrying.")));
            }
            if ((sr.Value![0] & 0x01) == 0)
                return CommandResult<Unit>.Ok(Unit.Value);
        }

        return CommandResult<Unit>.Fail(CommandError.UnknownOutcome("flash_wip_timeout",
            $"Timed out waiting for flash WIP bit to clear during {opName} at 0x{addr:X}.",
            new RecoveryReport(opName, addr, len, lastConfirmed,
                "Check flash power/clock and read back affected range before retrying.")));
    }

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
