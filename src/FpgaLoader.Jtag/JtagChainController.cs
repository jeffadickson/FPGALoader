using System.Buffers.Binary;
using System.Globalization;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Jtag;

/// <summary>One discovered TAP entry in TDO-to-TDI scan order.</summary>
public sealed record DiscoveredTap(int Index, uint? IdCode, bool IsBypass, string? Name = null);

/// <summary>Explicitly declared non-FPGA or neighbor TAP (<c>--misc-device &lt;idcode,irlen,name&gt;</c>).</summary>
public sealed record JtagChainDevice(uint IdCode, int IrWidth, string? Name = null);

/// <summary>
/// Discovers TAP chains and wraps selected-TAP IR/DR scans in neighbor BYPASS bits (FPL-005).
/// </summary>
public sealed class JtagChainSelection
{
    private const ulong IrMarker = 0x85B18CF947312ADEUL;
    private readonly JtagChainDevice[] devices;
    private readonly int selectedIndex;

    /// <summary>Selected zero-based TAP index counted from TDO.</summary>
    public int SelectedIndex => selectedIndex;

    /// <summary>Selected device declaration.</summary>
    public JtagChainDevice Target => devices[selectedIndex];

    /// <summary>Ordered TDO-first chain declarations.</summary>
    public IReadOnlyList<JtagChainDevice> Devices => devices;

    /// <summary>Sum of IR bit widths before the selected TAP.</summary>
    public int IrPrefixBits => devices.Take(selectedIndex).Sum(d => d.IrWidth);

    /// <summary>Sum of IR bit widths after the selected TAP.</summary>
    public int IrSuffixBits => devices.Skip(selectedIndex + 1).Sum(d => d.IrWidth);

    /// <summary>Aggregate IR width across all TAPs in the chain.</summary>
    public int TotalIrBits => devices.Sum(d => d.IrWidth);

    /// <summary>Creates a validated chain selection for 1..16 TAPs.</summary>
    public JtagChainSelection(JtagChainDevice[] tdoFirst, int selectedIndex)
    {
        if (tdoFirst.Length is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(tdoFirst), "Chain must declare 1 to 16 TAPs.");
        if (selectedIndex < 0 || selectedIndex >= tdoFirst.Length)
            throw new ArgumentOutOfRangeException(nameof(selectedIndex));
        foreach (var dev in tdoFirst)
        {
            if (dev.IrWidth is < 2 or > 64)
                throw new ArgumentException($"Invalid IR width {dev.IrWidth} for TAP 0x{dev.IdCode:X8}.", nameof(tdoFirst));
        }
        devices = (JtagChainDevice[])tdoFirst.Clone();
        this.selectedIndex = selectedIndex;
    }

    /// <summary>Parses a <c>--misc-device</c> specification (<c>idcode,irlen,name</c> or <c>idcode:irlen</c>).</summary>
    public static CommandResult<JtagChainDevice> ParseMiscDevice(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return CommandResult<JtagChainDevice>.Fail(CommandError.Validation("empty_misc_device", "Empty --misc-device specification."));

        string[] parts = spec.Contains(',') ? spec.Split(',', 3) : spec.Split(':', 3);
        if (parts.Length < 2)
        {
            return CommandResult<JtagChainDevice>.Fail(CommandError.Validation("invalid_misc_device",
                "Expected --misc-device as <idcode>,<irlen>[,<name>]."));
        }

        string idText = parts[0].Trim();
        if (idText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            idText = idText[2..];

        if (!uint.TryParse(idText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint idCode) ||
            !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int irLen) ||
            irLen is < 2 or > 64)
        {
            return CommandResult<JtagChainDevice>.Fail(CommandError.Validation("invalid_misc_device",
                $"Malformed --misc-device '{spec}'."));
        }

        string? name = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : null;
        return CommandResult<JtagChainDevice>.Ok(new JtagChainDevice(idCode, irLen, name));
    }

    /// <summary>Builds full-chain IR bytes with all neighbor TAPs placed in BYPASS (all 1s).</summary>
    public byte[] PackInstruction(ulong opcode)
    {
        int width = Target.IrWidth;
        if (width < 64 && (opcode >> width) != 0)
            throw new ArgumentOutOfRangeException(nameof(opcode), $"Opcode 0x{opcode:X} exceeds {width}-bit IR.");

        int total = TotalIrBits;
        byte[] bytes = new byte[(total + 7) / 8];
        Array.Fill(bytes, (byte)0xFF);
        int start = IrPrefixBits;
        for (int b = 0; b < width; b++)
        {
            int pos = start + b;
            if (((opcode >> b) & 1UL) != 0)
                bytes[pos >> 3] |= (byte)(1 << (pos & 7));
            else
                bytes[pos >> 3] &= (byte)~(1 << (pos & 7));
        }
        return bytes;
    }

