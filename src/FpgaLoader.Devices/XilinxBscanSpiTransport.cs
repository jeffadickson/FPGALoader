using System.Buffers.Binary;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Devices;

/// <summary>
/// Clean-room Xilinx BSCANE2 <c>USER1</c> (<c>0x02</c>) <c>spiOverJtag</c> tunnel transport.
/// Frames a single chip-select window with the 16-bit big-endian preamble <c>0x59A6</c>,
/// 16-bit SPI bit count, TX payload, and RX clock bytes, bit-reversed for JTAG LSB-first shifting.
/// </summary>
public sealed class XilinxBscanSpiTransport : ISpiTransport
{
    private const byte IrUser1 = 0x02;
    private const ushort Preamble = 0x59A6;
    private const int HeaderBytes = 4;
    private readonly IBatchedJtagTransport jtag;
    private readonly JtagChainSelection? chain;
    private readonly int irWidth;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities => jtag.Capabilities with
    {
        TransportKind = "xilinx-bscan-spi",
        SupportsJtag = false,
        SupportsDirectSpi = false,
        Qualification = QualificationLevel.ModelVerified,
    };

    /// <summary>Creates a Xilinx BSCANE2 <c>spiOverJtag</c> transport over an active JTAG session.</summary>
    /// <param name="jtag">Underlying batched JTAG transport owned by the caller.</param>
    /// <param name="chain">Optional multi-TAP chain selection.</param>
    /// <param name="irWidth">Instruction register width of the target Xilinx TAP (default 6).</param>
    public XilinxBscanSpiTransport(IBatchedJtagTransport jtag, JtagChainSelection? chain = null, int irWidth = 6)
    {
        this.jtag = jtag ?? throw new ArgumentNullException(nameof(jtag));
        this.chain = chain;
        this.irWidth = irWidth > 0 ? irWidth : 6;
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken) =>
        jtag.SetClockHzAsync(requestedHz, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<CommandResult<byte[]>> TransferAsync(
        ReadOnlyMemory<byte> tx,
        int rxLen,
        SpiTransferMode mode = SpiTransferMode.Single,
        CancellationToken cancellationToken = default)
    {
        if (mode != SpiTransferMode.Single || tx.IsEmpty || rxLen < 0 || (long)tx.Length + rxLen > 1024 * 1024)
        {
            return CommandResult<byte[]>.Fail(CommandError.Validation("xilinx_bscan_spi_frame",
                "Expected a single-lane SPI frame of 1 to 1048576 bytes including read clocks."));
        }
        cancellationToken.ThrowIfCancellationRequested();

        int spiBytes = tx.Length + rxLen;
        int spiBits = spiBytes * 8;
        if (spiBits > ushort.MaxValue)
        {
            return CommandResult<byte[]>.Fail(CommandError.Validation("xilinx_bscan_spi_frame_too_large",
                $"Xilinx spiOverJtag 16-bit bit-length header supports up to {ushort.MaxValue / 8} bytes per CS window."));
        }

        byte[] wire = new byte[HeaderBytes + spiBytes];
        BinaryPrimitives.WriteUInt16BigEndian(wire.AsSpan(0, 2), Preamble);
        BinaryPrimitives.WriteUInt16BigEndian(wire.AsSpan(2, 2), (ushort)spiBits);
        tx.Span.CopyTo(wire.AsSpan(HeaderBytes));
        BitstreamSimd.ReverseBitsInPlace(wire);

        var batch = new JtagBatchBuilder(jtag.CurrentState);
        DeviceJtagHelpers.AppendIr(batch, chain, irWidth, IrUser1);
        var drHandle = DeviceJtagHelpers.AppendDr(batch, chain, wire.Length * 8, wire, captureTdo: rxLen > 0);
        var result = await jtag.ExecuteBatchAsync(batch.Build(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
            return CommandResult<byte[]>.Fail(result.Error!);
        if (rxLen == 0)
            return CommandResult<byte[]>.Ok([]);

        byte[] captured = chain is null
            ? drHandle.Slice(result.Value!).ToArray()
            : chain.UnpackData(wire.Length * 8, drHandle.Slice(result.Value!));
        if (captured.Length < HeaderBytes + tx.Length + rxLen)
        {
            return CommandResult<byte[]>.Fail(CommandError.Execution("xilinx_bscan_spi_short_read",
                $"Xilinx spiOverJtag returned {captured.Length} bytes; expected at least {HeaderBytes + spiBytes}."));
        }

        byte[] rx = new byte[rxLen];
        BitstreamSimd.ReverseBits(captured.AsSpan(HeaderBytes + tx.Length, rxLen), rx);
        return CommandResult<byte[]>.Ok(rx);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
