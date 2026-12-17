#:project ../src/FpgaLoader.Commands/FpgaLoader.Commands.csproj
#:property PublishAot=false

using System.Diagnostics;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Commands;

// Opt-in physical test. Keep the allowlist to USB enumeration and IDCODE discovery.
// Require a fresh process for each backend so the module check is meaningful.
if (!OperatingSystem.IsWindows() || args is not ["--detect", var serial] || string.IsNullOrWhiteSpace(serial))
{
    Console.Error.WriteLine("Windows bench only. Provide --detect and a unique SIPEED serial.");
    return 2;
}
var registry = new ProgrammerService(HostAuthorizationPolicy.ReadOnlyOnly).Registry;
var scan = await registry.ExecuteAsync<UsbScanRequest, UsbDeviceInfo[]>("usb.scan", new(), default);
if (scan.IsFailure) throw new InvalidOperationException(scan.Error!.Message);
var devices = scan.Value!.Where(d => d.SerialNumber == serial && d.VendorId == 0x0403 && d.ProductId == 0x6010).ToArray();
if (devices is not [{ Manufacturer: "SIPEED", Product: "JTAG Debugger", MatchedCableId: "ft2232" }])
    throw new InvalidOperationException("Expected one matching SIPEED probe.");
var probe = devices[0];
Console.WriteLine($"{probe.Backend} {probe.SerialNumber} {probe.BusNumber}/{probe.DeviceAddress}");
var connection = new AdapterConnectionOptions(CableId: "ft2232", InterfaceChannel: "A", Serial: serial,
    FrequencyHz: 1_000_000, BusNumber: probe.BusNumber, DeviceAddress: probe.DeviceAddress);
var result = await registry.ExecuteAsync<DetectRequest, DetectResponse>("chain.detect", new(connection, IncludeFlash: false), default);
if (result.IsFailure) throw new InvalidOperationException(result.Error!.Message);
if (result.Value is not { Taps: [{ IdCode: 0x81b, IsBypass: false }], MatchedParts: ["gw2a-18c"], Flash: null })
    throw new InvalidOperationException("Unexpected JTAG chain.");
Console.WriteLine($"One TAP 0x{result.Value.Taps[0].IdCode:X8} {result.Value.MatchedParts[0]}");
using var current = Process.GetCurrentProcess();
var names = current.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).ToHashSet(StringComparer.OrdinalIgnoreCase);
bool native = names.Contains("winusb.dll"), portable = names.Contains("libusb-1.0.dll");
Console.WriteLine($"WinUSB.dll={native} libusb-1.0.dll={portable}");
return probe.Backend == "winusb" ? native && !portable ? 0 : 1 : portable ? 0 : 1;
