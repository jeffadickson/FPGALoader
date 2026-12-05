# 5-Specialist Code Review Iterations & Resolution Evidence

**Repository:** `j:\dev\FPGALoader` (`.NET 11` / `C# 15`, `TreatWarningsAsErrors = true`)  
**Review Panel:** Five independent specialist subagents reviewing the codebase across **3 complete rounds**:
1. **Reviewer 1** — Embedded FPGA & Hardware Protocol Specialist
2. **Reviewer 2** — SIMD & .NET 11 / C# 15 Performance Architect
3. **Reviewer 3** — Async, Multitasking & Concurrency Reviewer
4. **Reviewer 4** — RailwayForge, Safety & Security Architect
5. **Reviewer 5** — CLI, TUI, MCP & Testing Specialist

Also includes the **Read-Only Local Git Bitstream Checkout (`git:<rev>:<path>`)** feature (`GitBitstreamSource`, `ImageFormatRegistry`, `BridgeBitstreamStore`, `ProgrammerService`, CLI/MCP surfaces, and `README.md` documentation).

---

## Round 1 Summary & Implemented Fixes

### Reviewer 1 — Embedded FPGA & Hardware Protocols (19 findings -> Resolved)
- **SPI Flash 4-Byte Mode & Cleanup (`SpiFlashEngine.cs`):** Added `Enter4ByteAsync` (`0xB7`) prior to 4-byte `EraseAsync` operations, ensured `TryExit4ByteModeAsync` (`0xE9`) runs in `finally` across read/stream/erase/write, added 64 KiB `0xD8` fallback when `SectorEraseOpcode == 0`, overflow-safe bounds checks, short-read guards, unaligned non-`0xFF` boundary-sector read-modify-write preservation, and SR1 non-BP bit preservation (e.g. `QE`/Macronix/ISSI bits) during `SetProtectionAsync`.
- **JTAG/USB/Network Framing (`CableDrivers.cs`, `FtdiMpsseUsbTransport.cs`, `NetworkTransports.cs`, `SimulatedTransports.cs`):** Fixed CH347/CMSIS-DAP/DirtyJTAG packet framing, chunking, `IdleClocks`, `DAP_OK` checks, and MSB-first bit ordering; stripped FTDI 2-byte modem status packets at every 512-byte boundary with an empty-packet retry cap; fixed XVC `max_vector_len` chunking and 1-bit shift+exit transitions; updated `SimulatedJtagTransport` multi-TAP SRAM slicing, `0x21`/`0xDC`/`0x52`/`0xE9` SPI opcodes, and Xilinx `CFG_OUT` bit-reversed status register.
- **Parsers & Device Drivers (`VendorDevices.cs`, `DeviceContracts.cs`, `SvfParser.cs`, `BsdlParser.cs`, `SvfExecutor.cs`, `AlteraPofParser.cs`, `ProgrammerService.cs`):** Implemented Xilinx Type 1 `STAT` read via `CFG_IN` + `CFG_OUT`, `ImageBitOrder.LsbFirst` support on `ISramProgrammable`/`GowinDevice`/`XilinxDevice`, `ForceTestLogicReset` and full `RUNTEST` timing (`TCK`/`SCK`/`SEC`/`ENDSTATE`), parenthesized SVF tokenization, balanced-paren BSDL parsing, `AlteraPofParser` empty `0x0011` validation, CH347 interface index (`2` / `4`), and multi-segment flash programming in `WriteFlashAsync`.

### Reviewer 2 — SIMD & .NET 11 Performance (8 findings -> Resolved)
- **`BitstreamSimd.cs`:** Added AVX2 `Avx2.Shuffle` nibble-LUT fast path in `ReverseBits` and `Avx2.SumAbsoluteDifferences` fast path in `Checksum16`.
- **Zero-Allocation Hot Paths (`ParsedImage.cs`, `GowinFsParser.cs`, `LatticeBitParser.cs`, `JtagBatchBuilder.cs`, `JtagChainController.cs`, `SvfExecutor.cs`, `SpiFlashEngine.cs`, `TracingJtagTransport.cs`):** Replaced array allocations with `stackalloc` SHA-256 buffers, added a 256-entry `Crc16ArcTable` LUT, switched Lattice end-header scan to span `IndexOf`, adopted `CollectionsMarshal.SetCount`, fast byte-aligned `PackData`/`UnpackData`/`WriteBits`, `BinaryPrimitives`, `ArrayPool<byte>.Shared` bounded streaming, cached SPI command arrays, single-pass `IndexOfFirstMismatch`, `[GeneratedRegex]` timeouts, and `.NET 11` `System.Threading.Lock` in `TracingJtagTransport`.

