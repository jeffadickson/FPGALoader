using System.Buffers.Binary;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;

namespace FpgaLoader.Transports.Simulated;

/// <summary>
/// Behavioral in-memory SPI NOR flash supporting JEDEC 0x9F, valid JESD216 SFDP table, sector/bulk erase,
/// page program, status/BP protection, SST26 global block unlock, and fault injection (FPL-007, FPL-008).
/// </summary>
public sealed class SimulatedSpiFlash : ISpiTransport
{
    private readonly byte[] memory;
    private readonly byte[] sfdpTable;
    private readonly byte mfgId;
    private readonly byte memType;
    private readonly byte capCode;
    private readonly bool sst26Mode;
    private byte statusReg;
    private bool writeEnabled;
    private bool globalLocked;
    private bool fourByteMode;

    /// <summary>Optional fault injection: fails the Nth page-program or erase transfer to exercise <c>OutcomeUnknown</c>.</summary>
    public int? InjectFaultOnWriteTransferNumber { get; set; }

    private int writeTransferCounter;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "simulated-spi-flash", "simulated", false, true, false, true, 1_000, 50_000_000, QualificationLevel.Simulated);

    /// <summary>Read-only view of flash memory contents for test assertions.</summary>
    public ReadOnlySpan<byte> MemoryContents => memory;

    /// <summary>Creates a simulated SPI NOR flash (default 4 MiB Winbond W25Q32 with valid SFDP).</summary>
    public SimulatedSpiFlash(
        int sizeBytes = 4 * 1024 * 1024,
        byte mfgId = 0xEF,
        byte memType = 0x40,
        byte capCode = 0x16,
        bool sst26Mode = false,
        byte initialStatus = 0x00)
    {
        memory = new byte[sizeBytes];
        Array.Fill(memory, (byte)0xFF);
        this.mfgId = mfgId;
        this.memType = memType;
        this.capCode = capCode;
        this.sst26Mode = sst26Mode;
        globalLocked = sst26Mode;
        statusReg = initialStatus;
        sfdpTable = BuildSfdpTable(sizeBytes);
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<byte[]>> TransferAsync(
        ReadOnlyMemory<byte> tx, int rxLen, SpiTransferMode mode = SpiTransferMode.Single, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var span = tx.Span;
        if (span.IsEmpty)
            return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[rxLen]));

        byte cmd = span[0];
        switch (cmd)
        {
            case 0x9F: // JEDEC ID
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[] { mfgId, memType, capCode }[..Math.Min(3, rxLen)]));

            case 0x5A: // SFDP Read (cmd + 3B addr + 1 dummy)
                int sfdpOff = span.Length >= 4 ? (span[1] << 16) | (span[2] << 8) | span[3] : 0;
                byte[] sfdpOut = new byte[rxLen];
                for (int i = 0; i < rxLen; i++)
                    sfdpOut[i] = sfdpOff + i < sfdpTable.Length ? sfdpTable[sfdpOff + i] : (byte)0xFF;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(sfdpOut));

            case 0x05: // RDSR
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[] { statusReg }));

            case 0x06: // WREN
                writeEnabled = true;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0x04: // WRDI
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0x98: // Global Block Unlock (SST26)
                if (writeEnabled) globalLocked = false;
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0xB7: // Enter 4B
                fourByteMode = true;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0xE9: // Exit 4B
                fourByteMode = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0x01 when span.Length >= 2: // WRSR
                if (writeEnabled) statusReg = (byte)(span[1] & 0xFC);
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0x03 or 0x13: // READ 3B/4B
                long rAddr = ReadAddress(span, cmd == 0x13 || fourByteMode);
                byte[] readOut = new byte[rxLen];
                for (int i = 0; i < rxLen; i++)
                    readOut[i] = rAddr + i < memory.Length ? memory[rAddr + i] : (byte)0xFF;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(readOut));

            case 0x20 or 0x21 or 0x52 or 0x5C or 0xD8 or 0xDC: // Sector/Block Erase (3B & 4B)
                if (ShouldInjectFault())
                    return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("sim_usb_timeout", "Injected USB timeout during flash erase.")));
                if (writeEnabled && (statusReg & 0x1C) == 0 && !globalLocked)
                {
                    bool erase4B = cmd is 0x21 or 0x5C or 0xDC || fourByteMode;
                    long eAddr = ReadAddress(span, erase4B);
                    int eSize = cmd is 0x20 or 0x21 ? 4096 : cmd is 0x52 or 0x5C ? 32768 : 65536;
                    long baseAddr = (eAddr / eSize) * eSize;
                    for (long a = baseAddr; a < Math.Min(memory.Length, baseAddr + eSize); a++)
                        memory[a] = 0xFF;
                }
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0xC7: // Bulk erase
                if (ShouldInjectFault())
                    return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("sim_usb_timeout", "Injected USB timeout during bulk erase.")));
                if (writeEnabled && (statusReg & 0x1C) == 0 && !globalLocked)
                    Array.Fill(memory, (byte)0xFF);
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            case 0x02 or 0x12: // Page Program 3B/4B
                if (ShouldInjectFault())
                    return ValueTask.FromResult(CommandResult<byte[]>.Fail(CommandError.Execution("sim_usb_timeout", "Injected USB timeout during page program.")));
                bool is4B = cmd == 0x12 || fourByteMode;
                int addrLen = is4B ? 4 : 3;
                long pAddr = ReadAddress(span, is4B);
                if (writeEnabled && (statusReg & 0x1C) == 0 && !globalLocked)
                {
                    int dataStart = 1 + addrLen;
                    for (int i = 0; i < span.Length - dataStart; i++)
                    {
                        if (pAddr + i < memory.Length)
                            memory[pAddr + i] &= span[dataStart + i];
                    }
                }
                writeEnabled = false;
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(Array.Empty<byte>()));

            default:
                return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[rxLen]));
        }
    }

    private bool ShouldInjectFault()
    {
        writeTransferCounter++;
        return InjectFaultOnWriteTransferNumber.HasValue && writeTransferCounter == InjectFaultOnWriteTransferNumber.Value;
    }

    private static long ReadAddress(ReadOnlySpan<byte> span, bool is4B) => is4B
        ? ((long)span[1] << 24) | ((long)span[2] << 16) | ((long)span[3] << 8) | span[4]
        : ((long)span[1] << 16) | ((long)span[2] << 8) | span[3];

    private static byte[] BuildSfdpTable(int sizeBytes)
    {
        byte[] table = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(0, 4), SfdpParser.Signature);
        table[4] = 0x06; // Minor rev 1.6
        table[5] = 0x01; // Major rev 1
        table[6] = 0x00; // 1 parameter header (nph = 0)
        table[7] = 0xFF;

        // Parameter header 0: JEDEC BFPT (ID=0xFF00), len=16 dwords, ptr=0x20
        table[8] = 0x00;
        table[9] = 0x06;
        table[10] = 0x01;
        table[11] = 16;
        table[12] = 0x20;
        table[13] = 0x00;
        table[14] = 0x00;
        table[15] = 0xFF;

        int bfpt = 0x20;
        uint addrMode = sizeBytes > 16 * 1024 * 1024 ? 1u : 0u;
        uint dw1 = 0x0000_20E5u | (addrMode << 17); // 4KB uniform erase opcode 0x20
        uint dw2 = (uint)((long)sizeBytes * 8 - 1);
        uint dw8 = (0x20u << 8) | 12u; // Erase type 1: 4KB (2^12), opcode 0x20
        uint dw9 = (0xD8u << 8) | 16u; // Erase type 3: 64KB (2^16), opcode 0xD8
        uint dw11 = 8u << 4;           // Page size = 2^8 = 256 bytes

        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(bfpt + 0, 4), dw1);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(bfpt + 4, 4), dw2);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(bfpt + 28, 4), dw8);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(bfpt + 32, 4), dw9);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(bfpt + 40, 4), dw11);
        return table;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Describes one simulated TAP inside a multi-device IEEE 1149.1 behavioral chain.</summary>
