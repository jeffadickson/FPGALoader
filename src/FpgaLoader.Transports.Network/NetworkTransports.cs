using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;

namespace FpgaLoader.Transports.Network;

/// <summary>
/// Pure managed async TCP Xilinx Virtual Cable (XVC 1.0) client transport (<c>getinfo:</c>, <c>settck:</c>, <c>shift:</c>) (FPL-008).
/// </summary>
public sealed class XvcClientTransport : IBatchedJtagTransport
{
    private readonly TcpClient tcp;
    private readonly NetworkStream stream;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    private XvcClientTransport(TcpClient tcp, NetworkStream stream, string endpointName)
    {
        this.tcp = tcp;
        this.stream = stream;
        Capabilities = new AdapterCapabilities(endpointName, "xvc-tcp", true, false, false, true, 1_000, 50_000_000, QualificationLevel.Simulated);
    }

    /// <summary>Connects to a remote XVC server and queries <c>getinfo:</c>.</summary>
    public static async ValueTask<CommandResult<XvcClientTransport>> ConnectAsync(
        string host,
        int port = 2542,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return CommandResult<XvcClientTransport>.Fail(CommandError.Validation("invalid_xvc_endpoint", "Invalid XVC host or port."));

        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await stream.WriteAsync("getinfo:"u8.ToArray(), cancellationToken).ConfigureAwait(false);

            byte[] buf = new byte[128];
            int read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
            string info = Encoding.ASCII.GetString(buf, 0, read);
            if (!info.StartsWith("xvcServer_v", StringComparison.Ordinal))
            {
                tcp.Dispose();
                return CommandResult<XvcClientTransport>.Fail(CommandError.Execution("invalid_xvc_banner",
                    $"Unexpected XVC getinfo response: '{info.Trim()}'."));
            }

            return CommandResult<XvcClientTransport>.Ok(new XvcClientTransport(tcp, stream, $"xvc:{host}:{port}"));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            return CommandResult<XvcClientTransport>.Fail(CommandError.Execution("xvc_connect_failed",
                $"Failed to connect to XVC server {host}:{port}: {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        if (requestedHz == 0)
            return CommandResult<uint>.Fail(CommandError.Validation("invalid_clock", "Clock frequency must be positive."));

        uint periodNs = (uint)Math.Max(1, 1_000_000_000UL / requestedHz);
        byte[] pkt = new byte[11];
        "settck:"u8.CopyTo(pkt);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(7, 4), periodNs);
        await stream.WriteAsync(pkt, cancellationToken).ConfigureAwait(false);

        byte[] rsp = new byte[4];
        await ReadExactAsync(stream, rsp, cancellationToken).ConfigureAwait(false);
        uint actualNs = BinaryPrimitives.ReadUInt32LittleEndian(rsp);
        uint actualHz = actualNs == 0 ? requestedHz : (uint)(1_000_000_000UL / actualNs);
        return CommandResult<uint>.Ok(actualHz);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        var batch = new JtagBatchBuilder(CurrentState).ResetToIdle().Build();
        var res = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<Unit>.Fail(res.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];

        foreach (var op in batch.Ops)
        {
            switch (op.Kind)
            {
                case JtagOpKind.StateMove when op.BitCount > 0:
                    int moveBytes = (op.BitCount + 7) / 8;
                    byte[] zeroTdi = new byte[moveBytes];
                    var moveRx = await ShiftRawAsync(op.BitCount, batch.TdiAndTmsBuffer.Slice(op.TdiOffset, moveBytes), zeroTdi, cancellationToken).ConfigureAwait(false);
                    if (moveRx.IsFailure) return CommandResult<JtagBatchResult>.Fail(moveRx.Error!);
                    CurrentState = op.TargetState;
                    break;

                case JtagOpKind.IdleClocks when op.BitCount > 0:
                    int idleBytes = (op.BitCount + 7) / 8;
                    byte[] z = new byte[idleBytes];
                    var idleRx = await ShiftRawAsync(op.BitCount, z, z, cancellationToken).ConfigureAwait(false);
                    if (idleRx.IsFailure) return CommandResult<JtagBatchResult>.Fail(idleRx.Error!);
                    break;

                case JtagOpKind.ShiftBits when op.BitCount > 0:
                    int shiftBytes = (op.BitCount + 7) / 8;
                    byte[] tms = new byte[shiftBytes];
                    if (op.ExitShiftOnLastBit)
                    {
                        int last = op.BitCount - 1;
                        tms[last >> 3] |= (byte)(1 << (last & 7));
                    }
                    var rx = await ShiftRawAsync(op.BitCount, tms, batch.TdiAndTmsBuffer.Slice(op.TdiOffset, shiftBytes), cancellationToken).ConfigureAwait(false);
                    if (rx.IsFailure) return CommandResult<JtagBatchResult>.Fail(rx.Error!);
                    if (op.CaptureTdo)
                        rx.Value!.AsSpan(0, shiftBytes).CopyTo(tdoOut.AsSpan(op.TdoOffset));
                    CurrentState = op.ExitShiftOnLastBit
                        ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                        : op.TargetState;
                    break;
            }
        }

        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdoOut));
    }

    private async ValueTask<CommandResult<byte[]>> ShiftRawAsync(
        int bitCount,
        ReadOnlyMemory<byte> tms,
        ReadOnlyMemory<byte> tdi,
        CancellationToken ct)
    {
        int byteCount = (bitCount + 7) / 8;
        byte[] frame = new byte[10 + byteCount * 2];
        "shift:"u8.CopyTo(frame);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), bitCount);
        tms.Span[..byteCount].CopyTo(frame.AsSpan(10, byteCount));
        tdi.Span[..byteCount].CopyTo(frame.AsSpan(10 + byteCount, byteCount));

        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            byte[] tdo = new byte[byteCount];
            await ReadExactAsync(stream, tdo, ct).ConfigureAwait(false);
            return CommandResult<byte[]>.Ok(tdo);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return CommandResult<byte[]>.Fail(CommandError.Execution("xvc_io_failed", $"XVC shift I/O failed: {ex.Message}"));
        }
    }

    internal static async ValueTask ReadExactAsync(Stream s, Memory<byte> dst, CancellationToken ct)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = await s.ReadAsync(dst[total..], ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Remote peer closed TCP stream.");
            total += n;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        stream.Dispose();
        tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Pure managed async TCP XVC 1.0 server bridging any <see cref="IBatchedJtagTransport"/> (including simulated targets).
/// </summary>
public sealed class XvcServerHost : IAsyncDisposable
{
    private readonly IBatchedJtagTransport backend;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private Task? acceptLoop;

    /// <summary>Bound TCP listening port.</summary>
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Creates an XVC server around <paramref name="backend"/> bound to <paramref name="address"/>:<paramref name="port"/> (0 for ephemeral).</summary>
    public XvcServerHost(IBatchedJtagTransport backend, IPAddress? address = null, int port = 0)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        listener = new TcpListener(address ?? IPAddress.Loopback, port);
    }

    /// <summary>Starts accepting XVC client connections in the background.</summary>
    public void Start()
    {
        listener.Start();
        acceptLoop = AcceptLoopAsync(cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            byte[] headerBuf = new byte[10];
            while (!ct.IsCancellationRequested)
            {
                int cmdByte = stream.ReadByte();
                if (cmdByte < 0) break;

                // Read up to ':' delimiter
                var cmdName = new List<byte> { (byte)cmdByte };
                while (cmdByte != ':' && cmdName.Count < 16)
                {
                    cmdByte = stream.ReadByte();
                    if (cmdByte < 0) return;
                    cmdName.Add((byte)cmdByte);
                }

                string op = Encoding.ASCII.GetString(cmdName.ToArray());
                if (op == "getinfo:")
                {
                    byte[] banner = Encoding.ASCII.GetBytes("xvcServer_v1.0:4096\n");
                    await stream.WriteAsync(banner, ct).ConfigureAwait(false);
                }
                else if (op == "settck:")
                {
                    byte[] nsBytes = new byte[4];
                    await XvcClientTransport.ReadExactAsync(stream, nsBytes, ct).ConfigureAwait(false);
                    uint periodNs = BinaryPrimitives.ReadUInt32LittleEndian(nsBytes);
                    uint reqHz = periodNs == 0 ? 10_000_000 : (uint)(1_000_000_000UL / periodNs);
                    var res = await backend.SetClockHzAsync(reqHz, ct).ConfigureAwait(false);
                    uint actualNs = res.IsSuccess && res.Value > 0 ? (uint)(1_000_000_000UL / res.Value) : periodNs;
                    BinaryPrimitives.WriteUInt32LittleEndian(nsBytes, actualNs);
                    await stream.WriteAsync(nsBytes, ct).ConfigureAwait(false);
                }
                else if (op == "shift:")
                {
                    byte[] lenBytes = new byte[4];
                    await XvcClientTransport.ReadExactAsync(stream, lenBytes, ct).ConfigureAwait(false);
                    int bits = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
                    int byteCount = (bits + 7) / 8;
                    byte[] tms = new byte[byteCount];
                    byte[] tdi = new byte[byteCount];
                    await XvcClientTransport.ReadExactAsync(stream, tms, ct).ConfigureAwait(false);
                    await XvcClientTransport.ReadExactAsync(stream, tdi, ct).ConfigureAwait(false);

                    byte[] tdo = await ExecuteBitLevelShiftAsync(bits, tms, tdi, ct).ConfigureAwait(false);
                    await stream.WriteAsync(tdo, ct).ConfigureAwait(false);
                }
                else
                {
                    break;
                }
            }
        }
    }

    private async ValueTask<byte[]> ExecuteBitLevelShiftAsync(int bits, byte[] tms, byte[] tdi, CancellationToken ct)
    {
        byte[] tdo = new byte[(bits + 7) / 8];
        int i = 0;
        while (i < bits)
        {
            bool curTms = ((tms[i >> 3] >> (i & 7)) & 1) != 0;
            bool inShiftState = backend.CurrentState is TapState.ShiftDr or TapState.ShiftIr;

            if (inShiftState && !curTms)
            {
                // Group contiguous TMS=0 shift bits (plus optional trailing TMS=1 exit bit!)
                int runStart = i;
                while (i < bits && ((tms[i >> 3] >> (i & 7)) & 1) == 0)
                    i++;
                bool exitOnLast = i < bits;
                if (exitOnLast) i++; // include exit bit with TMS=1

                int runLen = i - runStart;
                byte[] subTdi = new byte[(runLen + 7) / 8];
                for (int b = 0; b < runLen; b++)
                {
                    int src = runStart + b;
                    if (((tdi[src >> 3] >> (src & 7)) & 1) != 0)
                        subTdi[b >> 3] |= (byte)(1 << (b & 7));
                }

                var op = new JtagOp(JtagOpKind.ShiftBits, backend.CurrentState, runLen, 0, 0, true, exitOnLast);
                var res = await backend.ExecuteBatchAsync(new JtagBatch([op], subTdi, subTdi.Length), ct).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    for (int b = 0; b < runLen; b++)
                    {
                        if (((res.Value!.TdoBuffer[b >> 3] >> (b & 7)) & 1) != 0)
                        {
                            int dst = runStart + b;
                            tdo[dst >> 3] |= (byte)(1 << (dst & 7));
                        }
                    }
                }
            }
            else
            {
                // Single TMS edge transition
                TapState next = TapFsm.NextState(backend.CurrentState, curTms);
                byte tmsByte = (byte)(curTms ? 1 : 0);
                var op = new JtagOp(JtagOpKind.StateMove, next, 1, 0, 0, false, false);
                await backend.ExecuteBatchAsync(new JtagBatch([op], new[] { tmsByte }, 0), ct).ConfigureAwait(false);
                i++;
            }
        }
        return tdo;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        if (acceptLoop is not null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch { /* ignored */ }
        }
        cts.Dispose();
    }
}

