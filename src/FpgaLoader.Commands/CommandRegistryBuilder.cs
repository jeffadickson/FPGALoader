using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>Binds stable typed command contracts to their handlers.</summary>
internal sealed class CommandRegistryBuilder(
    HostAuthorizationPolicy authPolicy,
    EndpointResolver resolver,
    ProgrammerFiles files,
    ProgrammingPlanCompiler planner,
    DeviceDiscoveryHandler devices,
    SramProgrammingHandler sram,
    FlashProgrammingHandler flash)
{
    internal void Register(CommandRegistry Registry)
    {
        Registry.Register(new DelegateCommand<CatalogListRequest, CatalogListResponse>(
            authPolicy,
            new("catalog.list", "catalog", "List boards, cables, or FPGA parts from the hardware catalog.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-003"]),
            resolver.ListCatalogAsync));

        Registry.Register(new DelegateCommand<UsbScanRequest, UsbDeviceInfo[]>(
            authPolicy,
            new("usb.scan", "usb", "Scan local USB buses for recognized FPGA programmer cables.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-008", "FPL-016", "FPL-017", "FPL-018", "FPL-019"]),
            resolver.ScanUsbAsync));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, DoctorReport>(
            authPolicy,
            new("doctor.check", "doctor", "Verify adapter connectivity and read-only JTAG chain IDCODEs.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-001", "FPL-005"]),
            devices.DoctorAsync));

        Registry.Register(new DelegateCommand<ImageInspectRequest, ImageInspectResponse>(
            authPolicy,
            new("image.inspect", "image", "Parse and validate a bitstream/container offline without opening hardware.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-004"]),
            files.InspectImageAsync));

        Registry.Register(new DelegateCommand<PlanCompileRequest, ProgrammingPlan>(
            authPolicy,
            new("plan.compile", "plan", "Compile and validate an immutable programming plan without hardware access.", AuthorizationTier.ReadOnly, "Offline dry-run.", ["FPL-002", "FPL-010", "FPL-012", "FPL-014"]),
            planner.CompilePlanAsync));

        Registry.Register(new DelegateCommand<DetectRequest, DetectResponse>(
            authPolicy,
            new("chain.detect", "chain", "Detect JTAG TAP IDCODEs and optionally probe attached SPI flash.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005", "FPL-007", "FPL-019", "FPL-020"]),
            devices.DetectAsync));

        Registry.Register(new DelegateCommand<SramLoadRequest, SramLoadReceipt>(
            authPolicy,
            new("sram.load", "sram", "Validate image, load volatile FPGA SRAM, and verify completion.", AuthorizationTier.VolatileWrite, "Volatile SRAM; reload original image or reset to recover.", ["FPL-001", "FPL-002", "FPL-005", "FPL-011", "FPL-012"]),
            sram.LoadSramAsync));

        Registry.Register(new DelegateCommand<FlashWriteRequest, FlashWriteReceipt>(
            authPolicy,
            new("flash.write", "flash", "Erase, program, and optionally verify persistent SPI flash memory.", AuthorizationTier.PersistentWrite, "Do not auto-replay on OutcomeUnknown; inspect range before retry.", ["FPL-002", "FPL-007", "FPL-011", "FPL-012", "FPL-013"]),
            flash.WriteFlashAsync));

        Registry.Register(new DelegateCommand<FlashDumpRequest, FlashDumpReceipt>(
            authPolicy,
            new("flash.dump", "flash", "Read back persistent flash contents to a local file.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-007"]),
            flash.DumpFlashAsync));

        Registry.Register(new DelegateCommand<FlashEraseRequest, Unit>(
            authPolicy,
            new("flash.erase", "flash", "Erase specified flash sectors or bulk chip.", AuthorizationTier.PersistentWrite, "Inspect flash contents if interrupted.", ["FPL-002", "FPL-007"]),
            flash.EraseFlashAsync));

        Registry.Register(new DelegateCommand<FlashProtectRequest, Unit>(
            authPolicy,
            new("flash.protect", "flash", "Set or clear SPI flash block protection bits.", AuthorizationTier.PersistentWrite, "Re-read status register to confirm protection state.", ["FPL-007"]),
            flash.ProtectFlashAsync));

        Registry.Register(new DelegateCommand<AdapterConnectionOptions, Unit>(
            authPolicy,
            new("device.reset", "device", "Pulse configuration reload or TAP reset.", AuthorizationTier.VolatileWrite, "Restores non-volatile boot configuration.", ["FPL-001"]),
            devices.ResetDeviceAsync));

        Registry.Register(new DelegateCommand<DeviceInspectRequest, DeviceInspectResponse>(
            authPolicy,
            new("device.inspect", "device", "Read device DNA, status, or vendor configuration registers.", AuthorizationTier.ReadOnly, "Read-only.", ["FPL-005"]),
            devices.InspectDeviceAsync));

        Registry.Register(new DelegateCommand<SvfRunRequest, SvfRunReceipt>(
            authPolicy,
            new("svf.run", "svf", "Validate and play back an SVF JTAG sequence.", AuthorizationTier.RawJtag, "Stops at exact failing line on TDO mismatch.", ["FPL-006", "FPL-011"]),
            devices.RunSvfAsync));

        Registry.Register(new DelegateCommand<BsdlInspectRequest, BsdlDeviceModel>(
            authPolicy,
            new("bsdl.inspect", "bsdl", "Inspect an IEEE 1149.1 BSDL file offline.", AuthorizationTier.ReadOnly, "Offline read-only.", ["FPL-005"]),
            (req, ct) => files.ResolveSafeLocalPath(req.BsdlPath, "bsdl").BindAsync(p => BsdlParser.ParseFileAsync(p, ct))));

        Registry.Register(new DelegateCommand<OtpWriteRequest, Unit>(
            authPolicy,
            new("otp.write", "otp", "Program irreversible OTP/NVCM/eFuse memory.", AuthorizationTier.IrreversibleFuse, "Irreversible; disabled unless explicitly unlocked with token.", ["FPL-002"]),
            devices.ProgramOtpAsync,
            static req => req.ConfirmationToken));
    }

    private sealed class DelegateCommand<TRequest, TResponse>(
        HostAuthorizationPolicy authPolicy,
        CommandDescriptor descriptor,
        Func<TRequest, CancellationToken, Task<CommandResult<TResponse>>> handler,
        Func<TRequest, string?>? confirmationTokenSelector = null)
        : ITypedCommand<TRequest, TResponse>
    {
        public CommandDescriptor Descriptor => descriptor;
        public async Task<CommandResult<TResponse>> ExecuteAsync(TRequest request, CancellationToken cancellationToken)
        {
            var auth = authPolicy.Authorize(
                descriptor.RequiredTier,
                descriptor.Id,
                confirmationTokenSelector?.Invoke(request));
            if (auth.IsFailure)
            {
                var err = auth.Error!;
                Log.Warn($"Rejected {descriptor.Id}: {err.Message}",
                    ("command", descriptor.Id),
                    ("code", err.Code),
                    ("phase", err.Phase ?? "authorize"));
                return CommandResult<TResponse>.Fail(err);
            }

            using var correlation = Log.Correlation();
            using var stage = Log.Stage($"command.{descriptor.Id}",
                ("command", descriptor.Id),
                ("tier", descriptor.RequiredTier.ToString()));
            try
            {
                var result = await handler(request, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    Log.Success($"Completed {descriptor.Id}", ("command", descriptor.Id));
                }
                else
                {
                    var err = result.Error!;
                    string? contextTrail = Log.IsAnyEnabled ? LogForgeTelemetry.FormatContext(err.Context) : null;
                    if (err.Phase is "validate" or "authorize")
                    {
                        Log.Warn($"Rejected {descriptor.Id}: {err.Message}",
                            ("command", descriptor.Id),
                            ("code", err.Code),
                            ("phase", err.Phase),
                            ("context", contextTrail));
                    }
                    else
                    {
                        Log.Error($"Failed {descriptor.Id}: {err.Message}",
                            ("command", descriptor.Id),
                            ("code", err.Code),
                            ("phase", err.Phase ?? "execute"),
                            ("outcomeUnknown", err.OutcomeUnknown),
                            ("context", contextTrail),
                            ("recoveryOp", err.OutcomeUnknown ? err.Recovery?.Operation : null),
                            ("affectedOffset", err.OutcomeUnknown ? err.Recovery?.AffectedOffset : null));
                    }
                }
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Unhandled fault in {descriptor.Id}", ("command", descriptor.Id));
                throw;
            }
        }
    }
}
