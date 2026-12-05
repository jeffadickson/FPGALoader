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
        public bool Disposed;

        public bool TryEnter(ref int poolDisposed)
        {
            lock (this)
            {
                if (Disposed || Volatile.Read(ref poolDisposed) != 0)
                    return false;
                ActiveCount++;
                return true;
            }
        }

        public void ReleaseAndDisposeIfPoolDisposed(ConcurrentDictionary<string, GateEntry> gates, string key, ref int poolDisposed)
        {
            bool disposeNow;
            lock (this)
            {
                ActiveCount--;
                disposeNow = !Disposed && ActiveCount == 0 && Volatile.Read(ref poolDisposed) != 0;
                if (disposeNow)
                    Disposed = true;
            }
            if (disposeNow)
            {
                gates.TryRemove(key, out _);
                Semaphore.Dispose();
            }
        }

        public void TryDisposeIfIdle(ConcurrentDictionary<string, GateEntry> gates, string key)
        {
            bool disposeNow;
            lock (this)
            {
                disposeNow = !Disposed && ActiveCount == 0;
                if (disposeNow)
                    Disposed = true;
            }
            if (disposeNow)
            {
                gates.TryRemove(key, out _);
                Semaphore.Dispose();
            }
        }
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
        GateEntry entry;
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var candidate = gates.GetOrAdd(normalizedKey, static _ => new GateEntry());
            if (candidate.TryEnter(ref disposed))
            {
                entry = candidate;
                break;
            }
            gates.TryRemove(new KeyValuePair<string, GateEntry>(normalizedKey, candidate));
        }

        bool entered = false;
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
                entry.Semaphore.Release();
            entry.ReleaseAndDisposeIfPoolDisposed(gates, normalizedKey, ref disposed);
        }
    }

    /// <summary>Disposes idle pooled adapter serialization gates and marks active gates for deferred cleanup.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        foreach (var kv in gates)
            kv.Value.TryDisposeIfIdle(gates, kv.Key);
    }
}
