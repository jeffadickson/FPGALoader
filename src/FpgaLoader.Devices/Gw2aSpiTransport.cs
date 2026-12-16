using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Devices;

/// <summary>
/// Experimental single-TAP GW2A forwarding after PROGRAM_SPI. The caller owns the
/// JTAG session, selects IR 0x16 and independently confirms MODE[2:0] = 011.
/// </summary>
public sealed class Gw2aSpiTransport(IBatchedJtagTransport jtag) : ISpiTransport
{
    /// <inheritdoc />
    public AdapterCapabilities Capabilities => jtag.Capabilities with
    {
        TransportKind = "gw2a-011", SupportsJtag = false, SupportsDirectSpi = false,
        Qualification = QualificationLevel.Experimental
    };

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken) =>
        jtag.SetClockHzAsync(requestedHz, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<CommandResult<byte[]>> TransferAsync(ReadOnlyMemory<byte> tx, int rxLen,
        SpiTransferMode mode = SpiTransferMode.Single, CancellationToken cancellationToken = default)
    {
        // Limit a single chip-select window. Never split a command into independent scans.
        if (mode != SpiTransferMode.Single || tx.IsEmpty || rxLen < 0 || (long)tx.Length + rxLen > 1024 * 1024)
            return CommandResult<byte[]>.Fail(CommandError.Validation("gw2a_spi_frame", "Expected a single-lane command of 1 to 1048576 bytes including read clocks."));
        cancellationToken.ThrowIfCancellationRequested();
        byte[] wire = new byte[tx.Length + rxLen];
        BitstreamSimd.ReverseBits(tx.Span, wire);
        // TN653-1.06E Fig. 2-22: enter Pause-DR through Exit1, resume through
        // Exit2, then clock the MSB-first command and response under one CS.
        var batch = new JtagBatchBuilder(jtag.CurrentState);
        batch.MoveTo(TapState.RunTestIdle).MoveTo(TapState.PauseDr);
        var read = batch.ShiftDr(wire.Length * 8, wire, captureTdo: rxLen > 0);
        var result = await jtag.ExecuteBatchAsync(batch.Build(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure) return CommandResult<byte[]>.Fail(result.Error!);
        if (rxLen == 0) return CommandResult<byte[]>.Ok([]);
        if (result.Value!.TdoBuffer.Length != wire.Length)
            return CommandResult<byte[]>.Fail(CommandError.Execution("gw2a_spi_short_read", "Unexpected scan response length."));
        byte[] rx = new byte[rxLen];
        BitstreamSimd.ReverseBits(read.Slice(result.Value)[tx.Length..], rx);
        return CommandResult<byte[]>.Ok(rx);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
