using System.Collections.Concurrent;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>
/// Serializes hardware operations sharing the same adapter endpoint key while allowing independent adapters
/// to execute concurrently (FPL-001).
/// </summary>
public sealed class AdapterSessionPool
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    /// <summary>Builds a stable lock key for an adapter connection.</summary>
    public static string KeyFor(string kind, string endpoint) =>
        $"{kind.Trim().ToLowerInvariant()}:{endpoint.Trim()}";

    /// <summary>Executes an asynchronous operation while holding exclusive ownership of <paramref name="adapterKey"/>.</summary>
    public async Task<T> ExecuteExclusiveAsync<T>(
        string adapterKey,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterKey);
        ArgumentNullException.ThrowIfNull(operation);

        var gate = gates.GetOrAdd(adapterKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
