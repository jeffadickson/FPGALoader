using System.Text.Json;
using System.Text.Json.Serialization;
using RailwayForge;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>
/// Railroad result backed by zero-boxing <see cref="Result{T, TError}"/> from <c>RailwayForge</c>,
/// preserving deterministic JSON wire serialization (<see cref="Value"/> / <see cref="Error"/>).
/// </summary>
/// <typeparam name="T">Payload type on success.</typeparam>
[JsonConverter(typeof(CommandResultJsonConverterFactory))]
public sealed record CommandResult<T>
{
    private readonly Result<T, CommandError> inner;

    /// <summary>Success payload when <see cref="IsSuccess"/> is true.</summary>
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
        if (typeof(T) == typeof(CommandError))
            throw new InvalidOperationException("CommandResult<T> payload type cannot be CommandError.");
        if (inner.IsUninitialized)
            throw new ArgumentException("RailwayForge Result must be initialized.", nameof(inner));
        if (inner.TryGetValue(out CommandError? err) && err is { OutcomeUnknown: true, Recovery: null })
            throw new ArgumentException("OutcomeUnknown failures must include RecoveryReport metadata.", nameof(inner));
        this.inner = inner;
    }

    /// <summary>Exposes the underlying zero-boxing <see cref="Result{T, TError}"/> union.</summary>
    public Result<T, CommandError> ToRailwayResult() => inner;

    /// <summary>Wraps a <see cref="Result{T, TError}"/> into a serializable <see cref="CommandResult{T}"/>.</summary>
    public static CommandResult<T> FromRailwayResult(Result<T, CommandError> result) => new(result);

    /// <summary>
    /// Materializes a <see cref="Result{T, TError}"/> carrying a <see cref="ContextualError{TError}"/>
    /// into a <see cref="CommandResult{T}"/> with preserved context breadcrumbs.
    /// </summary>
    /// <param name="result">The contextual result to convert.</param>
    public static CommandResult<T> FromContextualResult(Result<T, ContextualError<CommandError>> result) =>
        result.TryGetValue(out T? val, out ContextualError<CommandError> err)
            ? Ok(val!)
            : Fail(CommandError.FromContextual(err));

    /// <summary>Implicitly converts a <see cref="Result{T, TError}"/> into a <see cref="CommandResult{T}"/>.</summary>
    public static implicit operator CommandResult<T>(Result<T, CommandError> result) => new(result);

    /// <summary>Implicitly unwraps a <see cref="CommandResult{T}"/> into a <see cref="Result{T, TError}"/>.</summary>
    public static implicit operator Result<T, CommandError>(CommandResult<T> result) => result.inner;

    /// <summary>Constructs a successful result.</summary>
    public static CommandResult<T> Ok(T value) => new(new Result<T, CommandError>(value));

    /// <summary>Constructs a failed result.</summary>
    public static CommandResult<T> Fail(CommandError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(new Result<T, CommandError>(error));
    }

    /// <summary>Constructs a failed result from code and message.</summary>
    public static CommandResult<T> Fail(
        string code,
        string message,
        string? phase = null,
        bool outcomeUnknown = false,
        RecoveryReport? recovery = null) =>
        new(new Result<T, CommandError>(new CommandError(code, message, phase, outcomeUnknown, recovery)));

    /// <summary>Transforms the success value without executing on failure.</summary>
    public CommandResult<TNext> Map<TNext>(Func<T, TNext> selector) =>
        new(inner.Map(selector));

    /// <summary>Transforms the error value while preserving any success payload.</summary>
    public CommandResult<T> MapError(Func<CommandError, CommandError> mapError) =>
        new(inner.MapError(mapError));

    /// <summary>Short-circuits on failure; otherwise invokes the next railroad stage.</summary>
    public CommandResult<TNext> Bind<TNext>(Func<T, CommandResult<TNext>> next) =>
        new(inner.Bind(val => next(val).inner));

    /// <summary>Short-circuits on failure; otherwise invokes the next <see cref="Task"/> railroad stage.</summary>
    public async Task<CommandResult<TNext>> BindAsync<TNext>(Func<T, Task<CommandResult<TNext>>> next) =>
        new(await inner.BindAsync(async val => (await next(val).ConfigureAwait(false)).inner).ConfigureAwait(false));

    /// <summary>Short-circuits on failure; otherwise invokes the next <see cref="ValueTask"/> railroad stage.</summary>
    public async ValueTask<CommandResult<TNext>> BindValueTaskAsync<TNext>(Func<T, ValueTask<CommandResult<TNext>>> next)
    {
        if (inner.TryGetValue(out T? val, out CommandError? err))
            return await next(val).ConfigureAwait(false);
        return CommandResult<TNext>.Fail(err!);
    }

    /// <summary>Asynchronously transforms the success value via a <see cref="Task"/> selector.</summary>
    public async Task<CommandResult<TNext>> MapAsync<TNext>(Func<T, Task<TNext>> selector) =>
        new(await inner.MapAsync(selector).ConfigureAwait(false));

    /// <summary>Asynchronously transforms the success value via a <see cref="ValueTask"/> selector.</summary>
    public async ValueTask<CommandResult<TNext>> MapValueTaskAsync<TNext>(Func<T, ValueTask<TNext>> selector)
    {
        if (inner.TryGetValue(out T? val, out CommandError? err))
            return CommandResult<TNext>.Ok(await selector(val).ConfigureAwait(false));
        return CommandResult<TNext>.Fail(err!);
    }

    /// <summary>Validates a predicate on the success value, failing with <paramref name="onFailure"/> when false.</summary>
    public CommandResult<T> Ensure(Func<T, bool> predicate, Func<T, CommandError> onFailure) =>
        new(inner.Ensure(predicate, onFailure));

    /// <summary>Validates a predicate on the success value, failing with <paramref name="error"/> when false.</summary>
    public CommandResult<T> Ensure(Func<T, bool> predicate, CommandError error) =>
        new(inner.Ensure(predicate, error));

    /// <summary>Executes <paramref name="action"/> when successful and returns the original result unchanged.</summary>
    public CommandResult<T> Tap(Action<T> action) =>
        new(inner.Tap(action));

    /// <summary>Asynchronously executes <paramref name="action"/> when successful and returns the original result unchanged.</summary>
    public async Task<CommandResult<T>> TapAsync(Func<T, Task> action) =>
        new(await inner.TapAsync(action).ConfigureAwait(false));

    /// <summary>Executes <paramref name="action"/> when failed and returns the original result unchanged.</summary>
    public CommandResult<T> TapError(Action<CommandError> action) =>
        new(inner.TapError(action));

    /// <summary>Projects either the success value or error into <typeparamref name="TOut"/>.</summary>
    public TOut Match<TOut>(Func<T, TOut> onOk, Func<CommandError, TOut> onError) =>
        inner.Match(onOk, onError);

    /// <summary>Attempts recovery from a failure by invoking <paramref name="recover"/>.</summary>
    public CommandResult<T> OrElse(Func<CommandError, CommandResult<T>> recover) =>
        new(inner.OrElse(err => recover(err).inner));

    /// <summary>Returns the success value or computes a fallback value from the error.</summary>
    public T Recover(Func<CommandError, T> fallback) =>
        inner.Recover(fallback);

    /// <summary>Returns the success value or <paramref name="fallbackValue"/> when failed.</summary>
    public T Recover(T fallbackValue) =>
        inner.Recover(fallbackValue);

    /// <summary>
    /// Attaches a context breadcrumb when this result is a failure; returns <c>this</c> with zero allocation on success.
    /// </summary>
    /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
    public CommandResult<T> WithContext(string context) =>
        inner.TryGetValue(out _, out CommandError? err)
            ? this
            : Fail(err!.WithContext(context));

    /// <summary>
    /// Attaches a context breadcrumb with structured metadata when this result is a failure;
    /// returns <c>this</c> with zero allocation on success.
    /// </summary>
    /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
    /// <param name="metadata">Structured key-value metadata attached to the breadcrumb frame.</param>
    public CommandResult<T> WithContext(string context, params ReadOnlySpan<ErrorMetadata> metadata) =>
        inner.TryGetValue(out _, out CommandError? err)
            ? this
            : Fail(err!.WithContext(context, metadata));

    /// <summary>
    /// Lazily attaches a context breadcrumb when this result is a failure; never invokes
    /// <paramref name="contextFactory"/> on success.
    /// </summary>
    /// <param name="contextFactory">Factory producing the breadcrumb message on failure.</param>
    public CommandResult<T> WithContext(Func<string> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        return inner.TryGetValue(out _, out CommandError? err)
            ? this
            : Fail(err!.WithContext(contextFactory()));
    }
}