    /// <summary>Total DR clocks when neighbor TAPs are in 1-bit BYPASS.</summary>
    public int PackDataBitCount(int selectedBitCount) => checked(selectedBitCount + devices.Length - 1);

    /// <summary>Packs selected DR bytes with 1 BYPASS zero-bit per neighbor TAP before and after.</summary>
    public byte[] PackData(int selectedBitCount, ReadOnlySpan<byte> selectedData)
    {
        if (selectedBitCount <= 0)
            return [];

        int totalBits = PackDataBitCount(selectedBitCount);
        byte[] packed = new byte[(totalBits + 7) >> 3];
        int srcBytes = Math.Min((selectedBitCount + 7) >> 3, selectedData.Length);
        if (srcBytes == 0)
            return packed;

        int shift = selectedIndex;
        int byteOffset = shift >> 3;
        int bitOffset = shift & 7;

        if (bitOffset == 0)
        {
            selectedData[..srcBytes].CopyTo(packed.AsSpan(byteOffset));
        }
        else
        {
            int rightShift = 8 - bitOffset;
            for (int i = 0; i < srcBytes; i++)
            {
                byte cur = selectedData[i];
                packed[byteOffset + i] |= (byte)(cur << bitOffset);
                if (byteOffset + i + 1 < packed.Length)
                    packed[byteOffset + i + 1] |= (byte)(cur >> rightShift);
            }
        }

        // Zero any trailing garbage bits past selectedBitCount in packed buffer
        int tailBit = shift + selectedBitCount;
        int tailByteIdx = tailBit >> 3;
        int remTailBits = tailBit & 7;
        if (tailByteIdx < packed.Length)
        {
            if (remTailBits > 0)
                packed[tailByteIdx] &= (byte)((1 << remTailBits) - 1);
            int clearStart = remTailBits > 0 ? tailByteIdx + 1 : tailByteIdx;
            if (clearStart < packed.Length)
                packed.AsSpan(clearStart).Clear();
        }
        return packed;
    }

    /// <summary>Extracts selected DR bits from a full-chain DR capture.</summary>
    public byte[] UnpackData(int selectedBitCount, ReadOnlySpan<byte> fullCapture)
    {
        if (selectedBitCount <= 0)
            return [];

        int dstBytes = (selectedBitCount + 7) >> 3;
        byte[] output = new byte[dstBytes];
        int shift = selectedIndex;
        int byteOffset = shift >> 3;
        int bitOffset = shift & 7;

        if (bitOffset == 0)
        {
            int copyLen = Math.Min(dstBytes, Math.Max(0, fullCapture.Length - byteOffset));
            if (copyLen > 0)
                fullCapture.Slice(byteOffset, copyLen).CopyTo(output);
        }
        else
        {
            int rightShift = 8 - bitOffset;
            for (int i = 0; i < dstBytes; i++)
            {
                int srcIdx = byteOffset + i;
                byte lo = srcIdx < fullCapture.Length ? (byte)(fullCapture[srcIdx] >> bitOffset) : (byte)0;
                byte hi = srcIdx + 1 < fullCapture.Length ? (byte)(fullCapture[srcIdx + 1] << rightShift) : (byte)0;
                output[i] = (byte)(lo | hi);
            }
        }

        int rem = selectedBitCount & 7;
        if (rem != 0 && dstBytes > 0)
            output[dstBytes - 1] &= (byte)((1 << rem) - 1);
        return output;
    }

