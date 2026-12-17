# Windows USB backend comparison, 2026-12-17

Windows x64, .NET SDK 11.0.101, Release. Parent 21d124d, implementation
e7d1c23ffd914614b199f49cc4285099497bf49d. The final suite ran after adding
command trace IDs and correcting an XML comment. Those metadata edits
postdate the physical and instrumented runs. All 20 requirements remain
Draft. StrictDoc 0.33.1 exported the requirements successfully.

## Physical identification

The Sipeed 20K Base exposed 0403:6010, SIPEED JTAG Debugger, serial
`FactoryAIOT Pro`, channel A, ft2232. Channel B remained untouched.
The requested TCK was 1 MHz. No external clock measurement was made.

| Selection | Location | Detection | Process module observation |
|---|---|---|---|
| Default Windows | Hub 4, port 3 | 3/3 CLI runs and the read-only tool matched | Tool loaded WinUSB.dll, no libusb-1.0.dll |
| Forced WinUSB | Hub 4, port 3 | CLI matched | Explicit mode forbids fallback |
| Forced libusb | Bus 1, device 28 | Read-only tool matched | Tool loaded libusb-1.0.dll |

All reported one TAP, IDCODE 0x0000081B, gw2a-18c, no BYPASS. The
system WinUSB DLL file version was 10.0.26100.1150. No driver or PATH
changes. No flash probe, programming or erase, and no SRAM load.
Automatic fallback was exercised with test doubles. No driver was removed
to force a physical failure. Other boards, DFU, mixed-driver inventories,
Linux, macOS and NativeAOT deployment remain unverified.

See [the bench instructions](../tang20k.md) for exact scan, detect and
module inspection commands. Run the tool in fresh processes, initially
with FPGALOADER_USB_BACKEND unset, then set to libusb. The additional
WinUSB-only scan and detect used winusb. The tool exits before accessing
devices unless an explicit detection request and serial are supplied.

## Verification scope

FPL-008/016/017/018/019 trace to UsbDeviceEnumerator, UsbBackend,
WindowsUsb, UsbLocation and WinUsbTests. FPL-005/020 trace to WinUsbIo,
FtdiMpsseUsbTransport, WinUsbTests and tools/Tang20kDetection.cs.
The first coverage run exposed a JSON test opening the default physical
adapter for chain identification. That test now checks omitted connection
defaults via offline planning and uses a simulated connection for detection.
The initial mixed coverage result is excluded.

* Final Release suite passed 76 core, 17 property and 52 host tests, zero
  failures or skips. Descriptor fuzzing used seed 2196010 with 1,024 cases.
  Existing property tests used their default passing seeds.
* Coverlet collector 10.1.1 measured the USB assembly in the 52 offline
  host tests at 66/1239 lines and 145/924 branches. UsbBackend reached
  100% lines and 97.05% branches. UsbLocation reached 100% for both.
  WindowsUsb native enumeration was unexecuted in that run.
* Separate Coverlet console 10.1.0 physical run of the detection tool
  measured the USB assembly at 429/1239 lines and 253/924 branches.
  The two reports are separate and exclude other assemblies.
* Stryker.NET 5.2.0 initially killed 101 mutations with 9 survivors.
  Added malformed location prefixes, descriptor limits and error assertions.
  Final score 37.41% across WindowsUsb.cs and WinUsbIo.cs. All 110
  reached mutations were killed, 184 had no coverage, 26 were compile
  errors and 33 were ignored within those files. No physical mutation
  execution. Native failure and teardown paths need further testing.

## Offline reproduction

Run from the initialized checkout in a fresh PowerShell process. The
deliberately invalid backend value rejects entry into USB discovery.

```powershell
$root = $env:CODEX_ARTIFACT_ROOT
if (!$root) { $root = 'E:\Artifacts' }
if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Missing artifact root' }
$a = Join-Path $root ('FPGALoader-WinUSB-' + [guid]::NewGuid())
if (!(Test-Path -LiteralPath $a -PathType Container)) { New-Item -ItemType Directory -Path $a }
$t = 'tests/FpgaLoader.Host.Tests'
$sdk = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
foreach ($d in $a,$t,$sdk,'docs/requirements') {
    if (!(Test-Path -LiteralPath $d -PathType Container)) { throw $d }
}
$env:FPGALOADER_USB_BACKEND = 'offline-guard'
$env:FPGALOADER_FUZZ_SECONDS = '10'
dotnet restore FPGALoader.slnx
dotnet test FPGALoader.slnx -c Release --no-restore -m:4
dotnet test $t -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/offline" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Transports.Usb]*"
strictdoc export docs/requirements --formats html --output-dir "$a/doc" --no-parallelization
Push-Location -LiteralPath $t
try {
    dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Transports.Usb.csproj -m '**/WindowsUsb.cs' -m '**/WinUsbIo.cs' -c 2 --test-case-filter 'FullyQualifiedName~WinUsbTests' -O "$a/mutation2" --reporter json
} finally { Pop-Location }
```

## Optional physical coverage

Only after release for JTAG detection, using the checked artifact directory
above and an installed Coverlet console package, run from the checkout root.

```powershell
$tool = Join-Path $env:USERPROFILE '.nuget/packages/coverlet.console/10.1.0/tools/net10.0/any'
foreach ($d in $a,$tool,'tools') {
    if (!(Test-Path -LiteralPath $d -PathType Container)) { throw $d }
}
$dir = Join-Path $a 'bench'
if (!(Test-Path -LiteralPath $dir -PathType Container)) { New-Item -ItemType Directory -Path $dir }
if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw 'Missing bench output' }
Remove-Item -LiteralPath Env:FPGALOADER_USB_BACKEND -ErrorAction SilentlyContinue
dotnet build tools/Tang20kDetection.cs -c Release -o $dir
if ($LASTEXITCODE) { throw 'Bench build failed' }
dotnet "$tool/coverlet.console.dll" "$dir/Tang20kDetection.dll" --target dotnet --targetargs "`"$dir/Tang20kDetection.dll`" --detect `"FactoryAIOT Pro`"" --include '[FpgaLoader.Transports.Usb]*' --format cobertura --output "$a/bench.xml"
```