/// <summary>
/// C# 15 <see cref="Task{TResult}"/> and <see cref="ValueTask{TResult}"/> railroad combinators for
/// <see cref="CommandResult{T}"/>, delegating to <c>RailwayForge.ResultCombinators</c>.
/// </summary>
public static class CommandResultExtensions
{
    extension<T>(Task<CommandResult<T>> task)
    {
        /// <summary>Maps the awaited result's success value synchronously.</summary>
        public async Task<CommandResult<TNext>> MapAsync<TNext>(Func<T, TNext> selector) =>
            (await task.ConfigureAwait(false)).Map(selector);

        /// <summary>Maps the awaited result's success value asynchronously.</summary>
        public async Task<CommandResult<TNext>> MapAsync<TNext>(Func<T, Task<TNext>> selector) =>
            await (await task.ConfigureAwait(false)).MapAsync(selector).ConfigureAwait(false);

        /// <summary>Maps the awaited result's error value.</summary>
        public async Task<CommandResult<T>> MapErrorAsync(Func<CommandError, CommandError> mapError) =>
            (await task.ConfigureAwait(false)).MapError(mapError);

        /// <summary>Binds the awaited result synchronously to the next railroad stage.</summary>
        public async Task<CommandResult<TNext>> BindAsync<TNext>(Func<T, CommandResult<TNext>> next) =>
            (await task.ConfigureAwait(false)).Bind(next);

