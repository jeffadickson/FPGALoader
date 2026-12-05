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
public sealed record CommandError(
    string Code,
    string Message,
    string? Phase = null,
    bool OutcomeUnknown = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecoveryReport? Recovery = null)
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
}
