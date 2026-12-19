# FPGALoader

Clean-room **.NET 11 / C# 15** universal FPGA programmer inspired by [`trabucayre/openFPGALoader`](https://github.com/trabucayre/openFPGALoader), designed around typed railroad commands, batched JTAG/SPI/DFU transports, declarative catalogs, offline preflight planning, and first-class CLI, compatibility CLI, JSON, and MCP surfaces.

## Architecture Overview

- `FpgaLoader.Abstractions` — pure contracts: `CommandResult<T>` (backed by zero-boxing `RailwayForge` `[Union]` `Result<T, CommandError>` with compile-time `RF0001`/`RF0002`/`RF0003` analyzers), `CommandError` (`IForgeError`, `OutcomeUnknown` + `RecoveryReport`), `CommandRegistry`, `HostAuthorizationPolicy`, `AdapterSessionPool`, `IBatchedJtagTransport`, `ISpiTransport`, `IDfuTransport`, and capability-composed device traits (`ISramProgrammable`, `ISpiBridgeProvider`, `IBpiBridgeProvider`, `IInternalFlashProgrammable`, `IDnaReadable`, `IRegisterReadable`, `IOtpProgrammable`).
- `FpgaLoader.Catalog` — declarative JSON catalogs (`cables.json` [73], `parts.json` [351], `boards.json` [174], `flash-quirks.json` [65]) imported reproducibly via `tools/import_openfpgaloader_catalog.py` into `FrozenDictionary` lookups with runtime JSON overlay support and `RailwayForge.ValidationBag` integrity checks.
- `FpgaLoader.Formats` — bounded, zero-hardware streaming/span parsers (`.bin`/`.rbf`, Xilinx `.bit`, Gowin `.fs`, Intel `.hex`/`.mcs`, Lattice `.bit`, Altera `.pof`, `.svf`, `.bsd`, plus bounded `.gz` decompression).
- `FpgaLoader.Jtag` — 16-state IEEE 1149.1 TAP FSM, `JtagBatchBuilder`, multi-TAP chain discovery and selected-TAP BYPASS routing (`--index-chain`, `--misc-device`), SVF executor, and version-1 JSONL tracer with SHA-256 bulk digests.
- `FpgaLoader.Memory` — JEDEC `0x9F` + JESD216 SFDP auto-geometry `SpiFlashEngine`, CFI `BpiFlashEngine`, sector-aligned erase/write/verify planner, `OutcomeUnknown` recovery reporting, and SHA-256 verified `BridgeBitstreamStore`.
- `FpgaLoader.Transports.*` — WinUSB, usbfs, IOKit, portable libusb, HID and optional libftdi. Protocols include FTDI MPSSE/SPI, CH347, CMSIS-DAP, DirtyJTAG, USB DFU 1.1, TCP XVC and OpenOCD Remote Bitbang. Simulated transports support deterministic fault injection.
- `FpgaLoader.Devices` — capability-composed drivers across Gowin, Xilinx/AMD, Lattice, Intel/Altera, Efinix, Anlogic, Cologne Chip, and QuickLogic, each tagged with an explicit `QualificationLevel`.
- `FpgaLoader.Commands` — shared `ProgrammerService` implementing two-phase `Validate -> Authorize -> CompilePlan -> AcquireAdapter -> Execute -> Reconcile`, instrumented with zero-overhead `LogForge.StaticLogger` telemetry (`Log.Stage`, non-boxing `LogField`s, optional NDJSON file / TCP / UDP streaming).
- `FpgaLoader.Tui` — zero-dependency Truecolor ANSI terminal workbench (`fpgaloader tui`) with Dashboard, searchable 174-board/73-cable/351-part Catalog Browser, Operations & RailwayForge Preflight Plan tab, and live LogForge stream viewer.
- `FpgaLoader.Cli` (`fpgaloader`) — modern subcommand CLI, JSON automation mode, interactive TUI (`fpgaloader tui`), and stdio MCP server (`fpgaloader mcp`).
- `FpgaLoader.Cli.Compat` (`openfpgaloader-cs`) — drop-in `openFPGALoader`-compatible flag translator dispatching onto the exact same `ProgrammerService`.

## Quick Start (.NET 11 / C# 15)

Check the [generated board profiles](docs/support-matrix.md) and
[Tang 20K bench procedure](docs/tang20k.md) before connecting. Catalog data
identifies parts and adapters. All live profiles remain experimental.
For an existing checkout missing RailwayForge or LogForge, run
`git submodule update --init --recursive` from the repository root.
The SDK pin is in `global.json`.

### USB backend selection

**Tang Primer 20K clock limitation.** With the Sipeed JTAG Debugger,
omit `--freq` to accept the adapter's own timing. An explicit ceiling
returns `jtag_clock_uncontrolled` because the tested debugger ignored
clock divisors. For a target with a strict limit, use a programmable probe.
Physical FTDI plans expose `requestedClockHz` and leave `effectiveClockHz`
null before acquisition. Recompile typed clients for nullable clock fields.
See [BYPASS measurements and limitations](docs/evidence/primer-clock.md).

Windows defaults to the system WinUSB API for compatible interfaces. A
probe with an accessible WinUSB driver and registered interface GUID needs
no third-party USB DLL. Linux defaults to usbfs and macOS to IOKit.
Both are experimental and lack physical verification. See the
[USB validation record](docs/evidence/native-usb.md).

| FPGALOADER_USB_BACKEND | Behavior |
|---|---|
| unset or `auto` | Try the host native driver first. Use libusb if native discovery is unavailable or finds no applicable interface |
| `winusb` | Require native Windows access. Fail if unavailable |
| `usbfs` | Require Linux sysfs and usbfs access. No kernel driver is detached |
| `iokit` | Require macOS IOKit access. No interface is seized |
| `libusb` | Use libusb directly, including on Windows |

