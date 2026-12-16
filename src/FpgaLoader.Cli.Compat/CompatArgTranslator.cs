using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Cli.Compat;

/// <summary>
/// Translates classic <c>openFPGALoader</c> CLI flags onto the shared <see cref="ProgrammerService"/> typed commands (FPL-009).
/// </summary>
public static class CompatArgTranslator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Parses classic flags and executes the corresponding typed command.</summary>
    public static async Task<int> RunAsync(
        string[] args,
        ProgrammerService? service = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        var svc = service ?? new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);

        string? board = null, cable = null, part = null, fileType = null, bridge = null, serial = null, channel = null, pins = null;
        string? remoteIp = null, regName = null, targetFlash = "primary", legacyLib = null, tracePath = null, overlay = null, expectedSha256 = null;
        uint? freq = null;
        ushort? vid = null, pid = null;
        byte? bus = null, dev = null, altSetting = null;
        int? indexChain = null, remotePort = null, dumpSize = null;
        long offset = 0;
        bool writeFlash = false, writeSram = false, reset = false, detect = false, scanUsb = false, withFlash = false;
        bool listBoards = false, listCables = false, listFpga = false, dumpFlash = false, verify = false;
        bool unprotect = false, protect = false, bulkErase = false, externalFlash = false, skipLoadBridge = false;
        bool skipReset = false, invertEdge = false, readDna = false, readStatus = false, useDfu = false, useXvc = false;
        bool dryRun = false, simulate = false, help = false, verbose = false;
        var miscDevices = new List<string>();
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help") { help = true; continue; }
            if (a is "-b" or "--board") { if (!TryNext(args, ref i, out board)) return BadArg(stderr, a); continue; }
            if (a is "-c" or "--cable") { if (!TryNext(args, ref i, out cable)) return BadArg(stderr, a); continue; }
            if (a == "--part") { if (!TryNext(args, ref i, out part)) return BadArg(stderr, a); continue; }
            if (a is "-f" or "--write-flash") { writeFlash = true; continue; }
            if (a is "-m" or "--write-sram") { writeSram = true; continue; }
            if (a is "-r" or "--reset") { reset = true; continue; }
            if (a is "-o" or "--offset") { if (!TryNextLong(args, ref i, out offset)) return BadArg(stderr, a); continue; }
            if (a is "-v" or "--verbose") { verbose = true; continue; }
            if (a == "--detect") { detect = true; continue; }
            if (a == "--scan-usb") { scanUsb = true; continue; }
            if (a == "--list-boards") { listBoards = true; continue; }
            if (a == "--list-cables") { listCables = true; continue; }
            if (a == "--list-fpga") { listFpga = true; continue; }
            if (a == "--dump-flash") { dumpFlash = true; continue; }
            if (a == "--file-size") { if (!TryNextInt(args, ref i, out int sz)) return BadArg(stderr, a); dumpSize = sz; continue; }
            if (a == "--verify") { verify = true; continue; }
            if (a == "--unprotect-flash") { unprotect = true; continue; }
            if (a == "--protect-flash") { protect = true; continue; }
            if (a == "--bulk-erase") { bulkErase = true; continue; }
            if (a == "--external-flash") { externalFlash = true; continue; }
            if (a == "--with-flash") { withFlash = true; continue; }
            if (a == "--target-flash") { if (!TryNext(args, ref i, out targetFlash)) return BadArg(stderr, a); continue; }
            if (a is "-B" or "--bridge") { if (!TryNext(args, ref i, out bridge)) return BadArg(stderr, a); continue; }
            if (a == "--skip-load-bridge") { skipLoadBridge = true; continue; }
            if (a == "--skip-reset") { skipReset = true; continue; }
            if (a == "--index-chain") { if (!TryNextInt(args, ref i, out int ic)) return BadArg(stderr, a); indexChain = ic; continue; }
            if (a == "--misc-device") { if (!TryNext(args, ref i, out string? md)) return BadArg(stderr, a); miscDevices.Add(md!); continue; }
            if (a == "--file-type") { if (!TryNext(args, ref i, out fileType)) return BadArg(stderr, a); continue; }
            if (a == "--freq") { if (!TryNextUInt(args, ref i, out uint fq)) return BadArg(stderr, a); freq = fq; continue; }
            if (a == "--invert-read-edge") { invertEdge = true; continue; }
            if (a == "--vid") { if (!TryNextU16(args, ref i, out ushort v)) return BadArg(stderr, a); vid = v; continue; }
            if (a == "--pid") { if (!TryNextU16(args, ref i, out ushort p)) return BadArg(stderr, a); pid = p; continue; }
            if (a == "--bus") { if (!TryNextByte(args, ref i, out byte b)) return BadArg(stderr, a); bus = b; continue; }
            if (a == "--dev") { if (!TryNextByte(args, ref i, out byte d)) return BadArg(stderr, a); dev = d; continue; }
            if (a == "--ftdi-serial") { if (!TryNext(args, ref i, out serial)) return BadArg(stderr, a); continue; }
            if (a == "--ftdi-channel") { if (!TryNext(args, ref i, out channel)) return BadArg(stderr, a); continue; }
            if (a == "--pins") { if (!TryNext(args, ref i, out pins)) return BadArg(stderr, a); continue; }
            if (a is "-D" or "--read-dna") { readDna = true; continue; }
            if (a == "--read-status") { readStatus = true; continue; }
            if (a == "--read-register") { if (!TryNext(args, ref i, out regName)) return BadArg(stderr, a); continue; }
            if (a == "--dfu") { useDfu = true; continue; }
            if (a == "--altsetting")
            {
                if (!TryNextInt(args, ref i, out int alt) || alt < 0 || alt > 255)
                    return BadArg(stderr, a);
                altSetting = (byte)alt;
                continue;
            }
            if (a == "--xvc") { useXvc = true; continue; }
            if (a == "--ip") { if (!TryNext(args, ref i, out remoteIp)) return BadArg(stderr, a); continue; }
            if (a == "--port") { if (!TryNextInt(args, ref i, out int rp)) return BadArg(stderr, a); remotePort = rp; continue; }
            if (a == "--libftdi") { if (!TryNext(args, ref i, out legacyLib)) return BadArg(stderr, a); continue; }
            if (a == "--trace") { if (!TryNext(args, ref i, out tracePath)) return BadArg(stderr, a); continue; }
            if (a == "--catalog-overlay") { if (!TryNext(args, ref i, out overlay)) return BadArg(stderr, a); continue; }
            if (a == "--expected-sha256") { if (!TryNext(args, ref i, out expectedSha256)) return BadArg(stderr, a); continue; }
            if (a == "--dry-run") { dryRun = true; continue; }
            if (a == "--simulate") { simulate = true; continue; }
            if (a.StartsWith('-'))
            {
                await stderr.WriteLineAsync($"Unknown option '{a}'.").ConfigureAwait(false);
                return 2;
            }
            positional.Add(a);
        }

        if (help || args.Length == 0)
        {
            await stdout.WriteLineAsync("openfpgaloader-cs: openFPGALoader-compatible CLI backed by FPGALoader CommandRegistry.").ConfigureAwait(false);
            await stdout.WriteLineAsync(
                "Options: -b/--board, -c/--cable, --part, -f/--write-flash, -m/--write-sram, -r/--reset, -o/--offset, -v/--verbose, " +
                "--detect, --scan-usb, --list-boards, --list-cables, --list-fpga, --dump-flash, --file-size, --verify, " +
                "--bulk-erase, --unprotect-flash, --protect-flash, --external-flash, --with-flash, --target-flash, -B/--bridge, " +
                "--skip-load-bridge, --skip-reset, --index-chain, --misc-device, --file-type, --freq, --invert-read-edge, " +
                "--vid, --pid, --bus, --dev, --ftdi-serial, --ftdi-channel, --pins, -D/--read-dna, --read-status, --read-register, " +
                "--dfu, --altsetting, --xvc, --ip, --port, --libftdi, --trace, --catalog-overlay, --expected-sha256, --dry-run, --simulate.").ConfigureAwait(false);
            return 0;
        }

        if (writeFlash && writeSram)
            return BadArgConflict(stderr, "Cannot specify both --write-flash (-f) and --write-sram (-m).");
        if (protect && unprotect)
            return BadArgConflict(stderr, "Cannot specify both --protect-flash and --unprotect-flash.");
        if ((listBoards ? 1 : 0) + (listCables ? 1 : 0) + (listFpga ? 1 : 0) > 1)
            return BadArgConflict(stderr, "Cannot combine --list-boards, --list-cables, and --list-fpga.");
        if ((readDna ? 1 : 0) + (readStatus ? 1 : 0) + (!string.IsNullOrWhiteSpace(regName) ? 1 : 0) > 1)
            return BadArgConflict(stderr, "Cannot combine --read-dna, --read-status, and --read-register.");
        if ((readDna || readStatus || !string.IsNullOrWhiteSpace(regName)) &&
            (writeFlash || writeSram || reset || detect || dumpFlash || bulkErase || protect || scanUsb))
            return BadArgConflict(stderr, "Cannot combine device inspect flags with flash/SRAM/reset/detect/scan actions.");
        if (dumpFlash && (writeFlash || writeSram || reset || detect || bulkErase || protect || scanUsb))
            return BadArgConflict(stderr, "Cannot combine --dump-flash with write/erase/reset/detect/scan actions.");
        if (dumpFlash && (verify || unprotect || skipReset))
            return BadArgConflict(stderr, "Cannot combine --dump-flash with --verify, --unprotect-flash, or --skip-reset.");
        if (scanUsb && (writeFlash || writeSram || reset || detect || bulkErase || protect))
            return BadArgConflict(stderr, "Cannot combine --scan-usb with programming/detect actions.");
        if (reset && (writeFlash || writeSram || bulkErase))
            return BadArgConflict(stderr, "Cannot combine --reset (-r) with --write-flash, --write-sram, or --bulk-erase.");
        if (positional.Count > 0 &&
            (listBoards || listCables || listFpga || scanUsb || detect || readDna || readStatus ||
             !string.IsNullOrWhiteSpace(regName) || protect || reset || (unprotect && !writeFlash && !bulkErase)))
        {
            return BadArgConflict(stderr, $"Unexpected file argument '{positional[0]}' for non-file command flags.");
        }

        if (verbose)
            LogForgeTelemetry.ConfigureHost(new LogForgeOptions(StaticLogLevel.Debug, EnableBacktrace: true));

        var conn = new AdapterConnectionOptions(
            BoardId: board,
            CableId: cable,
            PartId: part,
            FrequencyHz: freq,
            VendorId: vid,
            ProductId: pid,
            Serial: serial,
            InterfaceChannel: channel,
            BusNumber: bus,
            DeviceAddress: dev,
            IndexChain: indexChain,
            MiscDevices: miscDevices,
            Pins: pins,
            InvertReadEdge: invertEdge,
            LegacyLibFtdiPath: legacyLib,
            RemoteIp: remoteIp,
            RemotePort: remotePort,
            UseXvc: useXvc,
            UseDfu: useDfu,
            DfuAltSetting: altSetting,
            Simulate: simulate,
            TracePath: tracePath,
            CatalogOverlayPath: overlay);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (listBoards || listCables || listFpga)
            {
                string kind = listBoards ? "boards" : listCables ? "cables" : "fpgas";
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<CatalogListRequest, CatalogListResponse>(
                    "catalog.list", new(kind, overlay), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (scanUsb)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<UsbScanRequest, UsbDeviceInfo[]>(
                    "usb.scan", new(simulate, overlay), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (detect)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<DetectRequest, DetectResponse>(
                    "chain.detect", new(conn, writeFlash || withFlash), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (readDna)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<DeviceInspectRequest, DeviceInspectResponse>(
                    "device.inspect", new(conn, "dna"), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (readStatus)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<DeviceInspectRequest, DeviceInspectResponse>(
                    "device.inspect", new(conn, "status"), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(regName))
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<DeviceInspectRequest, DeviceInspectResponse>(
                    "device.inspect", new(conn, "register", regName), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (dumpFlash)
            {
                string outFile = positional.FirstOrDefault() ?? "flash_dump.bin";
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
                    "flash.dump", new(conn, outFile, offset, dumpSize ?? 65536, externalFlash, bridge, skipLoadBridge), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (protect || (unprotect && positional.Count == 0 && !bulkErase))
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<FlashProtectRequest, Unit>(
                    "flash.protect", new(conn, protect, bridge, skipLoadBridge), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (bulkErase && positional.Count == 0)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<FlashEraseRequest, Unit>(
                    "flash.erase", new(conn, offset, 4096, true, unprotect, bridge, skipLoadBridge), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (reset && positional.Count == 0)
            {
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<AdapterConnectionOptions, Unit>(
                    "device.reset", conn, cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (positional.Count == 0)
            {
                await stderr.WriteLineAsync("Expected a bitstream/SVF file path or an inspection/action flag.").ConfigureAwait(false);
                return 2;
            }

            string filePath = positional[0];
            bool isSvf = string.Equals(fileType, "svf", StringComparison.OrdinalIgnoreCase) ||
                         (string.IsNullOrWhiteSpace(fileType) && filePath.EndsWith(".svf", StringComparison.OrdinalIgnoreCase));
            bool hasFlashOnlyFlags = verify || bulkErase || unprotect || externalFlash || offset != 0 || bridge is not null || skipLoadBridge;
            if (isSvf)
            {
                if (hasFlashOnlyFlags || skipReset)
                    return BadArgConflict(stderr, "SVF execution does not accept flash-only or --skip-reset flags.");
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<SvfRunRequest, SvfRunReceipt>(
                    "svf.run", new(conn, filePath, dryRun, expectedSha256), cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            if (writeFlash)
            {
                if (skipReset)
                    return BadArgConflict(stderr, "Cannot combine --write-flash (-f) with --skip-reset.");
                return await RunAndPrintAsync(svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
                    "flash.write",
                    new(conn, filePath, fileType, offset, verify, bulkErase, unprotect, externalFlash, targetFlash ?? "primary", bridge, skipLoadBridge, dryRun, expectedSha256),
                    cancellationToken), stdout, stderr).ConfigureAwait(false);
            }

            // Default (or -m / --write-sram): volatile SRAM load
            if (hasFlashOnlyFlags)
                return BadArgConflict(stderr, "SRAM programming cannot be combined with flash-only flags (--verify, --offset, --bulk-erase, --unprotect-flash, --external-flash, --bridge, --skip-load-bridge).");
            _ = writeSram;
            return await RunAndPrintAsync(svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
                "sram.load", new(conn, filePath, fileType, dryRun, skipReset, expectedSha256), cancellationToken), stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        finally
        {
            Log.Flush(TimeSpan.FromMilliseconds(250));
        }
    }

    private static int BadArgConflict(TextWriter stderr, string message)
    {
        stderr.WriteLine(message);
        return 2;
    }

    private static async Task<int> RunAndPrintAsync<T>(
        Task<CommandResult<T>> task, TextWriter stdout, TextWriter stderr)
    {
        var res = await task.ConfigureAwait(false);
        if (res.IsFailure)
        {
            await stderr.WriteLineAsync($"[{res.Error!.Code}] ({res.Error.Phase ?? "error"}): {res.Error.Message}").ConfigureAwait(false);
            if (res.Error.Context is { Count: > 0 })
                await stderr.WriteLineAsync($"Context: {string.Join(" -> ", res.Error.Context)}").ConfigureAwait(false);
            if (res.Error.OutcomeUnknown && res.Error.Recovery is not null)
                await stderr.WriteLineAsync($"OutcomeUnknown recovery: {res.Error.Recovery.Guidance}").ConfigureAwait(false);
            return 1;
        }
        await stdout.WriteLineAsync(JsonSerializer.Serialize(res.Value, JsonOptions)).ConfigureAwait(false);
        return 0;
    }

    private static int BadArg(TextWriter stderr, string flag)
    {
        stderr.WriteLine($"Missing or invalid value for {flag}.");
        return 2;
    }

    private static bool TryNext(string[] args, ref int i, out string? val)
    {
        if (i + 1 >= args.Length) { val = null; return false; }
        val = args[++i];
        return true;
    }

    private static bool TryNextInt(string[] args, ref int i, out int val)
    {
        val = 0;
        if (i + 1 >= args.Length) return false;
        string raw = args[++i];
        return raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val)
            : int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryNextUInt(string[] args, ref int i, out uint val)
    {
        val = 0;
        return i + 1 < args.Length && uint.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryNextLong(string[] args, ref int i, out long val)
    {
        val = 0;
        if (i + 1 >= args.Length) return false;
        string raw = args[++i];
        return raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val)
            : long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryNextU16(string[] args, ref int i, out ushort val)
    {
        val = 0;
        if (i + 1 >= args.Length) return false;
        string raw = args[++i];
        return raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ushort.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val)
            : ushort.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryNextByte(string[] args, ref int i, out byte val)
    {
        val = 0;
        if (i + 1 >= args.Length) return false;
        string raw = args[++i];
        return raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? byte.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val)
            : byte.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }
}
