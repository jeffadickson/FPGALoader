# FPGALoader

Clean-room **.NET 11 / C# 15** universal FPGA programmer inspired by [`trabucayre/openFPGALoader`](https://github.com/trabucayre/openFPGALoader), designed around typed railroad commands, batched JTAG/SPI/DFU transports, declarative catalogs, offline preflight planning, and first-class CLI, compatibility CLI, JSON, and MCP surfaces.

## Architecture Overview

- `FpgaLoader.Abstractions` — pure contracts: `CommandResult<T>`, `CommandError` (`OutcomeUnknown` + `RecoveryReport`), `CommandRegistry`, `HostAuthorizationPolicy`, `AdapterSessionPool`, `IBatchedJtagTransport`, `ISpiTransport`, `IDfuTransport`, and capability-composed device traits (`ISramProgrammable`, `ISpiBridgeProvider`, `IBpiBridgeProvider`, `IInternalFlashProgrammable`, `IDnaReadable`, `IRegisterReadable`, `IOtpProgrammable`).
- `FpgaLoader.Catalog` — declarative JSON catalogs (`cables.json` [73], `parts.json` [351], `boards.json` [174], `flash-quirks.json` [65]) imported reproducibly via `tools/import_openfpgaloader_catalog.py` into `FrozenDictionary` lookups with runtime JSON overlay support and referential-integrity validation.
- `FpgaLoader.Formats` — bounded, zero-hardware streaming/span parsers (`.bin`/`.rbf`, Xilinx `.bit`, Gowin `.fs`, Intel `.hex`/`.mcs`, Lattice `.bit`, Altera `.pof`, `.svf`, `.bsd`, plus bounded `.gz` decompression).
- `FpgaLoader.Jtag` — 16-state IEEE 1149.1 TAP FSM, `JtagBatchBuilder`, multi-TAP chain discovery and selected-TAP BYPASS routing (`--index-chain`, `--misc-device`), SVF executor, and version-1 JSONL tracer with SHA-256 bulk digests.
- `FpgaLoader.Memory` — JEDEC `0x9F` + JESD216 SFDP auto-geometry `SpiFlashEngine`, CFI `BpiFlashEngine`, sector-aligned erase/write/verify planner, `OutcomeUnknown` recovery reporting, and SHA-256 verified `BridgeBitstreamStore`.
- `FpgaLoader.Transports.*` — unified `libusb-1.0` + `hidapi` substrate (`[LibraryImport]`) with FTDI MPSSE/SPI, CH347, CMSIS-DAP, DirtyJTAG, and USB DFU 1.1; optional `libftdi` legacy parity backend; pure managed async TCP XVC (client + server) and OpenOCD Remote Bitbang; and deterministic behavioral `Transports.Simulated` with fault injection.
- `FpgaLoader.Devices` — capability-composed drivers across Gowin, Xilinx/AMD, Lattice, Intel/Altera, Efinix, Anlogic, Cologne Chip, and QuickLogic, each tagged with an explicit `QualificationLevel`.
- `FpgaLoader.Commands` — shared `ProgrammerService` implementing two-phase `Validate -> Authorize -> CompilePlan -> AcquireAdapter -> Execute -> Reconcile`.
- `FpgaLoader.Cli` (`fpgaloader`) — modern subcommand CLI, JSON automation mode, and stdio MCP server (`fpgaloader mcp`).
- `FpgaLoader.Cli.Compat` (`openfpgaloader-cs`) — drop-in `openFPGALoader`-compatible flag translator dispatching onto the exact same `ProgrammerService`.

## Quick Start (.NET 11 / C# 15)

```bash
dotnet build FPGALoader.slnx -c Release
dotnet test FPGALoader.slnx -c Release

# Modern CLI (simulated bench target)
dotnet run --project src/FpgaLoader.Cli -c Release -- catalog boards
dotnet run --project src/FpgaLoader.Cli -c Release -- detect --simulate
dotnet run --project src/FpgaLoader.Cli -c Release -- sram load my.fs --board tangprimer20k --simulate --dry-run

# openFPGALoader-compatible CLI
dotnet run --project src/FpgaLoader.Cli.Compat -c Release -- --list-boards
dotnet run --project src/FpgaLoader.Cli.Compat -c Release -- --detect --simulate

# MCP server over stdio (read-only by default; opt-in writes explicitly)
dotnet run --project src/FpgaLoader.Cli -c Release -- mcp --simulate --enable-sram
```

## Documentation & Requirements

- [Architecture & Parity Matrix](docs/architecture.md)
- [StrictDoc Requirements](docs/requirements/fpgaloader.sdoc)
- [Engineering Guidelines](AGENTS.md)
