# FPL-024 — Tang Primer 20K Dock volatile programming, 2026-12-18

Historical commands below used explicit rates that the current Sipeed
driver rejects. For a new run, follow the [clock guidance](primer-clock.md)
and omit the `--freq` pair if adapter-controlled timing is acceptable.

Windows x64, .NET SDK 11.0.101, C# Release CLI, native WinUSB, Sipeed
FactoryAIOT Pro FT2232 channel A, one TAP 0x0000081B. The board is the
GW2A-LV18PG256C8/I7 Primer identified by StateForge's Dock bench record.
The similar Nano image targets a different package. No flash probe, erase,
programming or boot-image reload. The demo remains in SRAM until replaced
or power is removed.

## Reproduction and diagnosis

At e3d4f9c the loader accepted status 0x6020 while the previous stress
application continued emitting its accumulated counters. The erase sequence
was missing its terminal NOOP and had no completion check. The simulator
also retained a constant DONE flag. The corrected sequence uses edit-mode
evidence, an erase fence and a DONE-low check before the write. The first
corrected attempt rejected status 0x20. Independent status checks confirmed
blank SRAM after failed experiments. No automatic replay was used.

Changing the MPSSE byte command size to 4096 or adding address initialization
did not fix the blank result. Intermediate status showed edit mode but no
completed design. Reducing USB writes alone to 16 KiB also failed. The
Gowin binary SHA-256 matched the parsed FS bytes.

A separate one-bit BYPASS probe isolated the final-bit loss. At both requested
settings 64, 512 and 1024 bytes produced AB. With the original encoder 4096,
16384, 65535 and 65536 produced AA. At 65537 the extra one-byte command
restored the sampled bit. This tests only the tail and does not locate a
precise failure threshold or identify a firmware defect. The checked-in
[probe](../../tools/PrimerBypass.cs) passed all 16 samples after limiting
each MPSSE byte command to 512 bytes. See [bench procedure](../tang20k.md).
No upstream programmer source was used.

## Final application check

StateForge checkout da210ee, evidence file docs/evidence/primer20k-2026-11-14.json,
Load.Image (sf_primer20k.fs). The BoardTest Windows host files were checked
against the local evaluation manifest. No design or third-party binary is bundled.

- FS SHA-256 `798d1d98e0a4d9c6ccb1c23924d6720f4d2141787e7349cf166c6767abb1bdaf`
- Payload SHA-256 `ed95ff445d567b52ed7f1b74e6affbeb2386cb5cd8fa61f9e63faf300aa2692d`
- 907418 bytes, post-load STATUS 0x6020, USERCODE 0x0000B1C9.
- Both final invocations returned the same [receipt](primer-load.json) and
  [logical trace](primer-sram.jsonl). Trace batches 4–5 cover erase, 6 shifts
  the payload, 7 reads ID and status, 8 reads USERCODE.
- The independent listener accepted one fresh boot per invocation. See
  [1 MHz requested](primer-uart-1.json) and [6 MHz requested](primer-uart-6.json).
  Each received 72 bytes, sent 17 and accepted UART DRIVER, UART READY,
  UART RX PASS, UART WORKER and STATEFORGE TANG20K PASS in order.

Elapsed CLI times were 4.64 and 4.55 seconds respectively. A 1 MHz clock
would require at least 7.26 seconds for the payload alone. Treat physical
clock compliance as unresolved. Do not rely on this adapter to enforce a
strict TCK limit until measured independently. The UART reports deliberately
leave image identity unasserted. The USERCODE is a reusable marker. This is
one bench configuration, without full SRAM readback, cross-platform or
multi-TAP qualification. FPL-024 stays Draft.

Use a fresh trace and report per run, an exclusive board and a verified
BoardTest executable. Supply the confirmed file paths in $img and $client,
a new writable run directory in $a and the requested rate in $hz. Do not
continue on errors. In a separate terminal run the listener immediately
before loading and wait for its listening message.

~~~powershell
if (!(Test-Path -LiteralPath $a -PathType Container)) { throw }
if (!(Test-Path -LiteralPath (Split-Path $client) -PathType Container)) { throw }
& $client serial COM7 "$a/uart.json" 1
~~~

