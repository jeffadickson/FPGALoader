# 5-Specialist Code Review Iterations & Resolution Evidence

**Repository:** `j:\dev\FPGALoader` (`.NET 11` / `C# 15`, `TreatWarningsAsErrors = true`)  
**Review Panel:** Five independent specialist subagents reviewing the codebase across **8 complete rounds** (Rounds 1–3 initial pass + **Rounds 4–8 extended hardening & final sign-off**):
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

**Verification Command Results After Round 3 Review Edits:**
- `dotnet build FPGALoader.slnx -c Release --no-restore`: **0 Warning(s), 0 Error(s)**
- `dotnet test FPGALoader.slnx -c Release --no-build`: **47/47 `FpgaLoader.Core.Tests` + 18/18 `FpgaLoader.Host.Tests` = 65/65 Passed**

---

## Round 4 Summary & Implemented Fixes (Extended Audit Pass 1)

- **Contracts, JSON & Catalog (`CommandResult.cs`, `CommandRegistry.cs`, `HardwareCatalog.cs`):** Added `CommandResultJsonConverterFactory` preserving `0`/`false` value-type payloads and omitting `Unit` on success, guarded `typeof(T) != typeof(CommandError)`, required `RecoveryReport` for `OutcomeUnknown`, added null/whitespace/cancellation guards on `CommandRegistry`, cached sorted catalog arrays and USB VID:PID `FrozenDictionary`, made `MatchPartByIdCode` deterministic by mask popcount + ordinal tie-breaker, prepended overlay `FlashQuirks`, and tightened DTO/enum/duplicate/overflow validation.
- **Native USB / libftdi / Network Transports (`LibUsbNative.cs`, `CableDrivers.cs`, `LibFtdiMpsseTransport.cs`, `NetworkTransports.cs`):** Added `NativeLibResolver` (`SetDllImportResolver` for Linux/macOS SONAMEs), NativeAOT UTF-16/UTF-32 `HidApiNative.Open` (`CallConvCdecl`), full-write loop & pooled reads, finalizers + atomic dispose guards; corrected CH347 opcodes (`0xD1`–`0xD4`) & `ReadExactUsbAsync`, DirtyJTAG `SigTdo`/`SigTms`/`CmdClk | 0x80`/64B reads, and `UsbDfuTransport` DFU 1.1 state polling; consolidated `LibFtdiMpsseTransport` exports with `stackalloc byte[4]` and purge/latency/bitmode checks; added fragmented XVC banner read loop and `RemoteBitbangTransport` host/port/timeout validation.
- **Devices & CLI/MCP Parity (`VendorDevices.cs`, `ProgrammerService.cs`, `ModernCli.cs`, `CompatArgTranslator.cs`, `McpServerHost.cs`, `Program.cs`):** Validated `attachedSpiProvider` before SRAM load in `XilinxDevice.OpenSpiBridgeAsync`, added `VerifyChainAsync` + IDCODE check on `GowinDevice`, returned `UnknownOutcome` on `ResetAsync` failures, routed `xilinx-6` to `GenericFpgaDevice`, wired `0x` hex parsing, mutually exclusive Compat flag rejections, `--file-type` precedence over `.svf`, `-v` -> LogForge Debug, `Ctrl+C` -> exit `130`, `CatalogListRequest.Kind` / `SkipReset` / `InvertReadEdge` / `Pins` / `TargetFlash` validation, and USB DFU `WriteFlashAsync` wiring.
- **Verification (`Round4RegressionTests.cs`, `Round4HostRegressionTests.cs`):** `dotnet build` **0 Warning(s), 0 Error(s)**; **91/91 Passed** (`59` Core + `21` Host + `11` Property).

---

## Round 5 Summary & Implemented Fixes (Extended Audit Pass 2)