        /// <summary>Binds the awaited result asynchronously to the next <see cref="Task"/> railroad stage.</summary>
        public async Task<CommandResult<TNext>> BindAsync<TNext>(Func<T, Task<CommandResult<TNext>>> next) =>
            await (await task.ConfigureAwait(false)).BindAsync(next).ConfigureAwait(false);

        /// <summary>Binds the awaited result asynchronously to a <see cref="ValueTask"/> railroad stage.</summary>
        public async Task<CommandResult<TNext>> BindValueTaskAsync<TNext>(Func<T, ValueTask<CommandResult<TNext>>> next) =>
            await (await task.ConfigureAwait(false)).BindValueTaskAsync(next).ConfigureAwait(false);

        /// <summary>Validates <paramref name="predicate"/> on the awaited success value.</summary>
        public async Task<CommandResult<T>> EnsureAsync(Func<T, bool> predicate, Func<T, CommandError> onFailure) =>
            (await task.ConfigureAwait(false)).Ensure(predicate, onFailure);

        /// <summary>Validates <paramref name="predicate"/> on the awaited success value.</summary>
        public async Task<CommandResult<T>> EnsureAsync(Func<T, bool> predicate, CommandError error) =>
            (await task.ConfigureAwait(false)).Ensure(predicate, error);

        /// <summary>Executes <paramref name="action"/> on the awaited success value.</summary>
        public async Task<CommandResult<T>> TapAsync(Action<T> action) =>
            (await task.ConfigureAwait(false)).Tap(action);

        /// <summary>Asynchronously executes <paramref name="action"/> on the awaited success value.</summary>
        public async Task<CommandResult<T>> TapAsync(Func<T, Task> action) =>
            await (await task.ConfigureAwait(false)).TapAsync(action).ConfigureAwait(false);