### Reviewer 3 — Async, Multitasking & Concurrency (13 findings -> Resolved)
- **Channel & Session Lifecycle (`ProgrammerService.cs`, `TracingJtagTransport.cs`, `AdapterSessionPool.cs`):** Reworked `DumpFlashAsync` bounded `Channel<byte[]>` pipeline around atomic `.tmp` files and cancellation-safe `Task.WhenAll`; added `try/catch` disposal on `OpenJtagSessionAsync` init/clock/trace errors; wrapped `TracingJtagTransport.DisposeAsync` in `try/finally`; normalized and made `AdapterSessionPool` `IDisposable`.
- **Transports & TUI (`NetworkTransports.cs`, `FtdiMpsseUsbTransport.cs`, `LibFtdiMpsseTransport.cs`, `FpgaTuiState.cs`, `FpgaTuiApp.cs`):** Disposing sockets on cancellation in `XvcClientTransport`/`RemoteBitbangTransport` (+ 1s disconnect timeout); async reads and `backendLock` serialization in `XvcServerHost`; `logLock` synchronization + atomic `SnapshotViewState()` + zero-overhead `LogForge` cleanup on `FpgaTuiState.Dispose()`; redirected-stdin and clean cancellation exit in `FpgaTuiApp.RunAsync`.

### Reviewer 4 — RailwayForge, Safety & Security (10 findings -> Resolved)
- **Authorization & Policy (`AuthorizationPolicy.cs`, `ProgrammerService.cs`):** Fixed fail-closed switch default in `HostAuthorizationPolicy.Authorize`; enforced `Descriptor.RequiredTier` centrally in `DelegateCommand.ExecuteAsync`; enforced `VolatileWrite` authorization inside `OpenSpiFromSessionAsync` whenever `!skipLoadBridge` (blocking ReadOnly `flash.dump` SRAM bridge bypass); eliminated double-read TOCTOU via `CompilePlanCoreAsync`.
- **Confinement, Bounding & Git Checkout (`GitBitstreamSource.cs`, `ImageFormatRegistry.cs`, `BsdlParser.cs`, `SvfParser.cs`, `BridgeBitstreamStore.cs`):** Added `workspaceRoot` path confinement + reparse-point checks, blocked arbitrary `--libftdi` under restricted hosts, bounded all file/gzip/SVF/overlay reads, verified optional `--expected-sha256` with `CryptographicOperations.FixedTimeEquals`, locked MCP server hardware endpoints (`board`/`cable`/`part`/`simulate`) to startup configuration, and implemented read-only local `git:<rev>:<path>` resolution via `git cat-file` plumbing.

### Reviewer 5 — CLI, TUI, MCP & Testing (11 findings -> Resolved)
- **`ModernCli.cs`, `CompatArgTranslator.cs`, `McpServerHost.cs`, `FpgaTuiRenderer.cs`, `FpgaTuiController.cs`:** Wired `--log-*` validation (`--log-level off` no-op, exit code `2` on invalid) across all CLI subcommands; expanded `RunJsonBatchAsync` to all 16 commands; added `plan` subcommand, `--expected-sha256`, and `--skip-load-bridge`; bounds-checked Compat `--altsetting` (`0..255`); surfaced `OutcomeUnknown` recovery guidance across Compat CLI and MCP; fixed narrow TUI layout, `[?]` help, and Flash `[P]` plan; added `GitBitstreamAndSimdTests` and `McpAndCliSurfaceTests`.

---

## Round 2 Summary & Implemented Fixes

### Additional Fixes Across Reviewers 1–5
1. **Reviewer 1 (`CableDrivers.cs`, `FtdiMpsseUsbTransport.cs`, `ProgrammerService.cs`):**
   - Fixed `Ch347JtagTransport.ClockBitSequenceAsync` to emit `CmdBitOpRead` (`0xD1`) instead of write-only `0xD2` when `captureTdo == true`.
   - Aligned FTDI JTAG & SPI `BulkReadAsync` lengths to 512-byte `wMaxPacketSize` multiples to avoid `LIBUSB_ERROR_OVERFLOW`.
   - Pre-validated `VolatileWrite` bridge authorization, checked segment offsets, and `SpiFlashEngine.PlanWrite` across all multi-segment records before erasing segment `0` in `WriteFlashAsync`, upgrading any post-segment-0 failure to `OutcomeUnknown`.
2. **Reviewer 2 (`ImageFormatRegistry.cs`, `VendorDevices.cs`, `JtagBatchBuilder.cs`):**
   - Converted bounded read/decompression byte accumulators to `long total = 0`; added `checked(wirePayload.Length * 8)` and `(int)(((uint)bitCount + 7) >> 3)` / `checked(tdiOffset + byteCount)` overflow guards.
