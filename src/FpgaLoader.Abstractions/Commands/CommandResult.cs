using System.Text.Json.Serialization;
using RailwayForge;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>
/// Railroad result backed by zero-boxing <see cref="Result{T, TError}"/> from <c>RailwayForge</c>,
/// preserving deterministic JSON wire serialization (<see cref="Value"/> / <see cref="Error"/>).
/// </summary>
/// <typeparam name="T">Payload type on success.</typeparam>
public sealed record CommandResult<T>
{
    private readonly Result<T, CommandError> inner;

    /// <summary>Success payload when <see cref="IsSuccess"/> is true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public T? Value => inner.TryGetValue(out T? value) ? value : default;

    /// <summary>Failure details when <see cref="IsFailure"/> is true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommandError? Error => inner.TryGetValue(out CommandError? error) ? error : null;

    /// <summary>True when the command succeeded with no error.</summary>
    public bool IsSuccess => inner.IsOk;

    /// <summary>True when the command failed with a structured error.</summary>
    [JsonIgnore]
    public bool IsFailure => inner.IsError;

    private CommandResult(Result<T, CommandError> inner)
    {
        if (inner.IsUninitialized)
            throw new ArgumentException("RailwayForge Result must be initialized.", nameof(inner));
        this.inner = inner;
    }

    /// <summary>Exposes the underlying zero-boxing <see cref="Result{T, TError}"/> union.</summary>
    public Result<T, CommandError> ToRailwayResult() => inner;

    /// <summary>Wraps a <see cref="Result{T, TError}"/> into a serializable <see cref="CommandResult{T}"/>.</summary>
    public static CommandResult<T> FromRailwayResult(Result<T, CommandError> result) => new(result);

    /// <summary>Implicitly converts a <see cref="Result{T, TError}"/> into a <see cref="CommandResult{T}"/>.</summary>
    public static implicit operator CommandResult<T>(Result<T, CommandError> result) => new(result);

    /// <summary>Implicitly unwraps a <see cref="CommandResult{T}"/> into a <see cref="Result{T, TError}"/>.</summary>
    public static implicit operator Result<T, CommandError>(CommandResult<T> result) => result.inner;

    /// <summary>Constructs a successful result.</summary>
    public static CommandResult<T> Ok(T value) => new(new Result<T, CommandError>(value));

    /// <summary>Constructs a failed result.</summary>
    public static CommandResult<T> Fail(CommandError error) =>
        new(new Result<T, CommandError>(error ?? throw new ArgumentNullException(nameof(error))));

    /// <summary>Constructs a failed result from code and message.</summary>
    public static CommandResult<T> Fail(string code, string message, string? phase = null, bool outcomeUnknown = false) =>
        new(new Result<T, CommandError>(new CommandError(code, message, phase, outcomeUnknown)));

    /// <summary>Transforms the success value without executing on failure.</summary>
    public CommandResult<TNext> Map<TNext>(Func<T, TNext> selector) =>
        new(inner.Map(selector));

    /// <summary>Short-circuits on failure; otherwise invokes the next railroad stage.</summary>
    public CommandResult<TNext> Bind<TNext>(Func<T, CommandResult<TNext>> next) =>
        inner.TryGetValue(out T? val, out CommandError? err) ? next(val) : CommandResult<TNext>.Fail(err!);

    /// <summary>Short-circuits on failure; otherwise invokes the next asynchronous railroad stage.</summary>
    public Task<CommandResult<TNext>> BindAsync<TNext>(Func<T, Task<CommandResult<TNext>>> next) =>
        inner.TryGetValue(out T? val, out CommandError? err) ? next(val) : Task.FromResult(CommandResult<TNext>.Fail(err!));

    /// <summary>Validates a predicate on the success value, failing with <paramref name="onFailure"/> when false.</summary>
    public CommandResult<T> Ensure(Func<T, bool> predicate, Func<T, CommandError> onFailure) =>
        new(inner.Ensure(predicate, onFailure));
}
