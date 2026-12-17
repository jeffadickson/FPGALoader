# Sipeed USB and JTAG verification, 2026-12-17

Windows Release sources at 8bf29675bbd7919e557cd32f6f73e648d6df3685,
based on c580834, .NET SDK 11.0.101. Final automated test sources at
7d0feb8d88254a8846e79f1ce252db3e0a932d8d added assertions only.
Requirements remain Draft.

## Physical results

The [bench procedure](../tang20k.md) ran using a normal process environment.
There was no libusb DLL beside the executable or on PATH. The installed
OSS CAD Suite 20261028 supplied libusb-1.0.dll version 1.0.30.12037,
SHA-256 `1C9BECFD6DB21C4203701A98D2F08AF72394855BE4A0B5447EB14C35B600AC57`.
No driver installation or system PATH change was required.

| Check | Observation |
|---|---|
| FPL-016 | Bus 1, address 28, 0403:6010, SIPEED JTAG Debugger, ft2232 |
| FPL-017 | Serial FactoryAIOT Pro with no NUL or trailing data. Reused exactly for open without a bus/address filter |
| FPL-018 | Windows USB scan and three separate CLI detection processes loaded the native backend |
| FPL-005 | Channel A at requested 1 MHz, 3/3 runs with one TAP, index 0, 0x0000081B, gw2a-18c, no BYPASS |

Only USB scan and JTAG identification were exercised on the board. No flash
probe, programming, erase, SRAM loading or readback. No oscilloscope clock
measurement, second physical adapter, other operating system or NativeAOT
deployment was tested. This evidence does not qualify programming.

## Automated results

StrictDoc 0.33.1 exported 18 draft requirements. Release passed 76 core,
17 property and 41 host tests, zero failed or skipped. UsbDiscoveryTests
exercises UsbDiscovery.Match for catalog order and ambiguity (FPL-016),
Decode and IsAmbiguous for malformed descriptors and serial collisions
(FPL-017), and SuiteLibraries for ordering and exclusions (FPL-018).
SerialStopsAtTerminatorOrReturnedLength used 1,024 random suffixes with
seed 601017. Existing property campaigns used framework defaults for
passing seeds. No failing input was observed.

Coverlet collector 10.1.1 with the 41 host tests measured the USB assembly
at 308/959 lines and 196/652 branches. UsbDiscovery.cs including its
iterator measured 24/26 lines and 45/46 branches. The physical runs were
outside coverage. This excludes core and property test execution.

Stryker.NET 5.2.0 initially killed 53 of 59 tested mutations in
UsbDiscovery.cs. Additional tests exercise absent or replaced FTDI
profiles, unique devices and relative paths. The native interop layer
was excluded from mutation testing. The final run killed 56 of 59
(94.92%), with 3 survivors, 25 compilation errors and 1,403 ignored.
The surviving changes affect zero-length input, a leading NUL and the
missing-directory guard. Later checks produce the same observed results
for the tested inputs. No equivalence proof is claimed.

## Reproduction

Start at the repository root with the pinned submodules initialized.
The commands below are offline. Physical commands are in the bench procedure.

```powershell
$root = $env:CODEX_ARTIFACT_ROOT
if (!$root) { $root = 'E:\Artifacts' }
if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Missing root' }
$a = Join-Path $root ('FPGALoader-usb-' + [guid]::NewGuid())
if (!(Test-Path -LiteralPath $a -PathType Container)) { New-Item -ItemType Directory -Path $a }
$t = 'tests/FpgaLoader.Host.Tests'
$sdk = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
foreach ($d in $a,$t,$sdk,'docs/requirements') {
    if (!(Test-Path -LiteralPath $d -PathType Container)) { throw $d }
}
$env:FPGALOADER_FUZZ_SECONDS='10'
dotnet test FPGALoader.slnx -c Release -m:4
dotnet test $t -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/coverage" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Transports.Usb]*"
Remove-Item -LiteralPath Env:FPGALOADER_FUZZ_SECONDS
strictdoc export docs/requirements --formats html --output-dir "$a/doc" --no-parallelization
Push-Location -LiteralPath $t
try {
    dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Transports.Usb.csproj -m '**/UsbDiscovery.cs' -c 2 --test-case-filter 'FullyQualifiedName~UsbDiscoveryTests' -O "$a/mutation" --reporter json
} finally { Pop-Location }
```
