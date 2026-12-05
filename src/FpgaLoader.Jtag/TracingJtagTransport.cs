using System.Security.Cryptography;
using System.Text.Json;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Jtag;

/// <summary>
/// Decorator recording version-1 JSONL logical JTAG operations with SHA-256 digests for bulk payloads (FPL-006).
/// </summary>
public sealed class TracingJtagTransport : IBatchedJtagTransport
{
    private readonly IBatchedJtagTransport inner;
    private readonly TextWriter writer;
    private readonly bool ownsWriter;
    private long sequence;

    /// <summary>Wraps <paramref name="inner"/> and writes JSONL events to <paramref name="writer"/>.</summary>
    public TracingJtagTransport(IBatchedJtagTransport inner, TextWriter writer, string target, bool ownsWriter = false)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.ownsWriter = ownsWriter;

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            @event = "session",
            version = 1,
            target,
            adapter = inner.Capabilities.AdapterName,
            transport = inner.Capabilities.TransportKind,
            bitOrder = "lsb-first"
        }));
        writer.Flush();
    }

    /// <inheritdoc />
    public AdapterCapabilities Capabilities => inner.Capabilities;

    /// <inheritdoc />
    public TapState CurrentState => inner.CurrentState;

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        writer.WriteLine(JsonSerializer.Serialize(new { @event = "begin", seq, op = "set_clock", requestedHz }));
        var result = await inner.SetClockHzAsync(requestedHz, cancellationToken).ConfigureAwait(false);
        writer.WriteLine(JsonSerializer.Serialize(new
        {
            @event = "complete",
            seq,
            ok = result.IsSuccess,
            actualHz = result.IsSuccess ? result.Value : (uint?)null,
            error = result.Error?.Message
        }));
        writer.Flush();
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        writer.WriteLine(JsonSerializer.Serialize(new { @event = "begin", seq, op = "reset_to_idle" }));
        var result = await inner.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
        writer.WriteLine(JsonSerializer.Serialize(new { @event = "complete", seq, ok = result.IsSuccess, error = result.Error?.Message }));
        writer.Flush();
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        int totalShiftBits = batch.Ops.Where(o => o.Kind == JtagOpKind.ShiftBits).Sum(o => o.BitCount);
        string tdiHash = Convert.ToHexStringLower(SHA256.HashData(batch.TdiAndTmsBuffer.Span));

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            @event = "begin",
            seq,
            op = "batch",
            opCount = batch.Ops.Count,
            totalShiftBits,
            tdiBytes = batch.TdiAndTmsBuffer.Length,
            tdiSha256 = tdiHash
        }));

        var result = await inner.ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        string? tdoHash = result.IsSuccess && result.Value!.TdoBuffer.Length > 0
            ? Convert.ToHexStringLower(SHA256.HashData(result.Value.TdoBuffer))
            : null;

        writer.WriteLine(JsonSerializer.Serialize(new
        {
            @event = "complete",
            seq,
            ok = result.IsSuccess,
            tdoBytes = result.IsSuccess ? result.Value!.TdoBuffer.Length : 0,
            tdoSha256 = tdoHash,
            error = result.Error?.Message
        }));
        writer.Flush();
        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (ownsWriter)
            await writer.DisposeAsync().ConfigureAwait(false);
        await inner.DisposeAsync().ConfigureAwait(false);
    }
}