/// <summary>OpenOCD Remote Bitbang async TCP client transport (<c>'0'..'7'</c>, <c>'R'</c>, <c>'r'</c>, <c>'Q'</c>).</summary>
public sealed class RemoteBitbangTransport : IBatchedJtagTransport
{
    private readonly TcpClient tcp;
    private readonly NetworkStream stream;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    private RemoteBitbangTransport(TcpClient tcp, NetworkStream stream, string name)
    {
        this.tcp = tcp;
        this.stream = stream;
        Capabilities = new AdapterCapabilities(name, "remote-bitbang", true, false, false, true, 1_000, 10_000_000, QualificationLevel.Simulated);
    }

    /// <summary>Connects to an OpenOCD remote bitbang TCP server.</summary>
    public static async ValueTask<CommandResult<RemoteBitbangTransport>> ConnectAsync(
        string host, int port = 3335, CancellationToken cancellationToken = default)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return CommandResult<RemoteBitbangTransport>.Ok(new RemoteBitbangTransport(tcp, tcp.GetStream(), $"rbb:{host}:{port}"));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            return CommandResult<RemoteBitbangTransport>.Fail(CommandError.Execution("rbb_connect_failed", ex.Message));
        }
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken) =>
        ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        var batch = new JtagBatchBuilder(CurrentState).ResetToIdle().Build();
        var res = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        if (res.IsFailure) return CommandResult<Unit>.Fail(res.Error!);
        CurrentState = TapState.RunTestIdle;
        return CommandResult<Unit>.Ok(Unit.Value);
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        var cmd = new List<byte>();
        int expectedReads = 0;
        var buf = batch.TdiAndTmsBuffer.Span;

        foreach (var op in batch.Ops)
        {
            switch (op.Kind)
            {
                case JtagOpKind.StateMove:
                    for (int b = 0; b < op.BitCount; b++)
                    {
                        bool tms = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                        ClockBit(cmd, tck0: tms ? '2' : '0', tck1: tms ? '6' : '4', readTdo: false);
                    }
                    CurrentState = op.TargetState;
                    break;
                case JtagOpKind.IdleClocks:
                    for (int c = 0; c < op.BitCount; c++)
                        ClockBit(cmd, '0', '4', false);
                    break;
                case JtagOpKind.ShiftBits:
                    for (int b = 0; b < op.BitCount; b++)
                    {
                        bool tdi = ((buf[op.TdiOffset + (b >> 3)] >> (b & 7)) & 1) != 0;
                        bool tms = op.ExitShiftOnLastBit && b == op.BitCount - 1;
                        int val = (tdi ? 1 : 0) | (tms ? 2 : 0);
                        if (op.CaptureTdo) expectedReads++;
                        ClockBit(cmd, (char)('0' + val), (char)('0' + (val | 4)), op.CaptureTdo);
                    }
                    CurrentState = op.ExitShiftOnLastBit
                        ? (op.TargetState == TapState.ShiftIr ? TapState.Exit1Ir : TapState.Exit1Dr)
                        : op.TargetState;
                    break;
            }
        }

        await stream.WriteAsync(cmd.ToArray(), cancellationToken).ConfigureAwait(false);
        byte[] rawReads = new byte[expectedReads];
        if (expectedReads > 0)
            await XvcClientTransport.ReadExactAsync(stream, rawReads, cancellationToken).ConfigureAwait(false);

        byte[] tdoOut = new byte[batch.ExpectedTdoBufferLength];
        int rPos = 0;
        foreach (var op in batch.Ops)
        {
            if (op.Kind != JtagOpKind.ShiftBits || !op.CaptureTdo) continue;
            for (int b = 0; b < op.BitCount; b++)
            {
                if (rawReads[rPos++] == (byte)'1')
                    tdoOut[op.TdoOffset + (b >> 3)] |= (byte)(1 << (b & 7));
            }
        }
        return CommandResult<JtagBatchResult>.Ok(new JtagBatchResult(tdoOut));
    }

    private static void ClockBit(List<byte> cmd, char tck0, char tck1, bool readTdo)
    {
        cmd.Add((byte)tck0);
        if (readTdo) cmd.Add((byte)'R');
        cmd.Add((byte)tck1);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try { await stream.WriteAsync("Q"u8.ToArray()).ConfigureAwait(false); } catch { /* ignore */ }
        stream.Dispose();
        tcp.Dispose();
    }
}
