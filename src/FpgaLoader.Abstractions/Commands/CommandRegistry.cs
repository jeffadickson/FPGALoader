using System.Collections.Concurrent;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>Metadata describing a shared typed command registered across CLI, compat CLI, JSON, and MCP surfaces.</summary>
/// <param name="Id">Stable dotted command identifier (e.g., <c>programmer.sram.load</c>).</param>
/// <param name="Category">Logical subsystem such as <c>catalog</c>, <c>usb</c>, <c>chain</c>, <c>sram</c>, or <c>flash</c>.</param>
/// <param name="Description">Concise description of the command's purpose.</param>
/// <param name="RequiredTier">Minimum host authorization tier required to execute.</param>
/// <param name="RecoveryPolicy">Documented undo, preservation, or reconciliation behavior.</param>
/// <param name="StrictDocIds">StrictDoc requirement IDs traced by this command.</param>
public sealed record CommandDescriptor(
    string Id,
    string Category,
    string Description,
    AuthorizationTier RequiredTier,
    string RecoveryPolicy,
    string[] StrictDocIds);

/// <summary>Shared typed command contract implemented once and invoked by all UI and transport adapters.</summary>
/// <typeparam name="TRequest">Typed request payload.</typeparam>
/// <typeparam name="TResponse">Typed response payload.</typeparam>
public interface ITypedCommand<in TRequest, TResponse>
{
    /// <summary>Stable descriptor for discovery, help generation, and traceability.</summary>
    CommandDescriptor Descriptor { get; }

    /// <summary>Executes validation, authorization, planning, and execution using railroad short-circuiting.</summary>
    Task<CommandResult<TResponse>> ExecuteAsync(TRequest request, CancellationToken cancellationToken);
}

/// <summary>Central registry of shared typed commands for introspection across CLI, compat CLI, JSON, and MCP.</summary>
public sealed class CommandRegistry
{
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed record Entry(CommandDescriptor Descriptor, object Handler);

    /// <summary>Registers a typed command once by its stable identifier.</summary>
    public void Register<TRequest, TResponse>(ITypedCommand<TRequest, TResponse> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Descriptor.Id))
            throw new ArgumentException("Command descriptor ID must be non-empty.", nameof(command));
        if (!entries.TryAdd(command.Descriptor.Id, new Entry(command.Descriptor, command)))
            throw new InvalidOperationException($"Command '{command.Descriptor.Id}' is already registered.");
    }

    /// <summary>Lists all registered command descriptors in deterministic ID order.</summary>
    public CommandDescriptor[] List() =>
        entries.Values.Select(e => e.Descriptor).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();

    /// <summary>Looks up a descriptor by stable command ID.</summary>
    public CommandDescriptor? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : entries.TryGetValue(id, out var entry) ? entry.Descriptor : null;

    /// <summary>Dispatches a registered typed command by ID.</summary>
    public Task<CommandResult<TResponse>> ExecuteAsync<TRequest, TResponse>(
        string? id, TRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || !entries.TryGetValue(id, out var entry))
            return Task.FromResult(CommandResult<TResponse>.Fail("unknown_command", $"No command '{id}' is registered.", "validate"));
        if (request is null)
            return Task.FromResult(CommandResult<TResponse>.Fail("invalid_request", $"Command '{id}' requires a non-null request payload.", "validate"));
        if (entry.Handler is not ITypedCommand<TRequest, TResponse> typed)
            return Task.FromResult(CommandResult<TResponse>.Fail("invalid_command_signature",
                $"Command '{id}' does not accept {typeof(TRequest).Name} -> {typeof(TResponse).Name}.", "validate"));
        cancellationToken.ThrowIfCancellationRequested();
        return typed.ExecuteAsync(request, cancellationToken);
    }
}
