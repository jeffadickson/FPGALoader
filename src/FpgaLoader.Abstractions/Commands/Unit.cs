namespace FpgaLoader.Abstractions.Commands;

/// <summary>Represents a void payload for commands with no return value.</summary>
public readonly record struct Unit
{
    /// <summary>Singleton <see cref="Unit"/> value.</summary>
    public static Unit Value => default;
}