3. **Reviewer 3 (`NetworkTransports.cs`, `GitBitstreamSource.cs`, `AdapterSessionPool.cs`, `FpgaTuiState.cs`, `ProgrammerService.cs`):**
   - Synchronized `XvcServerHost` client registration via `TaskCompletionSource` gate under `clientsLock` and awaited `acceptLoop` before teardown in `DisposeAsync`.
   - Enforced a 30s default timeout, killed-process wait + stderr drain on size overflow, and `Win32Exception`/`NotSupportedException` guards in `GitBitstreamSource`.
   - Added atomic `Interlocked.Exchange` dispose and per-gate `ActiveCount` reference counting in `AdapterSessionPool`.
   - Serialized `LogForge` state transitions across `SetLoggingEnabled` and `Dispose()` via `logTransitionLock`; guarded `TracePath` cleanup on `OpenJtagSessionAsync` failures; canonicalized USB lock keys by parsed numeric interface index.
4. **Reviewer 4 (`ProgrammerService.cs`, `SpiFlashEngine.cs`, `BridgeBitstreamStore.cs`):**
   - Wrapped `Directory.CreateDirectory` / `File.Move` (`DumpFlashAsync`) and trace file creation (`OpenJtagSessionAsync`) `IOException`/`UnauthorizedAccessException` errors into `CommandResult.Fail(...)`.
   - Moved bridge auth/path/bounds preflight checks ahead of JTAG hardware open across `WriteFlashAsync` (including `DryRun`), `EraseFlashAsync`, and `ProtectFlashAsync`, and added `trustedCatalogOverlayPath` for MCP server-startup overlays.
   - Returned `CommandError.UnknownOutcome` in `SpiFlashEngine.SetProtectionAsync` if `wren2` fails after `CmdGlobalBlockUnlock`.
   - Standardized `BridgeBitstreamStore.ResolveAndParse` SHA-256 verification on `img.PayloadSha256` and added `FileAttributes.ReparsePoint` rejection for `FPGALOADER_SOJ_DIR`.
5. **Reviewer 5 (`McpServerHost.cs`, `ModernCli.cs`, `CommandResult.cs`, `FpgaTuiRenderer.cs`, `FpgaTuiController.cs`, Tests):**
   - Updated `McpServerHost.DispatchAsync` to throw `ModelContextProtocol.McpException` carrying structured JSON error + `outcomeUnknown` + `recovery` fields (verified via `McpServerTool.InvokeAsync` integration tests).
   - Changed `CommandResult<T>.Value` JSON attribute to `JsonIgnoreCondition.WhenWritingDefault` so `CommandResult<Unit>` serializes without throwing.
   - Sanitized missing/null `Connection` and string properties across all 16 commands in `ModernCli.RunJsonBatchAsync`.
   - Added plain-text truncation to terminal width `w` before ANSI styling across all TUI tabs, fixed tab-bar width threshold (`+ 8`), and cleared `LastError` on `[?]` help.
   - Added regression tests covering remaining `BitstreamSimd` primitives, CH347 `0xD1`, multi-chunk Channel `DumpFlashAsync`, malformed JSON envelopes, multi-segment pre-validation, and `[Collection("GlobalLogForge")]` xUnit serialization.

---

## Round 3 Final Sign-Off

All five reviewers independently verified Round 2 changes against disk and signed off:

| Reviewer | Domain | Round 3 Result |
|---|---|---|
| Reviewer 1 (`35985f7f`) | Embedded FPGA & Hardware Protocols | **CLEAR / SIGNED OFF** |
| Reviewer 2 (`d8dc4a2c`) | SIMD & .NET 11 / C# 15 Performance | **CLEAR / SIGNED OFF** |
| Reviewer 3 (`2f0f8768`) | Async, Multitasking & Concurrency | **CLEAR / SIGNED OFF** |
| Reviewer 4 (`2c9023dd`) | RailwayForge, Safety & Security | **CLEAR / SIGNED OFF** |
| Reviewer 5 (`303b5433`) | CLI, TUI, MCP & Testing | **CLEAR / SIGNED OFF** (1 non-blocking empty-filter `PadTruncate` applied in `FpgaTuiRenderer.cs`) |

**Verification Command Results After Final Review Edits:**
- `dotnet build FPGALoader.slnx -c Release --no-restore`: **0 Warning(s), 0 Error(s)**
- `dotnet test FPGALoader.slnx -c Release --no-build`: **47/47 `FpgaLoader.Core.Tests` + 18/18 `FpgaLoader.Host.Tests` = 65/65 Passed**
