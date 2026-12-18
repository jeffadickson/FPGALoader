using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Commands;

/// <summary>
/// Central shared typed-command service executing two-phase railroad operations across
/// Modern CLI, Compat CLI, JSON, and MCP surfaces (FPL-001, FPL-002, FPL-009).
/// </summary>
public sealed class ProgrammerService
{
    /// <summary>Shared command registry populated with all 16 programmer commands.</summary>
    public CommandRegistry Registry { get; } = new();

    /// <summary>Exclusive per-adapter lock pool shared by all callers on this host instance.</summary>
    public AdapterSessionPool AdapterPool { get; }

    /// <summary>Initializes the service and registers all shared typed commands.</summary>
    public ProgrammerService(
        HostAuthorizationPolicy? authorizationPolicy = null,
        AdapterSessionPool? adapterPool = null,
        Func<AdapterConnectionOptions, SimulatedSessionContext>? simulatedFactory = null,
        string? workspaceRoot = null,
        bool allowDumpOverwrite = true,
        string? trustedCatalogOverlayPath = null,
        IUsbBackend? usbBackend = null)
    {
        var authPolicy = authorizationPolicy ?? HostAuthorizationPolicy.InteractiveCli;
        AdapterPool = adapterPool ?? new AdapterSessionPool();
        string? root = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        var files = new ProgrammerFiles(root);
        // Strategy: one host-owned driver serves scan, JTAG and DFU. Injected drivers
        // override environment selection and never acquire an implicit fallback.
        var usb = usbBackend ?? UsbBackends.ForHost();
        var resolver = new EndpointResolver(usb, files, root,
            string.IsNullOrWhiteSpace(trustedCatalogOverlayPath) ? null : Path.GetFullPath(trustedCatalogOverlayPath));
        var planner = new ProgrammingPlanCompiler(resolver, files);
        var sessions = new AdapterSessionFactory(usb, authPolicy, AdapterPool, simulatedFactory, root, files);
        var devices = new DeviceDiscoveryHandler(authPolicy, resolver, sessions, files, root);
        var sram = new SramProgrammingHandler(authPolicy, planner, sessions);
        var flash = new FlashProgrammingHandler(usb, authPolicy, planner, resolver, sessions, files, AdapterPool, allowDumpOverwrite);
        new CommandRegistryBuilder(authPolicy, resolver, files, planner, devices, sram, flash).Register(Registry);
    }

    /// <summary>Provides custom simulated JTAG + SPI instances for tests and <c>--simulate</c> runs.</summary>
    public sealed record SimulatedSessionContext(
        SimulatedJtagTransport Jtag,
        SimulatedSpiFlash? Flash = null);
}