public sealed class SimulatedTapDevice
{
    /// <summary>Device 32-bit IDCODE (or null for pure BYPASS TAP).</summary>
    public uint? IdCode { get; }
    /// <summary>Instruction register width in bits.</summary>
    public int IrWidth { get; }
    /// <summary>Current instruction register opcode.</summary>
    public ulong Instruction { get; set; }
    /// <summary>True when IDCODE register was loaded by Test-Logic-Reset (IEEE 1149.1).</summary>
    public bool IdCodeActive { get; set; }
    /// <summary>Simulated status register value (e.g., Gowin 0x00006020 or Xilinx DONE bit).</summary>
    public uint StatusRegister { get; set; }
    /// <summary>Independent fixture value for Gowin USERCODE readback.</summary>
    public uint UserCode { get; set; }
    /// <summary>Simulate a target that ignores erase while the old design continues running.</summary>
    public bool IgnoreSramErase { get; set; }
    /// <summary>Optional fault injection for the status after a Gowin payload scan.</summary>
    public uint? StatusAfterSramShift { get; set; }
    /// <summary>Simulated Device DNA (64-bit for test simplicity).</summary>
    public ulong DeviceDna { get; set; } = 0x0123_4567_89AB_CDEFUL;
    /// <summary>True after valid SRAM programming completes.</summary>
    public bool SramConfigured { get; set; }
    /// <summary>Last SRAM bitstream bytes written to this TAP.</summary>
    public byte[] LastSramPayload { get; set; } = [];
    /// <summary>Optional attached SPI flash accessed via USER1/passthrough.</summary>
    public SimulatedSpiFlash? AttachedFlash { get; }