This is a host process setting. In PowerShell, set
`$env:FPGALOADER_USB_BACKEND = 'libusb'` for a compatibility run, then
`Remove-Item -LiteralPath Env:FPGALOADER_USB_BACKEND` to restore automatic selection.
Scans list one backend at a time. On mixed-driver systems, scan with
`libusb` explicitly to see devices outside the native list.
The scan's `backend` identifies the source. WinUSB reports Windows hub
and port in `busNumber` and `deviceAddress`. Libusb uses its own bus and
device address. Rescan after switching and prefer a unique serial.
Serial mismatch, ambiguity, an open failure or an I/O error stops the
operation. The application never retries a transfer on another backend.

For libusb on Windows the normal DLL search runs first. If it fails, FPGALoader checks
`%USERPROFILE%\tools\oss-cad-suite\lib\libusb-1.0.dll`, then dated copies under
`%USERPROFILE%\tools\oss-cad-suite-YYYYMMDD\oss-cad-suite\lib`, newest first.
Use trusted installations matching the process architecture. The loader does
not install drivers, copy DLLs or edit PATH. Without OSS CAD Suite, place a
compatible libusb next to the application or on PATH. Linux and macOS retain
their existing lookup rules.

Use `usb scan --json` to identify adapters. A shared VID/PID can match several
cables. An unresolved cable ID is left unset. The SIPEED JTAG Debugger on
0403:6010 selects the generic `ft2232` profile. Its product string identifies
the probe, not the attached FPGA. See [Tang 20K detection](docs/tang20k.md)
for the serial-selected IDCODE check and limits of the physical test.

Automation clients should check `dryRun` before treating a receipt as
execution evidence. Previews return zero actual counts, separate
`plannedBytes` or `plannedOperations`, and no measured geometry, ID or
status. Flash `verificationRequested` describes intent. Only `verified`
reports success. Geometry is nullable for previews and DFU. The SRAM
ID and status are now nullable. Recompile typed consumers after updating.
For Gowin SRAM, a successful load without an FS `//UserCode:` declaration
returns `verified=false`. With a declaration, the device must match it after
an observed erase and fresh DONE. The receipt includes `observedUserCode`.
This checks a design marker, which can be reused. The SHA-256 checks the input.
Neither proves complete memory readback. See [Primer hardware evidence](docs/evidence/primer-sram.md).

Image-free `plan` requests query capabilities only. Pass the file to check
payload constraints. Simulated DFU is unsupported, including dry runs.

```bash
git clone --recursive https://github.com/jeffadickson/FPGALoader.git
cd FPGALoader
dotnet build FPGALoader.slnx -c Release
dotnet test FPGALoader.slnx -c Release

# Modern CLI (simulated bench target + optional LogForge telemetry)
dotnet run --project src/FpgaLoader.Cli -c Release -- catalog boards
dotnet run --project src/FpgaLoader.Cli -c Release -- detect --simulate --log-level info
dotnet run --project src/FpgaLoader.Cli -c Release -- sram load my.fs --board tangprimer20k --simulate --dry-run

# Interactive Truecolor ANSI TUI (press [g] inside the TUI to toggle LogForge live logging)
dotnet run --project src/FpgaLoader.Cli -c Release -- tui --simulate --board tangprimer20k
dotnet run --project src/FpgaLoader.Cli -c Release -- tui --simulate --enable-logging --log-level debug

# openFPGALoader-compatible CLI
dotnet run --project src/FpgaLoader.Cli.Compat -c Release -- --list-boards
dotnet run --project src/FpgaLoader.Cli.Compat -c Release -- --detect --simulate

# MCP server over stdio (read-only by default; opt-in writes explicitly)
dotnet run --project src/FpgaLoader.Cli -c Release -- mcp --simulate --enable-sram
```

## Read-Only Git Bitstream Checkout (`git:<rev>:<path>`) & Hash Pinning

FPGALoader supports loading and inspecting bitstreams directly from a local Git object without modifying your working tree, touching submodules, or executing Git checkout filters/hooks:

```bash
# Inspect or plan a bitstream from a specific commit or tag
dotnet run --project src/FpgaLoader.Cli -c Release -- image inspect git:HEAD~1:builds/top.fs
dotnet run --project src/FpgaLoader.Cli -c Release -- plan sram.load git:v1.2.0:builds/top.fs --board tangprimer20k --simulate

# Load SRAM or program flash directly from Git with optional SHA-256 verification
dotnet run --project src/FpgaLoader.Cli -c Release -- sram load git:main:builds/top.fs --board tangprimer20k --simulate --expected-sha256 <64-hex>
dotnet run --project src/FpgaLoader.Cli -c Release -- flash write git:HEAD:builds/fw.bin --board tangprimer20k --simulate --verify --expected-sha256 <64-hex>
```

Security and provenance guarantees:
- Uses strictly read-only local `git cat-file` plumbing (`-c core.autocrlf=false`, non-interactive) with timeout and bounded size (`64 MiB` default).
- Rejects remote URLs, flag injection (leading `-`), control characters, rooted paths, and `..` traversal segments.
- When hosted under restricted servers (such as `fpgaloader mcp`), Git resolution is confined to the server's workspace repository root.
- Records resolved `git_repo`, `git_rev`, `git_commit`, and `git_path` inside `ParsedImage.Metadata`.

## Documentation & Requirements

- [Architecture & Parity Matrix](docs/architecture.md)
- [StrictDoc Requirements](docs/requirements/fpgaloader.sdoc)
- [Engineering Guidelines](AGENTS.md)
