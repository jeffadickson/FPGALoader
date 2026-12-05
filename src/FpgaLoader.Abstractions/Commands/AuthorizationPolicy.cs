using System.Security.Cryptography;
using System.Text;

namespace FpgaLoader.Abstractions.Commands;

/// <summary>Risk tier governing whether a command may mutate volatile, persistent, raw, or irreversible target state.</summary>
public enum AuthorizationTier
{
    /// <summary>Read-only discovery, inspection, register reads, and flash dumps.</summary>
    ReadOnly = 0,

    /// <summary>Volatile SRAM loading or target reset.</summary>
    VolatileWrite = 1,

    /// <summary>Persistent external/internal flash erase, program, or protection changes.</summary>
    PersistentWrite = 2,

    /// <summary>Arbitrary raw JTAG / SVF / SAMPLE scans.</summary>
    RawJtag = 3,

    /// <summary>Active pin-driving EXTEST boundary scans.</summary>
    BoundaryDrive = 4,

    /// <summary>Irreversible OTP / NVCM / eFuse programming.</summary>
    IrreversibleFuse = 5,
}

/// <summary>Host-level authorization policy enforced before any adapter is opened.</summary>
public sealed record HostAuthorizationPolicy(
    bool AllowVolatileWrite = false,
    bool AllowPersistentWrite = false,
    bool AllowRawJtag = false,
    bool AllowBoundaryDrive = false,
    bool AllowIrreversibleFuse = false,
    string? IrreversibleConfirmationToken = null)
{
    /// <summary>Read-only policy permitting only inspection and discovery.</summary>
    public static HostAuthorizationPolicy ReadOnlyOnly { get; } = new();

    /// <summary>Permissive policy for interactive local CLI runs where the user explicitly chose the command.</summary>
    public static HostAuthorizationPolicy InteractiveCli { get; } = new(
        AllowVolatileWrite: true,
        AllowPersistentWrite: true,
        AllowRawJtag: true,
        AllowBoundaryDrive: false,
        AllowIrreversibleFuse: false);

    /// <summary>Checks whether <paramref name="tier"/> is permitted by this policy.</summary>
    public CommandResult<Unit> Authorize(AuthorizationTier tier, string operationName, string? confirmationToken = null)
    {
        return tier switch
        {
            AuthorizationTier.ReadOnly => CommandResult<Unit>.Ok(Unit.Value),
            AuthorizationTier.VolatileWrite when !AllowVolatileWrite => CommandResult<Unit>.Fail(
                CommandError.Authorization("volatile_write_disabled",
                    $"Operation '{operationName}' requires volatile write authorization (--enable-sram / AllowVolatileWrite).")),
            AuthorizationTier.PersistentWrite when !AllowPersistentWrite => CommandResult<Unit>.Fail(
                CommandError.Authorization("persistent_write_disabled",
                    $"Operation '{operationName}' requires persistent flash write authorization (--enable-flash / AllowPersistentWrite).")),
            AuthorizationTier.RawJtag when !AllowRawJtag => CommandResult<Unit>.Fail(
                CommandError.Authorization("raw_jtag_disabled",
                    $"Operation '{operationName}' requires raw JTAG authorization (--allow-raw-jtag / AllowRawJtag).")),
            AuthorizationTier.BoundaryDrive when !AllowBoundaryDrive => CommandResult<Unit>.Fail(
                CommandError.Authorization("boundary_drive_disabled",
                    $"Operation '{operationName}' requires boundary-drive authorization (--allow-drive / AllowBoundaryDrive).")),
            AuthorizationTier.VolatileWrite or AuthorizationTier.PersistentWrite or AuthorizationTier.RawJtag or AuthorizationTier.BoundaryDrive =>
                CommandResult<Unit>.Ok(Unit.Value),
            AuthorizationTier.IrreversibleFuse when !AllowIrreversibleFuse => CommandResult<Unit>.Fail(
                CommandError.Authorization("otp_disabled",
                    $"Operation '{operationName}' targets irreversible OTP/NVCM/eFuse memory and is disabled by policy.")),
            AuthorizationTier.IrreversibleFuse when !TokensEqualFixedTime(IrreversibleConfirmationToken, confirmationToken) =>
                CommandResult<Unit>.Fail(CommandError.Authorization("otp_confirmation_mismatch",
                    $"Operation '{operationName}' requires an explicit matching OTP confirmation token.")),
            AuthorizationTier.IrreversibleFuse => CommandResult<Unit>.Ok(Unit.Value),
            _ => CommandResult<Unit>.Fail(CommandError.Authorization("unsupported_authorization_tier",
                $"Operation '{operationName}' specifies unsupported authorization tier '{tier}'.")),
        };
    }

    private static bool TokensEqualFixedTime(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
            return false;
        Span<byte> h1 = stackalloc byte[32];
        Span<byte> h2 = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(expected), h1);
        SHA256.HashData(Encoding.UTF8.GetBytes(actual), h2);
        return CryptographicOperations.FixedTimeEquals(h1, h2);
    }
}
