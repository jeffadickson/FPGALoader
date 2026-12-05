using System.Text.Json.Serialization;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>Railroad result representing either a typed value or a structured <see cref="CommandError"/>.</summary>
/// <typeparam name="T">Payload type on success.</typeparam>
public sealed record CommandResult<T>
{
    /// <summary>Success payload when <see cref="IsSuccess"/> is true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public T? Value { get; init; }

    /// <summary>Failure details when <see cref="IsFailure"/> is true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommandError? Error { get; init; }

    /// <summary>True when the command succeeded with no error.</summary>
    public bool IsSuccess => Error is null;

    /// <summary>True when the command failed with a structured error.</summary>
    [JsonIgnore]
    public bool IsFailure => Error is not null;

    private CommandResult(T? value, CommandError? error)
    {
        Value = value;
        Error = error;
    }

    /// <summary>Constructs a successful result.</summary>
    public static CommandResult<T> Ok(T value) => new(value, null);

    /// <summary>Constructs a failed result.</summary>
    public static CommandResult<T> Fail(CommandError error) =>
        new(default, error ?? throw new ArgumentNullException(nameof(error)));

    /// <summary>Constructs a failed result from code and message.</summary>
    public static CommandResult<T> Fail(string code, string message, string? phase = null, bool outcomeUnknown = false) =>
        new(default, new CommandError(code, message, phase, outcomeUnknown));

    /// <summary>Transforms the success value without executing on failure.</summary>
    public CommandResult<TNext> Map<TNext>(Func<T, TNext> selector) =>
        IsSuccess ? CommandResult<TNext>.Ok(selector(Value!)) : CommandResult<TNext>.Fail(Error!);

    /// <summary>Short-circuits on failure; otherwise invokes the next railroad stage.</summary>
    public CommandResult<TNext> Bind<TNext>(Func<T, CommandResult<TNext>> next) =>
        IsSuccess ? next(Value!) : CommandResult<TNext>.Fail(Error!);

    /// <summary>Short-circuits on failure; otherwise invokes the next asynchronous railroad stage.</summary>
    public Task<CommandResult<TNext>> BindAsync<TNext>(Func<T, Task<CommandResult<TNext>>> next) =>
        IsSuccess ? next(Value!) : Task.FromResult(CommandResult<TNext>.Fail(Error!));

    /// <summary>Validates a predicate on the success value, failing with <paramref name="onFailure"/> when false.</summary>
    public CommandResult<T> Ensure(Func<T, bool> predicate, Func<T, CommandError> onFailure) =>
        IsFailure ? this : predicate(Value!) ? this : Fail(onFailure(Value!));
}