- **Flash, Memory & Pool Safety (`SpiFlashEngine.cs`, `SimulatedTransports.cs`, `SfdpParser.cs`, `BpiFlashEngine.cs`, `BridgeBitstreamStore.cs`, `AdapterSessionPool.cs`, `AuthorizationPolicy.cs`):** Added time-budgeted backoff in `WaitReadyAsync` + `UnknownOutcome` on cancellation, 4-byte erase opcodes (`0x20->0x21`, `0x52->0x5C`, `0xD8->0xDC`), SST26 `ULBPR` skipping 1-byte `WRSR`; fixed `SfdpParser` (`dw2 >= 7`), `BpiFlashEngine` (`regionCount > 0`), `BridgeBitstreamStore` ancestor reparse-point & `FixedTimeEquals` checks, `AdapterSessionPool` per-entry lock against `Dispose`, and constant-time OTP token comparison.
- **Formats & JTAG/SVF Fidelity (`ParsedImage.cs`, `IntelHexParser.cs`, `GowinFsParser.cs`, `AlteraPofParser.cs`, `XilinxBitParser.cs`, `BsdlParser.cs`, `GitBitstreamSource.cs`, `ImageFormatRegistry.cs`, `JtagBatchBuilder.cs`, `SvfParser.cs`, `SvfExecutor.cs`, `JtagChainController.cs`):** Added overflow-safe `TryToContiguousBytes()` with `0xFF` gap fill, span-based `IntelHexParser` & `GowinFsParser`, stripped `GIT_*` env vars & checked `.git` pointers / `ls-tree` `120000` symlinks in `GitBitstreamSource`, fixed `JtagBatchBuilder` shift transition order, implemented SVF `MinTimeSeconds` + sticky IR/DR `MASK` + header/trailer TDO+MASK checks, and dynamic `probeBits` / stuck-low TDO detection in `JtagChainController`.
- **TUI Threading & Property Tests (`FpgaTui*`, `Round5RegressionTests.cs`, `Round5HostRegressionTests.cs`, `HedgehogFormatAndMemoryTests.cs`, `SimdAndProtocolPropertyTests.cs`, `MutationKillingTests.cs`):** Synchronized TUI log properties under `logLock` + `disposed` guard, added `Alt` hotkey guard + `PageUp`/`PageDown`/`Home`/`End`, surfaced missing/invalid overlay errors, and strengthened property/mutation assertions.
- **Verification:** `dotnet build` **0 Warning(s), 0 Error(s)**; **100/100 Passed** (`63` Core + `23` Host + `14` Property).

---

## Round 6 Summary & Implemented Fixes (Deep Hardening Pass 3)

- **SIMD & Zero-Copy Hot Paths (`BitstreamSimd.cs`, `ParsedImage.cs`, `FtdiMpsseUsbTransport.cs`, `VendorDevices.cs`, `SpiFlashEngine.cs`, `TracingJtagTransport.cs`):** Vectorized `TryPackAsciiBits(ReadOnlySpan<byte>, ...)` via `Vector256`/`Vector128` + `ExtractMostSignificantBits()` + `BitReverseTable`; replaced full-buffer `0xFF` fill with gap-only fill; used `CollectionsMarshal.AsSpan` in `FtdiMpsseUsbTransport`/`SpiTransport`; eliminated redundant `.ToArray()` copies in `GowinDevice`/`XilinxDevice.LoadSramAsync`; switched `StreamReadToChannelAsync` & `DumpFlashAsync` to pooled `(byte[] Buffer, int Length)` tuples with `finally` return/drain; replaced anonymous JSONL trace objects with typed `private sealed record` DTOs.
- **Transports, SVF & SPI Recovery (`CableDrivers.cs`, `SvfExecutor.cs`, `SpiFlashEngine.cs`, `ProgrammerService.cs`):** Enforced CH347 `MaxShiftBytesPerPacket = 507` + short-read failure; failed `CmsisDap` on short TDO packets; enforced DFU 65535-block cap, `bwPollTimeout`, `DfuAltSetting ?? boardDefault`, `--dfu` rejection on non-write commands and incompatible flags; routed `SvfExecutor` TDO mismatch & mid-script cancel through `FailSvfAtOp` (`OutcomeUnknown`); tracked `protectionMutated` + `sectorDispatched` on `SpiFlashEngine.EraseAsync`; enabled `DefaultBridgeName` resolution via `FPGALOADER_SOJ_DIR`/`OPENFPGALOADER_SOJ_DIR` in `OpenSpiFromSessionAsync`.
- **Confinement, CLI/MCP/TUI Parity & Signal Cleanup (`GitBitstreamSource.cs`, `ProgrammerService.cs`, `Models.cs`, `Program.cs` x2, `ModernCli.cs`, `CompatArgTranslator.cs`, `McpServerHost.cs`, `FpgaTui*`):** Fixed `IsSameOrSubPath` drive-root handling, confined `.git/commondir` & `objects/info/alternates`, fixed dangling-symlink detection via `File.GetAttributes`, verified trusted overlays, rejected unknown `plan.compile` operations, added `git:` & `--expected-sha256` to `svf.run` & `plan.compile`, rejected non-object JSON roots in `RunJsonBatchAsync`, unsubscribed `Console.CancelKeyPress`, added `TuiRenderSnapshot` atomic state locking + `IsBusy` + bounded shutdown task drain, and added `Round6RegressionTests` + `Round6HostRegressionTests`.
- **Verification:** `dotnet build` **0 Warning(s), 0 Error(s)**; **111/111 Passed** (`70` Core + `27` Host + `14` Property).

