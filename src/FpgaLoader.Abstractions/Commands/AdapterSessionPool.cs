using System.Collections.Concurrent;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>
/// Serializes hardware operations sharing the same adapter endpoint key while allowing independent adapters
/// to execute concurrently (FPL-001).
/// </summary>
public sealed class AdapterSessionPool : IDisposable
{
    private sealed class GateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ActiveCount;
    }

    private readonly ConcurrentDictionary<string, GateEntry> gates = new(StringComparer.Ordinal);
    private int disposed;

    /// <summary>Builds a normalized, stable lock key for an adapter connection.</summary>
    public static string KeyFor(string kind, string endpoint) =>
        $"{kind.Trim().ToLowerInvariant()}:{endpoint.Trim().ToLowerInvariant()}";

    /// <summary>Executes an asynchronous operation while holding exclusive ownership of <paramref name="adapterKey"/>.</summary>
    public async Task<T> ExecuteExclusiveAsync<T>(
        string adapterKey,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterKey);
        ArgumentNullException.ThrowIfNull(operation);

        string normalizedKey = adapterKey.Trim().ToLowerInvariant();
        var entry = gates.GetOrAdd(normalizedKey, static _ => new GateEntry());
        Interlocked.Increment(ref entry.ActiveCount);
        bool entered = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
                entry.Semaphore.Release();
            if (Interlocked.Decrement(ref entry.ActiveCount) == 0 && Volatile.Read(ref disposed) != 0)
            {
                if (gates.TryRemove(normalizedKey, out var removed))
                    removed.Semaphore.Dispose();
                else
                    entry.Semaphore.Dispose();
            }
        }
    }

    /// <summary>Disposes idle pooled adapter serialization gates and marks active gates for deferred cleanup.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        foreach (var kv in gates)
        {
            if (Volatile.Read(ref kv.Value.ActiveCount) == 0 && gates.TryRemove(kv.Key, out var idle))
                idle.Semaphore.Dispose();
        }
    }
}