        /// <summary>Executes <paramref name="action"/> on the awaited error value.</summary>
        public async Task<CommandResult<T>> TapErrorAsync(Action<CommandError> action) =>
            (await task.ConfigureAwait(false)).TapError(action);

        /// <summary>Matches the awaited result into <typeparamref name="TOut"/>.</summary>
        public async Task<TOut> MatchAsync<TOut>(Func<T, TOut> onOk, Func<CommandError, TOut> onError) =>
            (await task.ConfigureAwait(false)).Match(onOk, onError);

        /// <summary>Recovers from an awaited failure via <paramref name="recover"/>.</summary>
        public async Task<CommandResult<T>> OrElseAsync(Func<CommandError, CommandResult<T>> recover) =>
            (await task.ConfigureAwait(false)).OrElse(recover);

        /// <summary>Recovers a fallback value from an awaited failed result.</summary>
        public async Task<T> RecoverAsync(Func<CommandError, T> fallback) =>
            (await task.ConfigureAwait(false)).Recover(fallback);

        /// <summary>Attaches a context breadcrumb if the awaited result failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        public async Task<CommandResult<T>> WithContextAsync(string context) =>
            (await task.ConfigureAwait(false)).WithContext(context);

        /// <summary>Attaches a context breadcrumb with one metadata entry if the awaited result failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        public async Task<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1);