---

## Round 7 Summary & Implemented Fixes (Boundary, Stress & Hardening Pass 4)

- **Protocols & Transports (`JtagChainController.cs`, `FtdiMpsseUsbTransport.cs`, `LibUsbNative.cs`, `LibFtdiMpsseTransport.cs`, `NetworkTransports.cs`):** Fixed `VerifyChainAsync` for pure-BYPASS neighbor TAPs (`IdCode == 0` matching `null or 0u`); validated `rxLen >= 0` & chunked `> 64 KiB` SPI transfers in `FtdiMpsseSpiTransport`; added `GC.KeepAlive(this)` across native `LibUsbEndpointIo` / `LibFtdiMpsseTransport` P/Invokes and migrated `LibFtdiMpsseTransport` exports to NativeAOT-clean `delegate* unmanaged[Cdecl]` + `stackalloc`/`ArrayPool` UTF-8 serial encoding; poisoned `XvcClientTransport` / `RemoteBitbangTransport` sockets on mid-operation timeout, EOF, or cancellation.
- **Parsers, Confinement & Recovery (`ImageFormatRegistry.cs`, `GowinFsParser.cs`, `SvfParser.cs`, `GitBitstreamSource.cs`, `BridgeBitstreamStore.cs`, `HardwareCatalog.cs`, `SpiFlashEngine.cs`, `CommandResult.cs`, `ProgrammerService.cs`):** Added synchronous zero-copy `ParseOwnedBuffer`; pre-sized `GowinFsParser`; rejected `FREQUENCY NaN HZ;`, duplicate SVF scan keywords, and removed `Regex` / unused `SMASK` allocations in `SvfParser`; checked reparse/device flags on `.git/objects`/`info`/`commondir`/`alternates` and avoided `fs.Length` in `TryReadBoundedSmallText`; hardened `BridgeBitstreamStore.HasReparsePointInPath` for dangling symlinks & local explicit bridges; bounded `FlashQuirk` sizes & `PlanWrite` arithmetic overflows; enforced `JsonTokenType.True/False` on `CommandResult.IsSuccess`; unified DFU pool key (`"dfu"`), allowed `"device.inspect"` in `plan.compile`, rejected non-zero DFU `BaseAddress`, and wrapped multi-segment `i > 0` cancellation as `OutcomeUnknown`.
- **CLI, Compat, MCP & TUI (`ModernCli.cs`, `CompatArgTranslator.cs`, `McpServerHost.cs`, `FpgaTui*`):** Traversed all ancestors outside CWD in `HasReparsePointInLogPath`, forwarded USB/`libftdi` options to `tuiCmd`, exited `2` on redirected TUI stdin; fixed Compat `--with-flash` on `--detect` and rejected extra positional args / conflicting `--dump-flash` flags; exposed `indexChain` on MCP `doctor_adapter`/`plan_operation` + `UseDfu` forwarding; synchronized remaining TUI log/catalog state into `TuiRenderSnapshot`, awaited `pendingKeyTask` before state disposal, bounded `LogScrollOffset` & `End`, ignored `Alt+` in text entry, cleared stale `LastError`, and tail-scrolled narrow `20x12` input prompts.

---

## Round 8 Final Sign-Off

All five specialists reviewed all Round 7 edits directly against disk and issued unanimous **SIGNED OFF** verdicts (plus a final `checked(...)` sector-count arithmetic guard in `SpiFlashEngine.PlanWrite`):

| Reviewer | Domain | Round 8 Result |
|---|---|---|
| Reviewer 1 (`35985f7f`) | Embedded FPGA & Hardware Protocols | **SIGNED OFF** |
| Reviewer 2 (`d8dc4a2c`) | SIMD, P/Invoke & .NET 11 Performance | **SIGNED OFF** |
| Reviewer 3 (`2f0f8768`) | Async, Multitasking & Concurrency | **SIGNED OFF** |
| Reviewer 4 (`2c9023dd`) | RailwayForge, Safety & Security | **SIGNED OFF** |
| Reviewer 5 (`303b5433`) | CLI, TUI, MCP & Testing | **SIGNED OFF** |

**Final Verification Command Results (Post-Round 8 Edits):**
- `dotnet build FPGALoader.slnx -c Release --no-restore`: **0 Warning(s), 0 Error(s)**
- `dotnet test FPGALoader.slnx -c Release --no-build`: **76/76 `FpgaLoader.Core.Tests` + 31/31 `FpgaLoader.Host.Tests` + 14/14 `FpgaLoader.PropertyTests` = 121/121 Passed**
