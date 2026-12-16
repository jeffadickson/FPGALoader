using LogForge.StaticLogger;

namespace FpgaLoader.Commands;

/// <summary>Host telemetry options backed by <c>LogForge.StaticLogger</c> (FPL-009).</summary>
public sealed record LogForgeOptions(
    StaticLogLevel MinimumLevel = StaticLogLevel.Info,
    string? FilePath = null,
    string? TcpEndpoint = null,
    string? UdpEndpoint = null,
    string? FilterSpec = null,
    bool EnableBacktrace = false,
    int BacktraceCapacity = 64);

/// <summary>
/// Configures zero-overhead <c>LogForge.StaticLogger</c> telemetry for FPGALoader hosts while keeping
/// stdout strictly isolated for JSON and MCP protocol messages.
/// </summary>
public static class LogForgeTelemetry
{
    /// <summary>Configures <see cref="Log"/> with optional NDJSON file, TCP, UDP, and backtrace sinks.</summary>
    public static void ConfigureHost(LogForgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Log.Configure(cfg =>
        {
            cfg.Application = "FPGALoader";
            cfg.Enabled = true;
            cfg.MinimumLevel = options.MinimumLevel;
            cfg.ConsoleEnabled = false; // Never pollute stdout (JSON/MCP/TUI safety)
            cfg.RedactEnabled = true;
            cfg.RedactKeys.Add("confirmationToken");
            cfg.RedactKeys.Add("confirmation_token");
            cfg.FilePath = options.FilePath;
            cfg.TcpEndpoint = options.TcpEndpoint;
            cfg.UdpEndpoint = options.UdpEndpoint;
            cfg.FilterSpec = options.FilterSpec;
        });

        if (options.EnableBacktrace)
            Log.EnableBacktrace(Math.Max(1, options.BacktraceCapacity), StaticLogLevel.Debug, autoDumpOnError: true);
    }

    /// <summary>Formats an optional error breadcrumb list into a compact arrow-delimited trail.</summary>
    /// <param name="context">Ordered outermost-to-innermost error context frames.</param>
    public static string? FormatContext(IReadOnlyList<string>? context) =>
        context is { Count: > 0 } ? string.Join(" -> ", context) : null;

    /// <summary>Parses a CLI log level string (<c>trace</c>..<c>off</c>).</summary>
    public static bool TryParseLevel(string? raw, out StaticLogLevel level)
    {
        level = StaticLogLevel.Info;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "trace" or "trc": level = StaticLogLevel.Trace; return true;
            case "debug" or "dbg": level = StaticLogLevel.Debug; return true;
            case "info" or "inf": level = StaticLogLevel.Info; return true;
            case "warn" or "warning" or "wrn": level = StaticLogLevel.Warn; return true;
            case "error" or "err": level = StaticLogLevel.Error; return true;
            case "fatal" or "ftl": level = StaticLogLevel.Fatal; return true;
            case "off" or "none": level = StaticLogLevel.Off; return true;
            default: return false;
        }
    }
}
