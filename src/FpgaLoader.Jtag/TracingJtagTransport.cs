using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;

namespace FpgaLoader.Jtag;

/// <summary>
/// Decorator recording version-1 JSONL logical JTAG operations with SHA-256 digests for bulk payloads (FPL-006).
/// </summary>
public sealed class TracingJtagTransport : IBatchedJtagTransport
{
    private sealed record SessionHeader(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("adapter")] string Adapter,
        [property: JsonPropertyName("transport")] string Transport,
        [property: JsonPropertyName("bitOrder")] string BitOrder);

    private sealed record ClockBegin(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("requestedHz")] uint RequestedHz);

    private sealed record ClockComplete(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("actualHz")] uint? ActualHz,
        [property: JsonPropertyName("error")] string? Error);

    private sealed record ResetBegin(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("op")] string Op);

    private sealed record ResetComplete(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string? Error);

    private sealed record BatchBegin(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("op")] string Op,
        [property: JsonPropertyName("opCount")] int OpCount,
        [property: JsonPropertyName("totalShiftBits")] int TotalShiftBits,
        [property: JsonPropertyName("tdiBytes")] int TdiBytes,
        [property: JsonPropertyName("tdiSha256")] string TdiSha256);

    private sealed record BatchComplete(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("seq")] long Seq,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("tdoBytes")] int TdoBytes,
        [property: JsonPropertyName("tdoSha256")] string? TdoSha256,
        [property: JsonPropertyName("error")] string? Error);

    private readonly IBatchedJtagTransport inner;
    private readonly TextWriter writer;
    private readonly bool ownsWriter;
    private readonly Lock writeLock = new();
    private long sequence;

    /// <summary>Wraps <paramref name="inner"/> and writes JSONL events to <paramref name="writer"/>.</summary>
    public TracingJtagTransport(IBatchedJtagTransport inner, TextWriter writer, string target, bool ownsWriter = false)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.ownsWriter = ownsWriter;

        WriteLineAndFlush(JsonSerializer.Serialize(new SessionHeader(
            "session",
            1,
            target,
            inner.Capabilities.AdapterName,
            inner.Capabilities.TransportKind,
            "lsb-first")));
    }

    private void WriteLineAndFlush(string line, bool flush = true)
    {
        lock (writeLock)
        {
            writer.WriteLine(line);
            if (flush)
                writer.Flush();
        }
    }

    /// <inheritdoc />
    public AdapterCapabilities Capabilities => inner.Capabilities;

    /// <inheritdoc />
    public TapState CurrentState => inner.CurrentState;

    /// <inheritdoc />
    public async ValueTask<CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        WriteLineAndFlush(JsonSerializer.Serialize(new ClockBegin("begin", seq, "set_clock", requestedHz)), flush: false);
        var result = await inner.SetClockHzAsync(requestedHz, cancellationToken).ConfigureAwait(false);
        WriteLineAndFlush(JsonSerializer.Serialize(new ClockComplete(
            "complete",
            seq,
            result.IsSuccess,
            result.IsSuccess ? result.Value : null,
            result.Error?.Message)));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<Unit>> ResetToIdleAsync(CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        WriteLineAndFlush(JsonSerializer.Serialize(new ResetBegin("begin", seq, "reset_to_idle")), flush: false);
        var result = await inner.ResetToIdleAsync(cancellationToken).ConfigureAwait(false);
        WriteLineAndFlush(JsonSerializer.Serialize(new ResetComplete("complete", seq, result.IsSuccess, result.Error?.Message)));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        long seq = Interlocked.Increment(ref sequence);
        int totalShiftBits = 0;
        foreach (var op in batch.Ops)
        {
            if (op.Kind == JtagOpKind.ShiftBits)
                totalShiftBits += op.BitCount;
        }
        string tdiHash = Convert.ToHexStringLower(SHA256.HashData(batch.TdiAndTmsBuffer.Span));

        WriteLineAndFlush(JsonSerializer.Serialize(new BatchBegin(
            "begin",
            seq,
            "batch",
            batch.Ops.Count,
            totalShiftBits,
            batch.TdiAndTmsBuffer.Length,
            tdiHash)), flush: false);

        var result = await inner.ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        string? tdoHash = result.IsSuccess && result.Value!.TdoBuffer.Length > 0
            ? Convert.ToHexStringLower(SHA256.HashData(result.Value.TdoBuffer))
            : null;

        WriteLineAndFlush(JsonSerializer.Serialize(new BatchComplete(
            "complete",
            seq,
            result.IsSuccess,
            result.IsSuccess ? result.Value!.TdoBuffer.Length : 0,
            tdoHash,
            result.Error?.Message)));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (ownsWriter)
                await writer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
