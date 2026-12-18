using System.Text.Json.Serialization;
using RailwayForge;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>Recovery metadata attached when a hardware mutation fails or times out mid-operation (FPL-002).</summary>
/// <param name="Operation">Logical operation that became ambiguous.</param>
/// <param name="AffectedOffset">Starting byte offset of the possibly mutated region.</param>
/// <param name="AffectedLength">Byte length of the possibly mutated region.</param>
/// <param name="LastConfirmedOffset">Highest byte offset confirmed complete prior to failure, if any.</param>
/// <param name="Guidance">Operator instructions for safe reconciliation without automatic replay.</param>
public sealed record RecoveryReport(
    string Operation,
    long? AffectedOffset,
    long? AffectedLength,
    long? LastConfirmedOffset,
    string Guidance);

/// <summary>Structured error returned by every failed command stage, implementing <see cref="IForgeError"/>.</summary>
/// <param name="Code">Stable machine-readable error code.</param>
/// <param name="Message">Actionable human-readable diagnostic.</param>
/// <param name="Phase">Pipeline phase in which the error occurred (validate, authorize, plan, acquire, execute, reconcile).</param>
/// <param name="OutcomeUnknown">True if a write/erase was dispatched and its hardware outcome could not be confirmed.</param>
/// <param name="Recovery">Optional recovery instructions when <see cref="OutcomeUnknown"/> is true.</param>
/// <param name="Context">Optional ordered diagnostic context breadcrumbs from outermost to innermost stage.</param>
public sealed record CommandError(
    string Code,
    string Message,
    string? Phase = null,
    bool OutcomeUnknown = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecoveryReport? Recovery = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Context = null)
    : IForgeError
{
    /// <summary>Creates a validation-phase error.</summary>
    public static CommandError Validation(string code, string message) =>
        new(code, message, "validate");

    /// <summary>Creates an authorization-phase error.</summary>
    public static CommandError Authorization(string code, string message) =>
        new(code, message, "authorize");

    /// <summary>Creates an execution-phase error.</summary>
    public static CommandError Execution(string code, string message) =>
        new(code, message, "execute");

    /// <summary>Creates an unknown-outcome execution error prohibiting automatic replay.</summary>
    public static CommandError UnknownOutcome(string code, string message, RecoveryReport recovery) =>
        new(code, message, "execute", OutcomeUnknown: true, Recovery: recovery);

    /// <summary>
    /// Prepends a formatted <see cref="RailwayForge.ErrorContextFrame"/> breadcrumb to this error while
    /// preserving <see cref="Code"/>, <see cref="Message"/>, <see cref="Phase"/>, <see cref="OutcomeUnknown"/>,
    /// and <see cref="Recovery"/>.
    /// </summary>
    /// <param name="context">Human-readable description of the enclosing operation or stage.</param>
    /// <param name="metadata">Optional structured key-value metadata attached to the breadcrumb frame.</param>
    public CommandError WithContext(string context, params ReadOnlySpan<ErrorMetadata> metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        string frame = new ContextualError<CommandError>(this, context, metadata).ContextFrames[0].FormatFrame();
        if (Context is not { Count: > 0 })
            return this with { Context = [frame] };

        var nextFrames = new string[Context.Count + 1];
        nextFrames[0] = frame;
        for (int i = 0; i < Context.Count; i++)
            nextFrames[i + 1] = Context[i];
        return this with { Context = nextFrames };
    }

    /// <summary>
    /// Materializes a <see cref="RailwayForge.ContextualError{TError}"/> trail onto its underlying
    /// <see cref="CommandError"/> cause, preserving outermost-first frame ordering and all cause metadata.
    /// </summary>
    /// <param name="contextual">The contextual error returned by a <c>RailwayForge</c> pipeline.</param>
    public static CommandError FromContextual(ContextualError<CommandError> contextual)
    {
        var frames = contextual.ContextFrames;
        if (frames.Count == 0)
            return contextual.Cause;

        var existing = contextual.Cause.Context;
        int existingCount = existing?.Count ?? 0;
        var merged = new string[frames.Count + existingCount];
        for (int i = 0; i < frames.Count; i++)
            merged[i] = frames[i].FormatFrame();
        for (int i = 0; i < existingCount; i++)
            merged[frames.Count + i] = existing![i];
        return contextual.Cause with { Context = merged };
    }
}