~~~powershell
$d='src/FpgaLoader.Cli/bin/Release/net11.0'
foreach ($p in $d,$a,(Split-Path $img)) { if (!(Test-Path -LiteralPath $p -PathType Container)) { throw } }
if ((Get-FileHash -LiteralPath $img).Hash -ne '798d1d98e0a4d9c6ccb1c23924d6720f4d2141787e7349cf166c6767abb1bdaf') { throw }
$cli=Join-Path $d 'fpgaloader.dll'
$env:FPGALOADER_USB_BACKEND='winusb'
$hash='ed95ff445d567b52ed7f1b74e6affbeb2386cb5cd8fa61f9e63faf300aa2692d'
$conn=@('--board','tangprimer20k','--ftdi-channel','A','--freq',$hz,'--ftdi-serial','FactoryAIOT Pro','--json')
dotnet $cli image inspect $img --json
dotnet $cli plan sram.load $img @conn --expected-sha256 $hash
dotnet $cli detect @conn
# Only after confirming one expected TAP, the volatile plan and listener readiness
dotnet $cli sram load $img @conn --trace "$a/load.jsonl" --expected-sha256 $hash
dotnet $cli device status @conn
~~~

## Offline regression

Git trees for src, tests and tools respectively (git rev-parse HEAD:src HEAD:tests HEAD:tools)

- e47fa90138a792904370cd3f3de5b9f9d85a2662
- 205bd34a3ef1625621a9ecd7787647bd88fb7b20
- acf79d29afbfb91ce1bc97ff0d6104be63604075

GowinSramTests exercises GowinFsParser, GowinDevice, SimulatedJtagTransport
and FtdiMpsseUsbTransport. CommandAndSurfaceParityTests checks marker flow
through SramProgrammingHandler. The original status-only assertion and four
malformed fields reproduced the defect before correction. After correction
78 core, 17 property and 88 host tests passed, zero failed/skipped.
UserCode fuzzing used seed 20261218 for 512 valid and 512 corrupt fields.
The same seed generated long-scan fixtures. No new minimized counterexample.
StrictDoc 0.33.1 exported HTML successfully.

Coverlet collector 10.1.1 measured 2438/6011 lines and 1395/4183 branches
across the five assemblies below with the 88 Windows host tests. GowinDevice
alone measured 76.55% lines and 62.5% branches. Hardware runs and the
abstractions assembly were outside instrumentation.

~~~powershell
$t='tests/FpgaLoader.Host.Tests'
$sdk=Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
foreach ($p in $t,$a,$sdk,'docs/requirements') { if (!(Test-Path -LiteralPath $p -PathType Container)) { throw } }
$env:FPGALOADER_USB_BACKEND='offline-guard'
$env:FPGALOADER_FUZZ_SECONDS='10'
dotnet test FPGALoader.slnx -c Release --no-restore -m:4
dotnet test $t -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/finalcoverage" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Transports.Usb]*,[FpgaLoader.Devices]*,[FpgaLoader.Formats]*,[FpgaLoader.Commands]*,[FpgaLoader.Transports.Simulated]*"
strictdoc export docs/requirements --formats html --output-dir "$a/doc" --no-parallelization
Set-Location -LiteralPath $t
dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Devices.csproj -m '**/VendorDevices.cs' -c 3 --test-case-filter 'FullyQualifiedName~GowinSramTests' -O "$a/finalmutation" --reporter json
~~~

Stryker.NET 5.2.0 used net11.0 analysis after framework discovery warnings.
The first run with 25 tests killed 61 mutants, with 37 survivors. After
adding instruction-order, status, failure and cancellation assertions, the
30-test run killed 78, with 21 survivors and 244 uncovered (22.74% overall
for VendorDevices.cs, which also contains unrelated device paths).
25 compile errors and 34 ignored mutants in that file were excluded.
Remaining survivors include edit-bit checking, idle timing, cancellation
boundaries and diagnostics. Mutation coverage excludes the transport and parser.
