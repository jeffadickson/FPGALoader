using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Devices;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.FtdiLegacy;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

namespace FpgaLoader.Commands;

/// <summary>Owns exclusive session lifetimes and opens target transports.</summary>
internal sealed class AdapterSessionFactory(
    IUsbBackend backend,
    HostAuthorizationPolicy authPolicy,
    AdapterSessionPool AdapterPool,
    Func<AdapterConnectionOptions, ProgrammerService.SimulatedSessionContext>? simulatedFactory,
    string? workspaceRoot,
    ProgrammerFiles files)
{
    internal Task<CommandResult<T>> ExecuteWithJtagAsync<T>(
        ResolvedEndpoint ep,
        AdapterConnectionOptions conn,
        Func<OpenSession, CancellationToken, Task<CommandResult<T>>> action,
        CancellationToken ct) =>
        AdapterPool.ExecuteExclusiveAsync(ep.AdapterKey, token =>
            OpenJtagSessionAsync(conn, ep.Cable, ep.ClockHz, token)
                .BindTaskAsync(async session =>
                {
                    await using (session.ConfigureAwait(false))
                        return await action(session, token).ConfigureAwait(false);
                }), ct);

    internal Task<CommandResult<T>> ExecuteWithSpiAsync<T>(
        ResolvedEndpoint ep,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        Func<SpiFlashEngine, SpiFlashGeometry, CancellationToken, ValueTask<CommandResult<T>>> action,
        CancellationToken ct) =>
        conn.GowinMode011 && (skipLoadBridge || !string.IsNullOrWhiteSpace(bridgePath))
            ? Task.FromResult(CommandResult<T>.Fail(CommandError.Validation("bridge_conflict", "Native forwarding cannot load a bridge image."))) :
        ep.SpiError(conn, hasExplicitBridge: skipLoadBridge || !string.IsNullOrWhiteSpace(bridgePath)) is { } unavailable ? Task.FromResult(CommandResult<T>.Fail(unavailable)) :
        ExecuteWithJtagAsync(ep, conn, (session, token) =>
            OpenSpiFromSessionAsync(authPolicy, ep.Catalog, ep.Part, conn, bridgePath, skipLoadBridge, session, token)
                .BindAsync(async spi =>
                {
                    await using (spi.ConfigureAwait(false))
                    {
                        var engine = new SpiFlashEngine(spi, ep.Catalog);
                        return await engine.DetectAsync(token)
                            .WithContextAsync("detect SPI flash")
                            .TapAsync(geom => Log.Info(
                                $"Detected SPI flash {geom.VendorName} {geom.ModelName} ({geom.SizeBytes} bytes)",
                                ("vendor", geom.VendorName),
                                ("model", geom.ModelName),
                                ("sizeBytes", geom.SizeBytes),
                                ("sfdp", geom.SfdpDiscovered)))
                            .BindAsync(geom => action(engine, geom, token))
                            .ConfigureAwait(false);
                    }
                }).AsTask(), ct);

    private async ValueTask<CommandResult<OpenSession>> OpenJtagSessionAsync(
        AdapterConnectionOptions conn,
        CableDescriptor cable,
        uint clockHz,
        CancellationToken ct)
    {
        if (conn.UseDfu)
        {
            return CommandResult<OpenSession>.Fail(CommandError.Validation("dfu_operation_unsupported",
                "DFU mode is only valid for 'flash.write'."));
        }

        if (workspaceRoot is not null && !string.IsNullOrWhiteSpace(conn.LegacyLibFtdiPath))
        {
            return CommandResult<OpenSession>.Fail(CommandError.Authorization("libftdi_override_disabled",
                "Specifying an arbitrary native --libftdi path is disallowed in restricted workspace hosts."));
        }

        string? safeTracePath = null;
        if (!string.IsNullOrWhiteSpace(conn.TracePath))
        {
            var traceRes = files.ResolveSafeLocalPath(conn.TracePath, "trace");
            if (traceRes.IsFailure)
                return CommandResult<OpenSession>.Fail(traceRes.Error!);
            safeTracePath = traceRes.Value!;
        }

        SimulatedSpiFlash? simFlash = null;
        Log.Debug($"Opening JTAG session via {cable.DriverKind}",
            ("cable", cable.Id),
            ("driver", cable.DriverKind),
            ("clockHz", (long)clockHz),
            ("simulated", conn.Simulate));
        CommandResult<IBatchedJtagTransport> transportRes;

        if (conn.Simulate || cable.DriverKind == "simulated")
        {
            if (simulatedFactory is not null)
            {
                var ctx = simulatedFactory(conn);
                simFlash = ctx.Flash;
                transportRes = CommandResult<IBatchedJtagTransport>.Ok(ctx.Jtag);
            }
            else
            {
                simFlash = new SimulatedSpiFlash();
                transportRes = CommandResult<IBatchedJtagTransport>.Ok(
                    conn.BoardId?.Contains("arty", StringComparison.OrdinalIgnoreCase) == true ||
                    conn.PartId?.StartsWith("xc", StringComparison.OrdinalIgnoreCase) == true
                        ? SimulatedJtagTransport.CreateArtix7(simFlash)
                        : SimulatedJtagTransport.CreateGowinDock(simFlash));
            }
        }
        else if (cable.DriverKind == "xvc")
        {
            transportRes = (await XvcClientTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 2542, ct).ConfigureAwait(false))
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind == "remote-bitbang")
        {
            transportRes = (await RemoteBitbangTransport.ConnectAsync(conn.RemoteIp ?? "127.0.0.1", conn.RemotePort ?? 3335, ct).ConfigureAwait(false))
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind == "ftdi-legacy")
        {
            transportRes = LibFtdiMpsseTransport.Open(
                    conn.LegacyLibFtdiPath ?? string.Empty,
                    conn.VendorId ?? cable.VendorId ?? 0x0403,
                    conn.ProductId ?? cable.ProductId ?? 0x6010,
                    EndpointResolver.ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface),
                    conn.Serial,
                    clockHz)
                .Map(t => (IBatchedJtagTransport)t);
        }
        else if (cable.DriverKind is "ftdi-mpsse" or "ch347" or "dirty-jtag" or "usb-blaster")
        {
            ushort vid = conn.VendorId ?? cable.VendorId ?? 0x0403;
            ushort pid = conn.ProductId ?? cable.ProductId ?? 0x6010;
            int iface = cable.DriverKind == "ch347"
                ? EndpointResolver.ParseCh347Interface(conn.InterfaceChannel ?? cable.DefaultInterface, cable.Id)
                : EndpointResolver.ParseFtdiInterface(conn.InterfaceChannel ?? cable.DefaultInterface) - 1;
            var usbRes = backend.Open(new(vid, pid, iface, conn.Serial, conn.BusNumber, conn.DeviceAddress));
            transportRes = await usbRes.BindValueTaskAsync<IBatchedJtagTransport>(async usb =>
            {
                if (cable.DriverKind == "ftdi-mpsse")
                {
                    var mpsse = new FtdiMpsseUsbTransport(usb, cable.Id, iface + 1);
                    try
                    {
                        var initRes = await mpsse.InitializeAsync(
                                mpsse.AdapterManagedClock && !conn.FrequencyHz.HasValue ? null : clockHz, ct,
                                cable.MpsseLowVal ?? 0x08,
                                cable.MpsseLowDir ?? 0x0B,
                                cable.MpsseHighVal,
                                cable.MpsseHighDir)
                            .ConfigureAwait(false);
                        if (initRes.IsFailure)
                        {
                            await mpsse.DisposeAsync().ConfigureAwait(false);
                            return CommandResult<IBatchedJtagTransport>.Fail(initRes.Error!);
                        }
                        return CommandResult<IBatchedJtagTransport>.Ok(mpsse);
                    }
                    catch
                    {
                        await mpsse.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }

                return CommandResult<IBatchedJtagTransport>.Ok(cable.DriverKind switch
                {
                    "ch347" => new Ch347JtagTransport(usb),
                    "usb-blaster" => new UsbBlasterJtagTransport(usb),
                    _ => new DirtyJtagTransport(usb),
                });
            }).ConfigureAwait(false);
        }
        else if (cable.DriverKind == "cmsis-dap")
        {
            ushort vid = conn.VendorId ?? cable.VendorId ?? 0x0D28;
            ushort pid = conn.ProductId ?? cable.ProductId ?? 0x0204;
            var usbRes = backend.Open(new(vid, pid, 0, conn.Serial, conn.BusNumber, conn.DeviceAddress));
            if (usbRes.IsSuccess)
            {
                transportRes = CommandResult<IBatchedJtagTransport>.Ok(new CmsisDapJtagTransport(usbRes.Value!));
            }
            else
            {
                var hidRes = HidDeviceEnumerator.OpenHidDevice(vid, pid, conn.Serial);
                transportRes = hidRes.IsSuccess
                    ? CommandResult<IBatchedJtagTransport>.Ok(new CmsisDapJtagTransport(hidRes.Value!))
                    : CommandResult<IBatchedJtagTransport>.Fail(hidRes.Error!);
            }
        }
        else
        {
            transportRes = CommandResult<IBatchedJtagTransport>.Fail(CommandError.Validation("cable_transport_not_enabled",
                $"Cable '{cable.Id}' ({cable.DriverKind}, {cable.Qualification}) requires physical probe driver setup or --simulate."));
        }

        if (transportRes.IsFailure)
            return CommandResult<OpenSession>.Fail(transportRes.Error!
                .WithContext("open JTAG session", ErrorMetadata.Of("cable", cable.Id), ErrorMetadata.Of("driver", cable.DriverKind)));

        IBatchedJtagTransport rawTransport = transportRes.Value!;
        FileStream? traceFs = null;
        StreamWriter? traceWriter = null;
        try
        {
            // FTDI initialization already applied the divisor or accepted adapter timing.
            if (rawTransport is not FtdiMpsseUsbTransport)
            {
                var clockRes = await rawTransport.SetClockHzAsync(clockHz, ct).ConfigureAwait(false);
                if (clockRes.IsFailure)
                {
                    await rawTransport.DisposeAsync().ConfigureAwait(false);
                    return CommandResult<OpenSession>.Fail(clockRes.Error!
                        .WithContext("configure JTAG clock", ErrorMetadata.Of("cable", cable.Id), ErrorMetadata.Of("clockHz", (long)clockHz)));
                }
            }

            IBatchedJtagTransport finalTransport = rawTransport;
            if (!string.IsNullOrWhiteSpace(safeTracePath))
            {
                try
                {
                    string? traceDir = Path.GetDirectoryName(safeTracePath);
                    if (!string.IsNullOrEmpty(traceDir))
                        Directory.CreateDirectory(traceDir);
                    traceFs = new FileStream(safeTracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    traceWriter = new StreamWriter(traceFs) { AutoFlush = true };
                    finalTransport = new TracingJtagTransport(rawTransport, traceWriter, conn.BoardId ?? conn.PartId ?? "target", ownsWriter: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    try { traceWriter?.Dispose(); } catch { }
                    try { traceFs?.Dispose(); } catch { }
                    await rawTransport.DisposeAsync().ConfigureAwait(false);
                    return CommandResult<OpenSession>.Fail(CommandError.Validation("trace_file_failed",
                        $"Failed opening JTAG trace file '{conn.TracePath}': {ex.Message}"));
                }
            }
            return CommandResult<OpenSession>.Ok(new OpenSession(finalTransport, simFlash));
        }
        catch
        {
            try { traceWriter?.Dispose(); } catch { }
            try { traceFs?.Dispose(); } catch { }
            await rawTransport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static ValueTask<CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>> ResolveTargetDeviceAsync(
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        OpenSession session,
        CancellationToken ct) =>
        JtagChainController.DiscoverChainAsync(session.Transport, ct)
            .EnsureAsync(taps => taps.Count > 0,
                CommandError.Execution("no_jtag_taps", "No TAP devices found on JTAG chain."))
            .EnsureAsync(
                taps => (conn.IndexChain ?? 0) is int idx && idx >= 0 && idx < taps.Count,
                taps => CommandError.Validation("invalid_chain_index",
                    $"--index-chain {conn.IndexChain ?? 0} is out of range for discovered chain of {taps.Count} TAP(s)."))
            .BindAsync(taps =>
            {
                int selectedIdx = conn.IndexChain ?? 0;
                PartDescriptor? targetPart = declaredPart;
                if (targetPart is null && taps[selectedIdx].IdCode is uint discoveredId)
                    targetPart = catalog.MatchPartByIdCode(discoveredId);

                if (targetPart is null)
                {
                    return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(
                        CommandError.Validation("unrecognized_fpga_idcode",
                            $"Discovered TAP[{selectedIdx}] IDCODE 0x{taps[selectedIdx].IdCode ?? 0:X8} is not in the catalog; specify --part or --catalog-overlay.")));
                }

                JtagChainSelection? chainSelection = null;
                if (taps.Count > 1)
                {
                    var miscMap = new Dictionary<uint, JtagChainDevice>();
                    if (conn.MiscDevices is not null)
                    {
                        foreach (string spec in conn.MiscDevices)
                        {
                            var parsedMisc = JtagChainSelection.ParseMiscDevice(spec);
                            if (parsedMisc.IsFailure)
                                return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(parsedMisc.Error!));
                            miscMap[parsedMisc.Value!.IdCode] = parsedMisc.Value!;
                        }
                    }

                    var chainDevs = new JtagChainDevice[taps.Count];
                    for (int i = 0; i < taps.Count; i++)
                    {
                        uint id = taps[i].IdCode ?? 0;
                        if (i == selectedIdx)
                            chainDevs[i] = new JtagChainDevice(id, targetPart.IrWidth, targetPart.Id);
                        else if (miscMap.TryGetValue(id, out var misc))
                            chainDevs[i] = misc;
                        else if (catalog.MatchPartByIdCode(id) is PartDescriptor neighborPart)
                            chainDevs[i] = new JtagChainDevice(id, neighborPart.IrWidth, neighborPart.Id);
                        else
                        {
                            return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(
                                CommandError.Validation("unknown_neighbor_tap",
                                    $"Neighbor TAP[{i}] IDCODE 0x{id:X8} IR width is unknown; supply --misc-device 0x{id:X8},<irlen>.")));
                        }
                    }
                    chainSelection = new JtagChainSelection(chainDevs, selectedIdx);
                }

                var provider = session.CreateSpiProvider();
                if (provider is null && !conn.Simulate && targetPart.Family is "xilinx-7" or "xilinx-usp")
                {
                    provider = () => new XilinxBscanSpiTransport(session.Transport, chainSelection, targetPart.IrWidth);
                }
                else if (provider is null && conn.GowinMode011 && !conn.Simulate && targetPart.Id == "gw2a-18c")
                {
                    if (taps.Count != 1 || taps[0].IdCode is not uint idCode || (idCode & 0x0FFFFFFF) != 0x81B)
                        return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Fail(
                            CommandError.Validation("gw2a_chain_mismatch", "Forwarding requires one GW2A-18C TAP.")));
                    provider = () => new Gw2aSpiTransport(session.Transport);
                }
                var device = DeviceFactory.Create(targetPart, session.Transport, chainSelection, provider);
                return ValueTask.FromResult(CommandResult<(IFpgaDevice Device, JtagChainSelection? Chain)>.Ok((device, chainSelection)));
            })
            .TapAsync(target => Log.Debug($"Resolved target device {target.Device.Part.Id}",
                ("part", target.Device.Part.Id),
                ("chainLength", target.Chain?.Devices.Count ?? 1)))
            .WithContextAsync("resolve JTAG target device", ErrorMetadata.Of("indexChain", conn.IndexChain ?? 0));

    internal ValueTask<CommandResult<ISpiTransport>> OpenSpiFromSessionAsync(
        HostAuthorizationPolicy policy,
        HardwareCatalog catalog,
        PartDescriptor? declaredPart,
        AdapterConnectionOptions conn,
        string? bridgePath,
        bool skipLoadBridge,
        OpenSession session,
        CancellationToken ct)
    {
        if (!skipLoadBridge)
        {
            var bridgeAuth = policy.Authorize(AuthorizationTier.VolatileWrite, "spi.bridge.load");
            if (bridgeAuth.IsFailure)
                return ValueTask.FromResult(CommandResult<ISpiTransport>.Fail(bridgeAuth.Error!));
        }

        string? safeBridgePath = bridgePath;
        if (!skipLoadBridge && !string.IsNullOrWhiteSpace(bridgePath))
        {
            var pathRes = files.ResolveSafeLocalPath(bridgePath, "bridge", allowGitRef: true);
            if (pathRes.IsFailure)
                return ValueTask.FromResult(CommandResult<ISpiTransport>.Fail(pathRes.Error!));
            safeBridgePath = pathRes.Value!;
        }

        return ResolveTargetDeviceAsync(catalog, declaredPart, conn, session, ct)
            .EnsureAsync(
                target => target.Device is ISpiBridgeProvider,
                target => CommandError.Validation("spi_bridge_unsupported", $"Device '{target.Device.Part.Id}' does not support SPI flash bridging."))
            .BindAsync(target =>
            {
                var device = target.Device;
                var bridgeProvider = (ISpiBridgeProvider)device;
                CommandResult<ReadOnlyMemory<byte>?> bridgeBytesRes =
                    !skipLoadBridge && (!string.IsNullOrWhiteSpace(safeBridgePath) || !string.IsNullOrWhiteSpace(device.Part.DefaultBridgeName))
                        ? files.ParseBridge(safeBridgePath, device.Part.DefaultBridgeName)
                    : CommandResult<ReadOnlyMemory<byte>?>.Ok(null);

                return bridgeBytesRes.BindValueTaskAsync(bridgeBytes =>
                    bridgeProvider.OpenSpiBridgeAsync(new BridgeSelection(safeBridgePath, skipLoadBridge), bridgeBytes, null, ct));
            })
            .TapAsync(_ => Log.Debug("Opened SPI flash bridge", ("skipLoadBridge", skipLoadBridge)))
            .WithContextAsync("open SPI flash bridge", ErrorMetadata.Of("skipLoadBridge", skipLoadBridge));
    }

    internal sealed class OpenSession : IAsyncDisposable
    {
        public IBatchedJtagTransport Transport { get; }
        private readonly SimulatedSpiFlash? simFlash;

        public OpenSession(IBatchedJtagTransport transport, SimulatedSpiFlash? simFlash)
        {
            Transport = transport;
            this.simFlash = simFlash;
        }

        public Func<ISpiTransport>? CreateSpiProvider() =>
            simFlash is null ? null : () => simFlash;

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }
}