    /// <summary>Verifies discovered reset IDCODEs, Capture-IR 01 boundaries, and aggregate IR length against hardware.</summary>
    public async ValueTask<CommandResult<Unit>> VerifyChainAsync(
        IBatchedJtagTransport transport,
        CancellationToken cancellationToken)
    {
        var discovered = await JtagChainController.DiscoverChainAsync(transport, cancellationToken).ConfigureAwait(false);
        if (discovered.IsFailure)
            return CommandResult<Unit>.Fail(discovered.Error!);

        var taps = discovered.Value!;
        if (taps.Count != devices.Length)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("chain_length_mismatch",
                $"Declared {devices.Length} TAP(s) in chain, but hardware returned {taps.Count}."));
        }

        for (int i = 0; i < devices.Length; i++)
        {
            bool mismatch = devices[i].IdCode == 0
                ? taps[i].IdCode is not (null or 0u)
                : taps[i].IdCode != devices[i].IdCode;
            if (mismatch)
            {
                return CommandResult<Unit>.Fail(CommandError.Validation("chain_idcode_mismatch",
                    $"TAP[{i}] expected IDCODE 0x{devices[i].IdCode:X8} but hardware returned 0x{taps[i].IdCode ?? 0:X8}."));
            }
        }

        // Probe IR layout with 64-bit marker + trailing 1s covering declared TotalIrBits.
        int probeBits = 64 + Math.Max(512, TotalIrBits);
        byte[] probeTx = new byte[(probeBits + 7) / 8];
        Array.Fill(probeTx, (byte)0xFF);
        BinaryPrimitives.WriteUInt64LittleEndian(probeTx.AsSpan(0, 8), IrMarker);

        var builder = new JtagBatchBuilder(transport.CurrentState);
        var handle = builder.ShiftIr(probeBits, probeTx, captureTdo: true);
        var res = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        if (res.IsFailure)
            return CommandResult<Unit>.Fail(res.Error!);

        var sample = handle.Slice(res.Value!);
        int offset = 0;
        for (int i = 0; i < devices.Length; i++)
        {
            bool b0 = GetBit(sample, offset);
            bool b1 = GetBit(sample, offset + 1);
            if (!b0 || b1)
            {
                return CommandResult<Unit>.Fail(CommandError.Validation("chain_capture_ir_mismatch",
                    $"TAP[{i}] Capture-IR boundary signature at bit {offset} was not 01."));
            }
            offset += devices[i].IrWidth;
        }

        ulong echoed = 0;
        for (int b = 0; b < 64; b++)
        {
            if (GetBit(sample, offset + b))
                echoed |= 1UL << b;
        }
        if (echoed != IrMarker)
        {
            return CommandResult<Unit>.Fail(CommandError.Validation("chain_ir_width_mismatch",
                $"Aggregate declared IR width {offset} did not match hardware IR shift marker."));
        }

        return CommandResult<Unit>.Ok(Unit.Value);
    }

    private static bool GetBit(ReadOnlySpan<byte> bytes, int bit) =>
        (bit >> 3) < bytes.Length && ((bytes[bit >> 3] >> (bit & 7)) & 1) != 0;
}

/// <summary>High-level JTAG chain discovery and selected-TAP scan helpers.</summary>
public static class JtagChainController
{
    /// <summary>Resets the JTAG chain and discovers up to <paramref name="maxTaps"/> IDCODE/BYPASS TAPs in TDO-first order.</summary>
    public static async ValueTask<CommandResult<IReadOnlyList<DiscoveredTap>>> DiscoverChainAsync(
        IBatchedJtagTransport transport,
        CancellationToken cancellationToken,
        int maxTaps = 16)
    {
        var reset = await transport.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
        if (reset.IsFailure)
            return CommandResult<IReadOnlyList<DiscoveredTap>>.Fail(reset.Error!);

        int probeBits = maxTaps * 32;
        byte[] allOnes = new byte[(probeBits + 7) / 8];
        Array.Fill(allOnes, (byte)0xFF);

        var builder = new JtagBatchBuilder(transport.CurrentState);
        var handle = builder.ShiftDr(probeBits, allOnes, captureTdo: true);
        var result = await transport.ExecuteBatchAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
            return CommandResult<IReadOnlyList<DiscoveredTap>>.Fail(result.Error!);

        var raw = handle.Slice(result.Value!);
        var taps = new List<DiscoveredTap>();
        int bit = 0;
        while (bit < probeBits && taps.Count < maxTaps)
        {
            bool lsb = GetBit(raw, bit);
            if (!lsb)
            {
                // 1-bit BYPASS register (bit 0 == 0)
                taps.Add(new DiscoveredTap(taps.Count, null, IsBypass: true));
                bit += 1;
                continue;
            }

            if (bit + 32 > probeBits)
                break;

            uint id = ReadU32(raw, bit);
            if (id == 0xFFFF_FFFFu)
                break; // Reached TDI pull-up trailer
            taps.Add(new DiscoveredTap(taps.Count, id, IsBypass: false));
            bit += 32;
        }

        // If all discovered slots look like BYPASS (bit==0) without ever shifting the all-ones TDI trailer through,
        // the TDO line is stuck low / disconnected rather than a genuine maxTaps BYPASS chain.
        if (taps.Count == maxTaps && taps.All(t => t.IsBypass))
        {
            bool sawOneTrailer = false;
            for (int b = bit; b < probeBits; b++)
            {
                if (GetBit(raw, b)) { sawOneTrailer = true; break; }
            }
            if (!sawOneTrailer)
                taps.Clear();
        }

        return CommandResult<IReadOnlyList<DiscoveredTap>>.Ok(taps);
    }

    private static bool GetBit(ReadOnlySpan<byte> bytes, int bit) =>
        (bit >> 3) < bytes.Length && ((bytes[bit >> 3] >> (bit & 7)) & 1) != 0;

    private static uint ReadU32(ReadOnlySpan<byte> bytes, int startBit)
    {
        uint val = 0;
        for (int b = 0; b < 32; b++)
        {
            if (GetBit(bytes, startBit + b))
                val |= 1u << b;
        }
        return val;
    }
}