    /// <summary>Creates a simulated TAP device.</summary>
    public SimulatedTapDevice(uint? idCode, int irWidth, uint initialStatus = 0x0000_6020, SimulatedSpiFlash? flash = null)
    {
        IdCode = idCode;
        IrWidth = irWidth;
        StatusRegister = initialStatus;
        AttachedFlash = flash;
        Reset();
    }

    /// <summary>Resets IR to IDCODE (if present) or BYPASS per IEEE 1149.1.</summary>
    public void Reset()
    {
        IdCodeActive = IdCode.HasValue;
        Instruction = IdCode.HasValue ? (IrWidth == 6 ? 0x09UL : 0x11UL) & ((1UL << IrWidth) - 1) : ((1UL << IrWidth) - 1);
    }
}

/// <summary>
/// Stateful behavioral IEEE 1149.1 multi-TAP JTAG transport supporting Gowin, Xilinx Series-7,
/// multi-TAP BYPASS routing, and simulated faults (FPL-005, FPL-008).
/// </summary>
public sealed class SimulatedJtagTransport : IBatchedJtagTransport
{
    private readonly List<SimulatedTapDevice> taps;
    private readonly List<byte> shiftIrCapture = [];
    private readonly List<byte> shiftDrCapture = [];

    /// <summary>Taps in TDO-to-TDI scan order.</summary>
    public IReadOnlyList<SimulatedTapDevice> Taps => taps;

    /// <summary>Configured clock frequency in Hz.</summary>
    public uint ClockHz { get; private set; } = 10_000_000;

