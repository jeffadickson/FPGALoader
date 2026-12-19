# Tang Primer 20K clock investigation (FPL-015 and FPL-025)

Windows, Sipeed JTAG Debugger 0403:6010, serial FactoryAIOT Pro, channel A.
The prior 907418-byte SRAM transfer took 4.64 s. Even continuous shifting
at 1 MHz would need 7.259344 s. The clock investigation used JTAG BYPASS,
chain detection and status only. No SRAM load or flash operation.

## Timing evidence

Starting from 15181c2, vary the requested clock in PrimerBypass before
shifting each logged size. End the outbound stream with 0x80 and read
back the following 0x55 through the one-bit BYPASS register. Expect 0xAB.
Compare elapsed time with 8 × bytes / requested Hz, excluding overhead
from the theoretical minimum. The logs retain request order and repetitions.

* [H-series sweep](primer-clock-initial.txt) used 0x8A and 0x86 with the
  [FTDI AN_108](https://www.ftdichip.com/Support/Documents/AppNotes/AN_108_Command_Processor_for_MPSSE_and_MCU_Host_Bus_Emulation_Modes.pdf#page=24)
  divisor. All 30 tails matched. 16384 bytes took about 68 ms even at
  100 kHz (minimum 1310.72 ms) and 1 MHz (minimum 131.072 ms).
* [Legacy sweep](primer-clock-legacy.txt) used 0x86 alone with a 12 MHz
  source assumption. All 14 tails matched. 4096 bytes still took about
  17 ms across 50 kHz to 6 MHz.
* [Final BYPASS](primer-clock-finalbypass.txt) checked rejection of 1 MHz
  and 16 matching tails using adapter timing.

Correct tails support scan completion. They do not validate every bit.
The measured times rule out relying on the requested ceilings. USB timing
does not measure instantaneous TCK. No scope measurement or firmware
identification was available. The identity rule conservatively includes
matching debuggers. For a required ceiling use a probe with verified
clock control.

## Reproduction with the corrected loader

Run from the checkout after building Release. Only use adapter timing
where an unknown TCK is acceptable. With both winusb and libusb, detect
rejected 100000, 1000000 and 6000000 Hz with jtag_clock_uncontrolled.
Omitting the rate detected GW2A-18C (0x0000081B), status 0x6020, DONE set.
Linux and macOS hardware were untested.

```powershell
foreach ($dir in 'tools','src/FpgaLoader.Cli/bin/Release/net11.0') {
    if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw $dir }
}
$cli='src/FpgaLoader.Cli/bin/Release/net11.0/fpgaloader.dll'
$conn=@('--board','tangprimer20k','--ftdi-channel','A','--ftdi-serial','FactoryAIOT Pro','--json')
foreach ($backend in 'winusb','libusb') {
    $env:FPGALOADER_USB_BACKEND=$backend
    foreach ($hz in 100000,1000000,6000000) {
        $reply=dotnet $cli detect @conn --freq $hz | ConvertFrom-Json
        if ($reply.error.code -ne 'jtag_clock_uncontrolled') { throw $hz }
    }
    dotnet $cli detect @conn
    dotnet $cli device status @conn
}
dotnet run --file tools/Tang20kDetection.cs -c Release -- --detect 'FactoryAIOT Pro'
dotnet run --file tools/PrimerBypass.cs -c Release -- --bypass 'FactoryAIOT Pro'
```

## Offline verification

Git trees for src, tests and tools respectively

    0614ff2b331e186d55c11e46868d4047687131b2
    1d67cc6be9e4d3f4a1b9d2b5c27ee67ae657f89b
    79ec059ca32d04d7798575c6cc01b0eacf9d8ac6

.NET SDK 11.0.101, Release. 78 core, 111 host and 17 property tests passed,
zero failed or skipped. JtagClockTests includes 1024 randomized divisor
cases (seed 20261219), invalid inputs and short writes. StrictDoc 0.33.1
HTML export passed. Coverlet 10.1.1 host tests only, five assemblies
combined, 2345/4494 lines (52.18%) and 1305/3090 branches (42.23%).
Hardware runs were outside coverage.

From the checkout, set $a to a fresh existing output directory.

```powershell
$t='tests/FpgaLoader.Host.Tests'
$sdk=Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
foreach ($dir in $a,$sdk,$t,'docs/requirements') {
    if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw $dir }
}
$env:FPGALOADER_USB_BACKEND='offline-guard'
$env:FPGALOADER_FUZZ_SECONDS='10'
dotnet test FPGALoader.slnx -c Release --no-restore -m:4
dotnet test $t -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/latestcoverage" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Transports.Usb]*,[FpgaLoader.Devices]*,[FpgaLoader.Commands]*,[FpgaLoader.Cli]*,[FpgaLoader.Tui]*"
strictdoc export docs/requirements --formats html --output-dir "$a/doc" --no-parallelization
Set-Location -LiteralPath $t
dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Devices.csproj -m '**/VendorDevices.cs' -c 3 --test-case-filter 'FullyQualifiedName~GowinSramTests' -O "$a/third" --reporter json
dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Transports.Usb.csproj -m '**/FtdiMpsseUsbTransport.cs' -c 3 --test-case-filter 'FullyQualifiedName~JtagClockTests' -O "$a/usbfinal" --reporter json
```

Stryker.NET 5.2.0, three workers. VendorDevices.cs with GowinSramTests
killed 103, zero survived, 241 uncovered, 26 compile errors and 34
ignored. The original 21 survivors prompted checks for protocol fields,
progress, verification, cancellation and continuation scheduling.
This run preceded generalizing the deferred test result for reuse by USB tests.

The FTDI file with the first 13 clock cases killed 72, seven survived,
304 uncovered, two compile errors and 32 ignored. Three are equivalent.
At the base clock the ceiling formula also gives divisor zero. Both
right shifts operate on unsigned 16-bit divisors, so signed and unsigned
shifts yield identical high bytes. The other four changed the input endpoint.
After adding two channel and override cases, rerunning the USB command
with `-m '**/FtdiMpsseUsbTransport.cs{8390..8454}' -O "$a/routing"`
in place of its file and output options killed all four at line 188.
These are character offsets in the tested Windows checkout. The focused
rerun does not assess the rest of the scan implementation.
