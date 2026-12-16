# Offline programmer verification, 2026-12-15

Tested working sources committed as d611b2f (including 6378dfa), starting
from f45c238. Windows, .NET SDK 11.0.101, pinned RailwayForge and LogForge
submodules. No USB scan, connection or physical board test was requested
or performed. No requirement was promoted beyond Draft.

| Requirement | Implementation | Checks |
|---|---|---|
| FPL-001, 009, 014 | ProgrammerService, CommandRegistryBuilder, individual handlers | Host regression suite, CLI JSON preview and generated board matrix |
| FPL-010, 012 | EndpointResolver, ProgrammingPlanCompiler, ResolvedEndpoint | QualificationRequiresExplicitMode, ExhaustiveDfuFlagParity, Round6/7 host tests |
| FPL-011 | Models, DeviceContracts and SRAM, flash and SVF handlers | PreviewsNeverClaimExecution, CLI dry-run reproduction |
| FPL-007, 008, 013 | AdapterSessionFactory, GowinDevice, Gw2aSpiTransport | ForwardingMatchesTn653AndRejectsMalformedFrames, RandomFramesMatchIndependentBitOrderOracle |
| FPL-015 | EndpointResolver, FTDI USB and legacy transports | ImpossibleClockCeilingsAreRejected, divisor property, both Tang plans |

## Results

Release tests with FPGALOADER_FUZZ_SECONDS=12 passed 76 core, 17 property
and 37 host tests with zero failures or skips. The time setting is a property
budget input, not a measured duration. CsCheck found (2 Hz, divideBy5=false)
after three shrinks, seed arfD4lMYm3K2. The old divisor saturated at 65535.
The repaired property checks the exact rational inequality. The filtered
replay passed. Fixed regressions cover 2, 457 and 91 Hz. The SPI oracle
used seed 653011 and 256 frames. DFU checks covered 16 flag combinations.
Other generated inputs used the frameworks' defaults without saved passing seeds.

Coverlet collector 10.1.1, 37 host tests only, Release. With the six
assemblies in the command below, coverage was 2245/4281 lines and 851/2455
branches (52.44% and 34.66% as reported). Commands alone reported 76.08%
and 54.28%. Legacy FTDI was unexecuted, USB 2.92% and 1.84%. These figures
exclude core and property test execution, other projects and native code.
An earlier solution-wide collection lacked collectors on core and property
projects. No combined solution rate is claimed.

Stryker.NET 5.2.0 used the SDK MSBuild.dll after the default VS 2022 resolver
failed. First GW2A run killed 20, survived 7 and uncovered 3. After expanding
the deterministic transport test, 29 killed, 1 survived, 0 uncovered and
0 timed out (96.67%). Of 414 candidates, 362 ignored and 22 compile errors
were excluded. The survivor changes ConfigureAwait(false) to true on line
41. The test double completes synchronously. This run applies only to
Gw2aSpiTransport.cs and the named test at the time of the run. Subsequent
changes to unrelated host code were covered by the final Release suite.

StrictDoc 0.33.1 exported all 15 draft requirements to HTML. The support
matrix regenerated without a content difference for 174 boards. Both
Tang profiles passed offline SRAM and explicit mode-011 flash planning,
and simulated detection. The previous simulated DFU verify preview failed
with dfu_flag_unsupported and exit 1 as required. A normal simulated flash
preview returned zero bytes written, verification requested and verified false.

## Reproduction

Run from the repository root with initialized submodules, StrictDoc 0.33.1
and dotnet-stryker 5.2.0 available. Use a fresh output directory.

```powershell
$root = if ($env:CODEX_ARTIFACT_ROOT) { $env:CODEX_ARTIFACT_ROOT } else { 'E:\Artifacts' }
if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Missing artifact root' }
$a = Join-Path $root ('FPGALoader-' + [guid]::NewGuid())
if (!(Test-Path -LiteralPath $a -PathType Container)) { New-Item -ItemType Directory -Path $a }
if (!(Test-Path -LiteralPath $a -PathType Container)) { throw 'Missing output directory' }
foreach ($d in 'tests/FpgaLoader.Host.Tests','tests/FpgaLoader.PropertyTests','docs/requirements','tools') {
    if (!(Test-Path -LiteralPath $d -PathType Container)) { throw $d }
}
$env:FPGALOADER_FUZZ_SECONDS='12'
dotnet test FPGALoader.slnx -c Release -m:4
Remove-Item -LiteralPath Env:FPGALOADER_FUZZ_SECONDS
$env:CsCheck_Seed='arfD4lMYm3K2'
dotnet test tests/FpgaLoader.PropertyTests -c Release --no-build --filter 'FullyQualifiedName~SimdIsAllErased_TryPackAsciiBytes_AndFtdiDivisor_HoldProperties'
Remove-Item -LiteralPath Env:CsCheck_Seed
dotnet test tests/FpgaLoader.Host.Tests -c Release --no-build --collect:"XPlat Code Coverage" --results-directory "$a/full" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include="[FpgaLoader.Commands]*,[FpgaLoader.Devices]*,[fpgaloader]*,[FpgaLoader.Abstractions]*,[FpgaLoader.Transports.Usb]*,[FpgaLoader.Transports.FtdiLegacy]*"
strictdoc export docs/requirements --formats html --output-dir "$a/strict-final" --no-parallelization
dotnet run --file tools/SupportMatrix.cs -c Release > "$a/recheck.md"
git diff --no-index --ignore-cr-at-eol docs/support-matrix.md "$a/recheck.md"
$sdk=Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$(dotnet --version)"
if (!(Test-Path -LiteralPath $sdk -PathType Container)) { throw 'Missing SDK' }
Push-Location -LiteralPath tests/FpgaLoader.Host.Tests
try {
    dotnet stryker --msbuild-path "$sdk/MSBuild.dll" -p FpgaLoader.Devices.csproj -m '**/Gw2aSpiTransport.cs' -c 2 --test-case-filter 'FullyQualifiedName~ForwardingMatchesTn653' -O "$a/mutation2" --reporter json
} finally { Pop-Location }
```

See [the bench handoff](../tang20k.md) for remaining physical validation.