        /// <summary>Attaches a context breadcrumb with two metadata entries if the awaited result failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        /// <param name="m2">Second structured metadata entry.</param>
        public async Task<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1, ErrorMetadata m2) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1, m2);

        /// <summary>Attaches a context breadcrumb with three metadata entries if the awaited result failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        /// <param name="m2">Second structured metadata entry.</param>
        /// <param name="m3">Third structured metadata entry.</param>
        public async Task<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1, ErrorMetadata m2, ErrorMetadata m3) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1, m2, m3);

        /// <summary>Lazily attaches a context breadcrumb if the awaited result failed.</summary>
        /// <param name="contextFactory">Factory producing the breadcrumb message on failure.</param>
        public async Task<CommandResult<T>> WithContextAsync(Func<string> contextFactory) =>
            (await task.ConfigureAwait(false)).WithContext(contextFactory);
    }

    extension<T>(ValueTask<CommandResult<T>> task)
    {
        /// <summary>Maps the awaited <see cref="ValueTask{TResult}"/> success value synchronously.</summary>
        public async ValueTask<CommandResult<TNext>> MapAsync<TNext>(Func<T, TNext> selector) =>
            (await task.ConfigureAwait(false)).Map(selector);

        /// <summary>Maps the awaited <see cref="ValueTask{TResult}"/> success value asynchronously.</summary>
        public async ValueTask<CommandResult<TNext>> MapAsync<TNext>(Func<T, ValueTask<TNext>> selector) =>
            await (await task.ConfigureAwait(false)).MapValueTaskAsync(selector).ConfigureAwait(false);

        /// <summary>Maps the awaited <see cref="ValueTask{TResult}"/> error value.</summary>
        public async ValueTask<CommandResult<T>> MapErrorAsync(Func<CommandError, CommandError> mapError) =>
            (await task.ConfigureAwait(false)).MapError(mapError);

        /// <summary>Binds the awaited <see cref="ValueTask{TResult}"/> synchronously to the next railroad stage.</summary>
        public async ValueTask<CommandResult<TNext>> BindAsync<TNext>(Func<T, CommandResult<TNext>> next) =>
            (await task.ConfigureAwait(false)).Bind(next);

        /// <summary>Binds the awaited <see cref="ValueTask{TResult}"/> asynchronously to the next <see cref="ValueTask"/> railroad stage.</summary>
        public async ValueTask<CommandResult<TNext>> BindAsync<TNext>(Func<T, ValueTask<CommandResult<TNext>>> next) =>
            await (await task.ConfigureAwait(false)).BindValueTaskAsync(next).ConfigureAwait(false);

        /// <summary>Binds the awaited <see cref="ValueTask{TResult}"/> asynchronously to a <see cref="Task"/> railroad stage.</summary>
        public async Task<CommandResult<TNext>> BindTaskAsync<TNext>(Func<T, Task<CommandResult<TNext>>> next) =>
            await (await task.ConfigureAwait(false)).BindAsync(next).ConfigureAwait(false);

        /// <summary>Validates <paramref name="predicate"/> on the awaited <see cref="ValueTask{TResult}"/> success value.</summary>
        public async ValueTask<CommandResult<T>> EnsureAsync(Func<T, bool> predicate, Func<T, CommandError> onFailure) =>
            (await task.ConfigureAwait(false)).Ensure(predicate, onFailure);

        /// <summary>Validates <paramref name="predicate"/> on the awaited <see cref="ValueTask{TResult}"/> success value.</summary>
        public async ValueTask<CommandResult<T>> EnsureAsync(Func<T, bool> predicate, CommandError error) =>
            (await task.ConfigureAwait(false)).Ensure(predicate, error);

        /// <summary>Executes <paramref name="action"/> on the awaited <see cref="ValueTask{TResult}"/> success value.</summary>
        public async ValueTask<CommandResult<T>> TapAsync(Action<T> action) =>
            (await task.ConfigureAwait(false)).Tap(action);

        /// <summary>Executes <paramref name="action"/> on the awaited <see cref="ValueTask{TResult}"/> error value.</summary>
        public async ValueTask<CommandResult<T>> TapErrorAsync(Action<CommandError> action) =>
            (await task.ConfigureAwait(false)).TapError(action);

        /// <summary>Asynchronously executes <paramref name="action"/> on the awaited <see cref="ValueTask{TResult}"/> error value.</summary>
        public async ValueTask<CommandResult<T>> TapErrorAsync(Func<CommandError, ValueTask> action)
        {
            var r = await task.ConfigureAwait(false);
            if (r.IsFailure)
                await action(r.Error!).ConfigureAwait(false);
            return r;
        }

        /// <summary>Matches the awaited <see cref="ValueTask{TResult}"/> result into <typeparamref name="TOut"/>.</summary>
        public async ValueTask<TOut> MatchAsync<TOut>(Func<T, TOut> onOk, Func<CommandError, TOut> onError) =>
            (await task.ConfigureAwait(false)).Match(onOk, onError);

        /// <summary>Recovers from an awaited <see cref="ValueTask{TResult}"/> failure via <paramref name="recover"/>.</summary>
        public async ValueTask<CommandResult<T>> OrElseAsync(Func<CommandError, CommandResult<T>> recover) =>
            (await task.ConfigureAwait(false)).OrElse(recover);

        /// <summary>Recovers a fallback value from a failed <see cref="ValueTask{TResult}"/> result.</summary>
        public async ValueTask<T> RecoverAsync(Func<CommandError, T> fallback) =>
            (await task.ConfigureAwait(false)).Recover(fallback);

        /// <summary>Attaches a context breadcrumb if the awaited <see cref="ValueTask{TResult}"/> failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        public async ValueTask<CommandResult<T>> WithContextAsync(string context) =>
            (await task.ConfigureAwait(false)).WithContext(context);

        /// <summary>Attaches a context breadcrumb with one metadata entry if the awaited <see cref="ValueTask{TResult}"/> failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        public async ValueTask<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1);

        /// <summary>Attaches a context breadcrumb with two metadata entries if the awaited <see cref="ValueTask{TResult}"/> failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        /// <param name="m2">Second structured metadata entry.</param>
        public async ValueTask<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1, ErrorMetadata m2) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1, m2);

        /// <summary>Attaches a context breadcrumb with three metadata entries if the awaited <see cref="ValueTask{TResult}"/> failed.</summary>
        /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
        /// <param name="m1">First structured metadata entry.</param>
        /// <param name="m2">Second structured metadata entry.</param>
        /// <param name="m3">Third structured metadata entry.</param>
        public async ValueTask<CommandResult<T>> WithContextAsync(string context, ErrorMetadata m1, ErrorMetadata m2, ErrorMetadata m3) =>
            (await task.ConfigureAwait(false)).WithContext(context, m1, m2, m3);

        /// <summary>Lazily attaches a context breadcrumb if the awaited <see cref="ValueTask{TResult}"/> failed.</summary>
        /// <param name="contextFactory">Factory producing the breadcrumb message on failure.</param>
        public async ValueTask<CommandResult<T>> WithContextAsync(Func<string> contextFactory) =>
            (await task.ConfigureAwait(false)).WithContext(contextFactory);
    }
}