    /// <summary>If set, fails on the Nth ExecuteBatchAsync call.</summary>
    public int? FailOnBatchNumber { get; set; }
    private int batchCount;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; } = new(
        "simulated-jtag", "simulated", true, true, false, true, 1_000, 50_000_000, QualificationLevel.Simulated);

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    /// <summary>Creates a single-TAP simulated Gowin GW2A-18C Dock by default.</summary>
    public static SimulatedJtagTransport CreateGowinDock(SimulatedSpiFlash? flash = null) =>
        new([new SimulatedTapDevice(0x0000081Bu, 8, 0x00006020u, flash ?? new SimulatedSpiFlash())]);

    /// <summary>Creates a single-TAP simulated Xilinx Artix-7 XC7A35T.</summary>
    public static SimulatedJtagTransport CreateArtix7(SimulatedSpiFlash? flash = null) =>
        new([new SimulatedTapDevice(0x0362D093u, 6, 0x00004000u, flash ?? new SimulatedSpiFlash())]);

    /// <summary>Creates a multi-TAP chain in TDO-first order.</summary>
    public SimulatedJtagTransport(IEnumerable<SimulatedTapDevice> taps)
    {
        this.taps = taps.ToList();
        if (this.taps.Count == 0)
            throw new ArgumentException("Simulated chain requires at least one TAP.", nameof(taps));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ClockHz = Math.Clamp(requestedHz, 1_000, 50_000_000);
        return ValueTask.FromResult(CommandResult<uint>.Ok(ClockHz));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var tap in taps) tap.Reset();
        CurrentState = TapState.RunTestIdle;
        return ValueTask.FromResult(CommandResult<Unit>.Ok(Unit.Value));
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        batchCount++;
        if (FailOnBatchNumber.HasValue && batchCount == FailOnBatchNumber.Value)
            return ValueTask.FromResult(CommandResult<JtagBatchResult>.Fail(CommandError.Execution("simulated_transport_fault", "Injected JTAG batch failure.")));

        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];
        var buf = batch.TdiAndTmsBuffer.Span;

        foreach (var op in batch.Ops)
        {
            switch (op.Kind)
            {
                case JtagOpKind.StateMove:
                    for (int b = 0; b < op.BitCount; b++)
                    {
                        bool tms = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                        StepState(tms);
                    }
                    break;

                case JtagOpKind.IdleClocks:
                    // Stays in RunTestIdle
                    break;

                case JtagOpKind.ShiftBits when op.BitCount > 0:
                    bool isIr = CurrentState == TapState.ShiftIr;
                    if (!isIr && CurrentState != TapState.ShiftDr)
                        CurrentState = op.TargetState;

                    isIr = CurrentState == TapState.ShiftIr;
                    if (isIr)
                        ExecuteIrShift(op, buf, tdoOut);
                    else
                        ExecuteDrShift(op, buf, tdoOut);

                    if (op.ExitShiftOnLastBit)
                        StepState(true);
                    break;
            }
        }

        return ValueTask.FromResult(CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdoOut)));
    }

    private void StepState(bool tms)
    {
        CurrentState = TapFsm.NextState(CurrentState, tms);
        if (CurrentState == TapState.TestLogicReset)
        {
            foreach (var tap in taps) tap.Reset();
        }
        else if (CurrentState == TapState.CaptureIr)
        {
            shiftIrCapture.Clear();
            foreach (var tap in taps)
            {
                // IEEE 1149.1: LSB two bits of Capture-IR are always 01 (bit0=1, bit1=0)
                shiftIrCapture.Add(1);
                for (int i = 1; i < tap.IrWidth; i++) shiftIrCapture.Add(0);
            }
        }
        else if (CurrentState == TapState.CaptureDr)
        {
            shiftDrCapture.Clear();
            foreach (var tap in taps)
                AppendCapturedDrBits(tap, shiftDrCapture);
        }
    }

    private void ExecuteIrShift(JtagOp op, ReadOnlySpan<byte> buf, byte[] tdoOut)
    {
        var reg = new List<byte>(shiftIrCapture);
        for (int b = 0; b < op.BitCount; b++)
        {
            bool tdi = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
            byte tdo = reg.Count > 0 ? reg[0] : (byte)1;
            if (reg.Count > 0) reg.RemoveAt(0);
            reg.Add(tdi ? (byte)1 : (byte)0);

            if (op.CaptureTdo && tdo != 0)
                tdoOut[op.TdoOffset + (b >> 3)] |= (byte)(1 << (b & 7));
        }

        // Write tail bits into TAP IRs from TDO-first order
        int totalIr = taps.Sum(t => t.IrWidth);
        int start = Math.Max(0, reg.Count - totalIr);
        int pos = start;
        foreach (var tap in taps)
        {
            ulong ir = 0;
            for (int i = 0; i < tap.IrWidth && pos < reg.Count; i++, pos++)
            {
                if (reg[pos] != 0) ir |= 1UL << i;
            }
            tap.Instruction = ir;
            tap.IdCodeActive = false;
            if (tap.IrWidth == 8)
            {
                if (ir == 0x15) tap.StatusRegister |= 0x80;
                if (ir == 0x3A) tap.StatusRegister &= ~0x80u;
                if (ir == 0x05 && (tap.StatusRegister & 0x80) != 0 && !tap.IgnoreSramErase)
                {
                    tap.StatusRegister = (tap.StatusRegister & ~0x2000u) | 0x20;
                    tap.SramConfigured = false;
                    tap.LastSramPayload = [];
                }
            }
        }
        shiftIrCapture.Clear();
        shiftIrCapture.AddRange(reg);
    }

    private void ExecuteDrShift(JtagOp op, ReadOnlySpan<byte> buf, byte[] tdoOut)
    {
        var reg = new List<byte>(shiftDrCapture);
        var incoming = new List<byte>(op.BitCount);

        for (int b = 0; b < op.BitCount; b++)
        {
            bool tdi = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
            byte tdo = reg.Count > 0 ? reg[0] : (byte)1;
            if (reg.Count > 0) reg.RemoveAt(0);
            reg.Add(tdi ? (byte)1 : (byte)0);
            incoming.Add(tdi ? (byte)1 : (byte)0);

            if (op.CaptureTdo && tdo != 0)
                tdoOut[op.TdoOffset + (b >> 3)] |= (byte)(1 << (b & 7));
        }

        // Handle SRAM bitstream shift on active non-bypass TAP (slice out selected TAP bits past neighbor BYPASS bits)
        int bypassCount = taps.Count - 1;
        for (int tapIdx = 0; tapIdx < taps.Count; tapIdx++)
        {
            var tap = taps[tapIdx];
            bool isGowinSram = tap.IrWidth == 8 && tap.Instruction == 0x17u;
            bool isXilinxCfgIn = tap.IrWidth == 6 && tap.Instruction == 0x05u;
            int tapBitLen = op.BitCount - bypassCount;
            if ((isGowinSram || isXilinxCfgIn) && tapBitLen >= 8 && (tapBitLen & 7) == 0)
            {
                // The shift register only retains its tail. The full stream is in incoming.
                int regStart = tapIdx;
                int byteLen = tapBitLen / 8;
                byte[] payload = new byte[byteLen];
                for (int b = 0; b < tapBitLen && regStart + b < incoming.Count; b++)
                {
                    if (incoming[regStart + b] != 0)
                        payload[b >> 3] |= (byte)(1 << (b & 7));
                }
                tap.LastSramPayload = payload;
                tap.SramConfigured = true;
                if (isGowinSram) tap.StatusRegister = tap.StatusAfterSramShift ?? (tap.StatusRegister | 0x2000);
            }
        }

        shiftDrCapture.Clear();
        shiftDrCapture.AddRange(reg);
    }

    private static void AppendCapturedDrBits(SimulatedTapDevice tap, List<byte> dst)
    {
        ulong bypassMask = (1UL << tap.IrWidth) - 1;
        if (tap.Instruction == bypassMask || !tap.IdCode.HasValue)
        {
            dst.Add(0); // 1-bit BYPASS (bit 0 == 0)
            return;
        }

        // Gowin IDCODE=0x11, Xilinx IDCODE=0x09, or IEEE 1149.1 reset-loaded IDCODE
        if (tap.IdCodeActive ||
            (tap.IrWidth == 8 && tap.Instruction == 0x11u) ||
            (tap.IrWidth == 6 && tap.Instruction == 0x09u))
        {
            uint id = tap.IdCode.Value;
            for (int b = 0; b < 32; b++)
                dst.Add((byte)((id >> b) & 1));
            return;
        }

        // Xilinx CFG_OUT=0x04 shifts MSB-first big-endian configuration word (bit-reversed per byte on wire)
        if (tap.IrWidth == 6 && tap.Instruction == 0x04u)
        {
            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(word, tap.StatusRegister);
            BitstreamSimd.ReverseBitsInPlace(word);
            for (int i = 0; i < 4; i++)
            {
                for (int b = 0; b < 8; b++)
                    dst.Add((byte)((word[i] >> b) & 1));
            }
            return;
        }

        if (tap.IrWidth == 8 && tap.Instruction == 0x13)
        {
            for (int b = 0; b < 32; b++) dst.Add((byte)((tap.UserCode >> b) & 1));
            return;
        }

        // Gowin STATUS=0x41 or legacy probe
        if ((tap.IrWidth == 8 && tap.Instruction == 0x41u) ||
            (tap.IrWidth == 6 && tap.Instruction == 0x14u))
        {
            uint st = tap.StatusRegister;
            for (int b = 0; b < 32; b++)
                dst.Add((byte)((st >> b) & 1));
            return;
        }

        // Xilinx FUSE_DNA=0x17
        if (tap.IrWidth == 6 && tap.Instruction == 0x17u)
        {
            ulong dna = tap.DeviceDna;
            for (int b = 0; b < 64; b++)
                dst.Add((byte)((dna >> b) & 1));
            return;
        }

        dst.Add(0);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
