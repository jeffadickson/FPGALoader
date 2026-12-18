# Native USB verification, 2026-12-17

Tested Git trees (compare with git rev-parse HEAD:src HEAD:tests)

- src 2a958c7fbc53732ba86622ac136b9c8c6167ae25
- tests b367f92c58af441b36430918add628f8ccd857a8

## Evidence by requirement

- FPL-008/019/020. Windows x64, SDK 11.0.101, Sipeed Tang 20K Base,
  FT2232 0403:6010, FactoryAIOT Pro. CLI scan and tools/Tang20kDetection.cs
  in auto mode reported WinUSB hub 4 port 3 with only WinUSB.dll of the two
  USB libraries loaded. Forced libusb reported bus 1 device 28 with only
  libusb-1.0.dll loaded. Both returned a single non-bypass gw2a-18c TAP,
  IDCODE 0x0000081B on channel A at requested 1 MHz. Detection only.
  No SRAM load, flash probe, erase or program. No driver changes.
- FPL-021. IUsbBackend.cs and ProgrammerService.cs. UsbBackendTests checks
  injected scan and JTAG acquisition, invalid modes, error preservation and
  fallback with doubles. No induced physical fallback. DFU wiring inspected
  only. WinUsbTests covers Windows parsing and transfer validation.
- FPL-022. LinuxUsb.cs and UnixUsb.cs. Ubuntu 24.04 WSL x64 SDK 11.0.100
  passed 18 USB tests, zero failed/skipped. LinuxDescriptorsAndClaimFailure
  used temporary sysfs-style files, serial mismatch, malformed descriptors
  and a regular file rejecting ioctl. A gcc probe of linux/usbdevice_fs.h
  gave c0185500, c0185502, 8004550f, 80045510, 80085504 for control, bulk,
  claim, release and alternate setting respectively. Forced usbfs scan on
  WSL reported usb_backend_unavailable (no /sys/bus/usb/devices).
  Successful claims, actual transfers and other ABIs remain unverified.
- FPL-023. MacUsb.cs and MacUsbIo.cs. Managed compilation and static slot
  comparison against Apple's IOUSBInterfaceInterface190 header only.
  PipeAddressFuzz exercised 4,096 inputs with seed 12172026 plus boundaries.
  No Mac runtime, interface claim or physical USB verification. Linux and
  macOS remain experimental. All requirements retain Draft status.

## Reproduction

Use a restored checkout with pinned submodules. Run from its root. Windows
offline tests used FPGALOADER_USB_BACKEND=offline-guard to reject any
uninjected real host access and FPGALOADER_FUZZ_SECONDS=10. Release passed
76 core, 55 host and 17 property tests, zero failed/skipped. The Linux-only
fixture returns early on Windows. No new counterexample. Successful property
runs did not print replay seeds. Coverlet collector 10.1.1 on the 55 Windows
host tests measured the USB assembly only, 85/1565 lines (5.43%) and 151/1140
branches (13.25%). No instrumentation of the separate bench or Linux runs.
StrictDoc 0.33.1 HTML export succeeded. Use a verified writable run directory
for $a, the active SDK directory for $sdk and a separate shell for the bench.

~~~powershell
if (!(Test-Path -LiteralPath $a -PathType Container)) { throw }
$t = 'tests/FpgaLoader.Host.Tests'
if (!(Test-Path -LiteralPath $t -PathType Container)) { throw }
$env:FPGALOADER_USB_BACKEND='offline-guard'
$env:FPGALOADER_FUZZ_SECONDS='10'
dotnet test FPGALoader.slnx -c Release --no-restore -m:4
dotnet test $t -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/coverage2" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Transports.Usb]*"
if (!(Test-Path -LiteralPath docs/requirements -PathType Container)) { throw }
strictdoc export docs/requirements --formats html --output-dir "$a/doc" --no-parallelization
if (!(Test-Path -LiteralPath $sdk -PathType Container)) { throw }
Set-Location -LiteralPath $t
dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Transports.Usb.csproj -m '**/IUsbBackend.cs' -m '**/MacUsbIo.cs' -c 2 --test-case-filter 'FullyQualifiedName~UsbBackendTests' -O "$a/mutation2" --reporter json
~~~

Linux used a separate native filesystem copy with the same offline guard.

~~~bash
test -d tests/FpgaLoader.Host.Tests && dotnet test tests/FpgaLoader.Host.Tests -c Release -m:4 --filter FullyQualifiedName~Usb
~~~

Physical Windows check with the board available, in a fresh shell.

~~~powershell
$d='src/FpgaLoader.Cli/bin/Release/net11.0'
if (!(Test-Path -LiteralPath $d -PathType Container)) { throw }
if (!(Test-Path -LiteralPath tools -PathType Container)) { throw }
foreach ($mode in 'auto','libusb') {
    $env:FPGALOADER_USB_BACKEND=$mode
    dotnet "$d/fpgaloader.dll" usb scan --json
    dotnet run --file tools/Tang20kDetection.cs -c Release -- --detect 'FactoryAIOT Pro'
}
~~~

## Mutation testing

Stryker.NET 5.2.0 selected 11 tests. The first run left nine survivors.
After adding boundary and diagnostic assertions the final score was 47.25%.
All 43 exercised mutants were killed, zero survived. IUsbBackend.cs had
28 killed and 10 uncovered. MacUsbIo.cs had 15 killed and 38 uncovered.
Two compile errors and nine ignored mutants across these files were
excluded. Stryker used the net11.0 analysis result after framework
discovery warnings. Untested native calls remain a substantial gap.
