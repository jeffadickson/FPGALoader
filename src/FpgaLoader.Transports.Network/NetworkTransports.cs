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
    private readonly int maxVectorBits;
    private volatile bool faulted;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities { get; }

    /// <inheritdoc />
    public TapState CurrentState { get; private set; } = TapState.TestLogicReset;

    private XvcClientTransport(TcpClient tcp, NetworkStream stream, string endpointName, int maxVectorBits)
    {
        this.tcp = tcp;
        this.stream = stream;
        this.maxVectorBits = Math.Clamp(maxVectorBits, 64, 1_048_576);
        Capabilities = new AdapterCapabilities(endpointName, "xvc-tcp", true, false, false, true, 1_000, 50_000_000, QualificationLevel.Simulated);
    }

    private void PoisonConnection()
    {
        faulted = true;
        try { stream.Close(); } catch { /* best-effort socket poison */ }
        try { tcp.Close(); } catch { /* best-effort socket poison */ }
    }

    private const int ConnectTimeoutMs = 5000;
    private const int IoTimeoutMs = 10_000;

    private static CancellationTokenSource CreateTimeoutCts(CancellationToken caller, int timeoutMs)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(timeoutMs);
        return cts;
    }

    private static async ValueTask<string> ReadBannerLineAsync(NetworkStream stream, int maxBytes, CancellationToken ct)
    {
        byte[] buf = new byte[maxBytes];
        int pos = 0;
        while (pos < maxBytes)
        {
            int n = await stream.ReadAsync(buf.AsMemory(pos, 1), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            if (buf[pos] == (byte)'\n')
            {
                pos++;
                break;
            }
            pos++;
        }
        return Encoding.ASCII.GetString(buf, 0, pos);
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
        bool transferred = false;
        using var timeoutCts = CreateTimeoutCts(cancellationToken, ConnectTimeoutMs);
        try
        {
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await stream.WriteAsync("getinfo:"u8.ToArray(), timeoutCts.Token).ConfigureAwait(false);

            string info = await ReadBannerLineAsync(stream, 256, timeoutCts.Token).ConfigureAwait(false);
            if (!info.StartsWith("xvcServer_v", StringComparison.Ordinal))
            {
                return CommandResult<XvcClientTransport>.Fail(CommandError.Execution("invalid_xvc_banner",
                    $"Unexpected XVC getinfo response: '{info.Trim()}'."));
            }

            int maxBits = 4096;
            int colon = info.IndexOf(':');
            if (colon > 0 && int.TryParse(info[(colon + 1)..].Trim(), out int parsedMax) && parsedMax > 0)
                maxBits = parsedMax * 8; // XVC banner declares max_vector_len in bytes; convert to bits

            transferred = true;
            return CommandResult<XvcClientTransport>.Ok(new XvcClientTransport(tcp, stream, $"xvc:{host}:{port}", maxBits));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CommandResult<XvcClientTransport>.Fail(CommandError.Execution("xvc_connect_timeout",
                $"Timed out connecting to XVC server {host}:{port}."));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return CommandResult<XvcClientTransport>.Fail(CommandError.Execution("xvc_connect_failed",
                $"Failed to connect to XVC server {host}:{port}: {ex.Message}"));
        }
        finally
        {
            if (!transferred)
                tcp.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        if (faulted)
            return CommandResult<uint>.Fail(CommandError.Execution("xvc_transport_faulted", "XVC connection was closed after a previous I/O error or timeout."));
        if (requestedHz == 0)
            return CommandResult<uint>.Fail(CommandError.Validation("invalid_clock", "Clock frequency must be positive."));

        uint periodNs = (uint)Math.Max(1, 1_000_000_000UL / requestedHz);
        byte[] pkt = new byte[11];
        "settck:"u8.CopyTo(pkt);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(7, 4), periodNs);
        using var timeoutCts = CreateTimeoutCts(cancellationToken, IoTimeoutMs);
        try
        {
            await stream.WriteAsync(pkt, timeoutCts.Token).ConfigureAwait(false);
            byte[] rsp = new byte[4];
            await ReadExactAsync(stream, rsp, timeoutCts.Token).ConfigureAwait(false);
            uint actualNs = BinaryPrimitives.ReadUInt32LittleEndian(rsp);
            uint actualHz = actualNs == 0 ? requestedHz : (uint)(1_000_000_000UL / actualNs);
            return CommandResult<uint>.Ok(actualHz);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            PoisonConnection();
            return CommandResult<uint>.Fail(CommandError.Execution("xvc_settck_timeout", "XVC settck timed out."));
        }
        catch (OperationCanceledException)
        {
            PoisonConnection();
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            PoisonConnection();
            return CommandResult<uint>.Fail(CommandError.Execution("xvc_settck_failed", $"XVC settck I/O failed: {ex.Message}"));
        }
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
        if (faulted)
            return CommandResult<byte[]>.Fail(CommandError.Execution("xvc_transport_faulted", "XVC connection was closed after a previous I/O error or timeout."));

        int totalBytes = (bitCount + 7) >> 3;
        byte[] fullTdo = new byte[totalBytes];
        int bitOffset = 0;

        try
        {
            while (bitOffset < bitCount)
            {
                int chunkBits = Math.Min(maxVectorBits, bitCount - bitOffset);
                int chunkBytes = (chunkBits + 7) >> 3;
                byte[] frame = new byte[10 + chunkBytes * 2];
                "shift:"u8.CopyTo(frame);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), chunkBits);

                CopyBits(tms.Span, bitOffset, chunkBits, frame.AsSpan(10, chunkBytes));
                CopyBits(tdi.Span, bitOffset, chunkBits, frame.AsSpan(10 + chunkBytes, chunkBytes));

                using var timeoutCts = CreateTimeoutCts(ct, IoTimeoutMs);
                await stream.WriteAsync(frame, timeoutCts.Token).ConfigureAwait(false);
                byte[] chunkTdo = new byte[chunkBytes];
                await ReadExactAsync(stream, chunkTdo, timeoutCts.Token).ConfigureAwait(false);
                WriteBits(chunkTdo, chunkBits, fullTdo, bitOffset);

                bitOffset += chunkBits;
            }
            return CommandResult<byte[]>.Ok(fullTdo);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            PoisonConnection();
            return CommandResult<byte[]>.Fail(CommandError.Execution("xvc_shift_timeout", "XVC shift I/O timed out."));
        }
        catch (OperationCanceledException)
        {
            PoisonConnection();
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            PoisonConnection();
            return CommandResult<byte[]>.Fail(CommandError.Execution("xvc_io_failed", $"XVC shift I/O failed: {ex.Message}"));
        }
    }

    private static void CopyBits(ReadOnlySpan<byte> src, int srcStartBit, int bitCount, Span<byte> dst)
    {
        if ((srcStartBit & 7) == 0)
        {
            int copyBytes = Math.Min((bitCount + 7) >> 3, Math.Max(0, src.Length - (srcStartBit >> 3)));
            if (copyBytes > 0)
                src.Slice(srcStartBit >> 3, copyBytes).CopyTo(dst);
            return;
        }
        for (int b = 0; b < bitCount; b++)
        {
            int s = srcStartBit + b;
            if ((s >> 3) < src.Length && ((src[s >> 3] >> (s & 7)) & 1) != 0)
                dst[b >> 3] |= (byte)(1 << (b & 7));
        }
    }

    private static void WriteBits(ReadOnlySpan<byte> src, int bitCount, byte[] dst, int dstStartBit)
    {
        if ((dstStartBit & 7) == 0)
        {
            int copyBytes = Math.Min((bitCount + 7) >> 3, Math.Min(src.Length, dst.Length - (dstStartBit >> 3)));
            if (copyBytes > 0)
                src[..copyBytes].CopyTo(dst.AsSpan(dstStartBit >> 3));
            return;
        }
        for (int b = 0; b < bitCount; b++)
        {
            if ((b >> 3) < src.Length && ((src[b >> 3] >> (b & 7)) & 1) != 0)
            {
                int d = dstStartBit + b;
                if ((d >> 3) < dst.Length)
                    dst[d >> 3] |= (byte)(1 << (d & 7));
            }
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
    private readonly SemaphoreSlim backendLock = new(1, 1);
    private readonly Lock clientsLock = new();
    private readonly Dictionary<TcpClient, Task> activeClients = new();
    private Task? acceptLoop;
    private bool disposed;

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
            catch (SocketException) { break; }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (clientsLock)
            {
                if (disposed)
                {
                    client.Dispose();
                    break;
                }
                activeClients[client] = HandleClientAsync(client, gate.Task, ct);
            }
            gate.SetResult();
        }
    }

    private async Task HandleClientAsync(TcpClient client, Task registrationGate, CancellationToken ct)
    {
        await registrationGate.ConfigureAwait(false);
        try
        {
            using (client)
            {
                NetworkStream netStream = client.GetStream();
                await using (netStream.ConfigureAwait(false))
                {
                    byte[] singleByte = new byte[1];
                    while (!ct.IsCancellationRequested)
                    {
                    int firstRead = await netStream.ReadAsync(singleByte, ct).ConfigureAwait(false);
                    if (firstRead <= 0) break;

                    var cmdName = new List<byte> { singleByte[0] };
                    byte cmdByte = singleByte[0];
                    while (cmdByte != ':' && cmdName.Count < 16)
                    {
                        int nr = await netStream.ReadAsync(singleByte, ct).ConfigureAwait(false);
                        if (nr <= 0) return;
                        cmdByte = singleByte[0];
                        cmdName.Add(cmdByte);
                    }

                    string op = Encoding.ASCII.GetString(cmdName.ToArray());
                    if (op == "getinfo:")
                    {
                        byte[] banner = Encoding.ASCII.GetBytes("xvcServer_v1.0:4096\n");
                        await netStream.WriteAsync(banner, ct).ConfigureAwait(false);
                    }
                    else if (op == "settck:")
                    {
                        byte[] nsBytes = new byte[4];
                        await XvcClientTransport.ReadExactAsync(netStream, nsBytes, ct).ConfigureAwait(false);
                        uint periodNs = BinaryPrimitives.ReadUInt32LittleEndian(nsBytes);
                        uint reqHz = periodNs == 0 ? 10_000_000 : (uint)(1_000_000_000UL / periodNs);
                        await backendLock.WaitAsync(ct).ConfigureAwait(false);
                        CommandResult<uint> res;
                        try
                        {
                            res = await backend.SetClockHzAsync(reqHz, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            backendLock.Release();
                        }
                        uint actualNs = res.IsSuccess && res.Value > 0 ? (uint)(1_000_000_000UL / res.Value) : periodNs;
                        BinaryPrimitives.WriteUInt32LittleEndian(nsBytes, actualNs);
                        await netStream.WriteAsync(nsBytes, ct).ConfigureAwait(false);
                    }
                    else if (op == "shift:")
                    {
                        byte[] lenBytes = new byte[4];
                        await XvcClientTransport.ReadExactAsync(netStream, lenBytes, ct).ConfigureAwait(false);
                        int bits = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
                        if (bits <= 0 || bits > 8 * 1024 * 1024) break;
                        int byteCount = (bits + 7) >> 3;
                        byte[] tms = new byte[byteCount];
                        byte[] tdi = new byte[byteCount];
                        await XvcClientTransport.ReadExactAsync(netStream, tms, ct).ConfigureAwait(false);
                        await XvcClientTransport.ReadExactAsync(netStream, tdi, ct).ConfigureAwait(false);

                        byte[] tdo = await ExecuteBitLevelShiftAsync(bits, tms, tdi, ct).ConfigureAwait(false);
                        await netStream.WriteAsync(tdo, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        break;
                    }
                }
                }
            }
        }
        catch (OperationCanceledException) { /* server shutdown */ }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException)
        {
            // Client disconnected cleanly or aborted
        }
        finally
        {
            lock (clientsLock)
                activeClients.Remove(client);
        }
    }

    private async ValueTask<byte[]> ExecuteBitLevelShiftAsync(int bits, byte[] tms, byte[] tdi, CancellationToken ct)
    {
        byte[] tdo = new byte[(bits + 7) >> 3];
        await backendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int i = 0;
            while (i < bits)
            {
                bool curTms = ((tms[i >> 3] >> (i & 7)) & 1) != 0;
                bool inShiftState = backend.CurrentState is TapState.ShiftDr or TapState.ShiftIr;

                if (inShiftState)
                {
                    int runStart = i;
                    while (i < bits && ((tms[i >> 3] >> (i & 7)) & 1) == 0)
                        i++;
                    bool exitOnLast = i < bits;
                    if (exitOnLast) i++; // includes 1-bit shift+exit when curTms == true

                    int runLen = i - runStart;
                    byte[] subTdi = new byte[(runLen + 7) >> 3];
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
                    // Single TMS edge transition outside Shift-IR/DR
                    TapState next = TapFsm.NextState(backend.CurrentState, curTms);
                    byte tmsByte = (byte)(curTms ? 1 : 0);
                    var op = new JtagOp(JtagOpKind.StateMove, next, 1, 0, 0, false, false);
                    _ = await backend.ExecuteBatchAsync(new JtagBatch([op], new[] { tmsByte }, 0), ct).ConfigureAwait(false);
                    i++;
                }
            }
            return tdo;
        }
        finally
        {
            backendLock.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync().ConfigureAwait(false);
        listener.Stop();

        if (acceptLoop is not null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        TcpClient[] clientsSnapshot;
        Task[] tasksSnapshot;
        lock (clientsLock)
        {
            disposed = true;
            clientsSnapshot = activeClients.Keys.ToArray();
            tasksSnapshot = activeClients.Values.ToArray();
        }
        foreach (var c in clientsSnapshot)
        {
            try { c.Dispose(); } catch (ObjectDisposedException) { }
        }
        if (tasksSnapshot.Length > 0)
        {
            try { await Task.WhenAll(tasksSnapshot).ConfigureAwait(false); } catch (Exception) { /* client teardown */ }
        }
        backendLock.Dispose();
        cts.Dispose();
    }
}

/// <summary>OpenOCD Remote Bitbang async TCP client transport (<c>'0'..'7'</c>, <c>'R'</c>, <c>'r'</c>, <c>'Q'</c>).</summary>
public sealed class RemoteBitbangTransport : IBatchedJtagTransport
{
    private readonly TcpClient tcp;
    private readonly NetworkStream stream;
    private volatile bool faulted;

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

    private void PoisonConnection()
    {
        faulted = true;
        try { stream.Close(); } catch { /* best-effort socket poison */ }
        try { tcp.Close(); } catch { /* best-effort socket poison */ }
    }

    /// <summary>Connects to an OpenOCD remote bitbang TCP server.</summary>
    public static async ValueTask<CommandResult<RemoteBitbangTransport>> ConnectAsync(
        string host, int port = 3335, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return CommandResult<RemoteBitbangTransport>.Fail(CommandError.Validation("invalid_rbb_endpoint", "Invalid remote bitbang host or port."));

        var tcp = new TcpClient();
        bool transferred = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(5000);
        try
        {
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            transferred = true;
            return CommandResult<RemoteBitbangTransport>.Ok(new RemoteBitbangTransport(tcp, tcp.GetStream(), $"rbb:{host}:{port}"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CommandResult<RemoteBitbangTransport>.Fail(CommandError.Execution("rbb_connect_timeout", $"Timed out connecting to {host}:{port}."));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return CommandResult<RemoteBitbangTransport>.Fail(CommandError.Execution("rbb_connect_failed", ex.Message));
        }
        finally
        {
            if (!transferred)
                tcp.Dispose();
        }
    }

    /// <inheritdoc />
    public ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CommandResult<uint>.Ok(requestedHz));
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
        if (faulted)
            return CommandResult<JtagBatchResult>.Fail(CommandError.Execution("rbb_transport_faulted", "Remote bitbang connection was closed after a previous I/O error or timeout."));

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

        byte[] rawReads = new byte[expectedReads];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(10_000);
        try
        {
            await stream.WriteAsync(cmd.ToArray(), timeoutCts.Token).ConfigureAwait(false);
            if (expectedReads > 0)
                await XvcClientTransport.ReadExactAsync(stream, rawReads, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            PoisonConnection();
            return CommandResult<JtagBatchResult>.Fail(CommandError.Execution("rbb_io_timeout", "Remote bitbang I/O timed out."));
        }
        catch (OperationCanceledException)
        {
            PoisonConnection();
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            PoisonConnection();
            return CommandResult<JtagBatchResult>.Fail(CommandError.Execution("rbb_io_failed", $"Remote bitbang I/O failed: {ex.Message}"));
        }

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
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await stream.WriteAsync("Q"u8.ToArray(), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignore write errors or timeouts during disconnect
        }
        finally
        {
            stream.Dispose();
            tcp.Dispose();
        }
    }
}
