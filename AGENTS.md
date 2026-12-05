# FPGALoader Development Instructions

## Clean-Room Boundary

- Derive all protocol framing, bitstream formats, JTAG opcodes, SFDP/CFI memory commands, and USB endpoint interactions from public vendor and standards specifications (IEEE 1149.1/1532, JEDEC JESD216 SFDP, CFI, USB DFU 1.1, FTDI AN_108, ARM CMSIS-DAP, Xilinx XVC 1.0, UG470/UG570, Gowin SUG502, Lattice TN1260).
- Never copy or port-translate GPL/LGPL C++ source files from upstream tools. Verify parity through independent fixtures, behavioral/RTL simulation, and version-1 JSONL logical traces.

## Shared Typed Commands & Railroad Policy

- Every user-visible action in `fpgaloader`, `openfpgaloader-cs`, JSON mode, and MCP must invoke a shared `ITypedCommand<TRequest, TResponse>` registered in `CommandRegistry`.
- Keep UI and transport adapters thin: parsing flags/JSON and formatting responses belong in `Cli` / `Cli.Compat`; validation, authorization, planning, exclusive locking, and hardware execution belong in `FpgaLoader.Commands`.
- Compose railroad stages (`Validate -> Authorize -> CompilePlan -> AcquireAdapter -> Execute -> Reconcile`) via `CommandResult<T>`.
- Any transport failure or timeout after a hardware write/erase instruction must return `CommandResult.Fail(..., outcomeUnknown: true)` with a structured `RecoveryReport` and must never automatically replay the write.

## Authorization & Safety

- Separate offline plan compilation (`plan.compile` / `--dry-run`) from hardware execution.
- Require explicit host authorization tiers (`VolatileWrite`, `PersistentWrite`, `RawJtag`, `BoundaryDrive`, `IrreversibleFuse`) before mutating target state.
- Serialize competing operations targeting the same adapter key through `AdapterSessionPool`; allow independent adapters to execute concurrently.

## Verification

- Trace requirements in `docs/requirements/fpgaloader.sdoc` (`FPL-001`..`FPL-010`).
- Record qualification status per `(Family, Operation, Transport)` using `QualificationLevel` (`Simulated`, `ModelVerified`, `BenchQualified`, `Experimental`).
- Keep `TreatWarningsAsErrors` and XML documentation clean on all library assemblies.