/// <summary>
/// Custom JSON converter factory for <see cref="CommandResult{T}"/> that preserves zero/false value-type
/// payloads on success while omitting <c>Value</c> for <see cref="Unit"/> results and failure payloads.
/// </summary>
public sealed class CommandResultJsonConverterFactory : JsonConverterFactory
{
    /// <inheritdoc />
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(CommandResult<>);

    /// <inheritdoc />
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        Type payloadType = typeToConvert.GetGenericArguments()[0];
        Type converterType = typeof(CommandResultJsonConverter<>).MakeGenericType(payloadType);
        return (JsonConverter)Activator.CreateInstance(converterType)!;
    }

    private sealed class CommandResultJsonConverter<T> : JsonConverter<CommandResult<T>>
    {
        public override CommandResult<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException($"Expected JSON object for CommandResult<{typeof(T).Name}>.");

            bool? isSuccess = null;
            bool hasValue = false;
            T? value = default;
            CommandError? error = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name.");

                string propName = reader.GetString()!;
                reader.Read();

                if (string.Equals(propName, nameof(CommandResult<T>.IsSuccess), StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                        throw new JsonException($"Expected boolean for '{nameof(CommandResult<T>.IsSuccess)}'.");
                    isSuccess = reader.GetBoolean();
                }
                else if (string.Equals(propName, nameof(CommandResult<T>.Value), StringComparison.OrdinalIgnoreCase))
                {
                    hasValue = reader.TokenType != JsonTokenType.Null;
                    value = JsonSerializer.Deserialize<T>(ref reader, options);
                }
                else if (string.Equals(propName, nameof(CommandResult<T>.Error), StringComparison.OrdinalIgnoreCase))
                {
                    error = JsonSerializer.Deserialize<CommandError>(ref reader, options);
                }
                else
                {
                    reader.Skip();
                }
            }

            if (isSuccess == true)
            {
                if (typeof(T) == typeof(Unit))
                    return CommandResult<T>.Ok((T)(object)Unit.Value);
                if (hasValue || value is not null || default(T) is null)
                    return CommandResult<T>.Ok(value!);
                return CommandResult<T>.Ok(default!);
            }

            return CommandResult<T>.Fail(error ?? CommandError.Execution("deserialized_failure", "Command failed."));
        }

        public override void Write(Utf8JsonWriter writer, CommandResult<T> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();

            if (value.IsSuccess)
            {
                if (typeof(T) != typeof(Unit) && value.Value is { } payload)
                {
                    string valueProp = options.PropertyNamingPolicy?.ConvertName(nameof(CommandResult<T>.Value))
                        ?? nameof(CommandResult<T>.Value);
                    writer.WritePropertyName(valueProp);
                    JsonSerializer.Serialize(writer, payload, options);
                }
            }
            else if (value.Error is { } err)
            {
                string errorProp = options.PropertyNamingPolicy?.ConvertName(nameof(CommandResult<T>.Error))
                    ?? nameof(CommandResult<T>.Error);
                writer.WritePropertyName(errorProp);
                JsonSerializer.Serialize(writer, err, options);
            }

            string isSuccessProp = options.PropertyNamingPolicy?.ConvertName(nameof(CommandResult<T>.IsSuccess))
                ?? nameof(CommandResult<T>.IsSuccess);
            writer.WriteBoolean(isSuccessProp, value.IsSuccess);
            writer.WriteEndObject();
        }
    }
}
