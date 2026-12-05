# Mutation Testing & Sustained Fuzzing Evidence Report

**Campaign Start:** `2026-12-05T08:44:56.1152911-08:00`  
**Campaign End:** `2026-12-05T09:14:13.0541153-08:00`  
**Total Wall-Clock Duration:** ~29 minutes 17 seconds (`1,757` seconds, exceeding the 15-minute minimum campaign target)  
**Tools Executed:**
- **Stryker.NET `5.2.0`** (`Stryker.CLI.dll` invoked with `--roll-forward Major --msbuild-path "C:\Program Files\dotnet\sdk\11.0.100\MSBuild.dll"` against `FpgaLoader.Core.Tests`)
- **CsCheck `5.0.1`** & **Hedgehog `2.0.4`** (`tests/FpgaLoader.PropertyTests`)

---

## 1. Stryker.NET 5.2.0 Mutation Testing Results

> **Scope & Limitations:** All Stryker runs below executed against `FpgaLoader.Core.Tests` (`47` tests baseline; `53` tests after adding `MutationKillingTests.cs`). Symbols primarily exercised by `FpgaLoader.Host.Tests` (`AdapterSessionPool`, `AuthorizationPolicy`, `CommandRegistry`) or compiled under C# 15 `extension(...)` members (`CommandResult.cs`, explicitly excluded via `-m "!**/CommandResult.cs"` for Stryker `5.2.0` Roslyn compatibility) reflect `NoCoverage`/`Excluded` in the `Core.Tests` scope below.

### Project Summary (Before vs. After Mutant-Killing Pass)

| Project | Run | Created | Killed | Timeout | Survived | No Coverage | Ignored / Excluded | Compile Error | Score | Elapsed |
|---|---|---|---|---|---|---|---|---|---|---|
| `FpgaLoader.Memory` | Baseline (`47` tests) | 802 | 182 | 5 | 278* | 256 | 74 Ignored | 7 | **25.94%** | 00:02:53.8 |
| `FpgaLoader.Memory` | Post-Fix (`53` tests) | 802 | 243 | 5 | 289* | 190 | 74 Ignored | 7 | **34.40%** | 00:03:15.1 |
| `FpgaLoader.Jtag` | Baseline (`47` tests) | 814 | 224 | 3 | 258 | 241 | 71 Ignored | 17 | **31.27%** | 00:02:52.7 |
| `FpgaLoader.Jtag` | Post-Fix (`53` tests) | 814 | 250 | 3 | 297* | 193 | 71 Ignored | 17 | **34.85%** | 00:03:35.1 |
| `FpgaLoader.Formats` | Baseline (`47` tests) | 1,509 | 497 | 3 | 448* | 457 | 157 Ignored | 101 | **39.97%** | 00:03:57.0 |
| `FpgaLoader.Abstractions` | Post-Fix (`53` tests) | 521 | 94 | 7 | 208* | 155 | 59 Ignored + 53 Filter | 35 | **27.01%** | 00:02:27.9 |

*\*Note: Stryker CLI's per-table "survived" column sums covered `Survived + NoCoverage + Excluded` (`615` in Memory baseline, `554` in Memory post-fix, `561` in Jtag post-fix, `1,009` in Formats baseline, `420` in Abstractions).*

### Per-File Highlights & Mutant-Killing Additions (`tests/FpgaLoader.Core.Tests/MutationKillingTests.cs`)
- **`BridgeBitstreamStore.cs` (`0.00% -> 56.60%`):** Added tests for missing bridge config/file, `FPGALOADER_SOJ_DIR` `..` traversal rejection, SHA-256 pinning match/mismatch, and end-to-end resolution (`30` mutants killed).
- **`BpiFlashEngine.cs` (`52.38% -> 65.08%`):** Added tests for CFI `< 0x30` truncation, individual `'Q'`/`'R'`/`'Y'` corruption, command-set LSB/MSB shift (`0x0201`), and size-exponent boundary limits (`9`, `10`, `32`, `33`).
- **`SfdpParser.cs` (`17.97% -> 26.56%`):** Added multi-parameter header discovery test (non-BFPT header before BFPT) and truncated header/magic checks.
- **`SpiFlashEngine.cs` (`27.46% -> 29.98%`):** Added floating-bus `0xFF/0xFF/0xFF` and `0x00/0x00/0x00` JEDEC rejections and negative/end-of-flash bounds tests.
- **`TapFsm.cs` (`92.00%`):** `20` killed, `3` timeout, `0` no-coverage across all `16 x 16` shortest-path state transitions.
- **`JtagChainController.cs` (`47.91%`):** Added 3-TAP non-uniform IR chain test (`IR = 8, 6, 8`, `selectedIndex = 2`) specifically killing `.Sum() -> .Max()` mutants on `devices.Take(selectedIndex)`, non-byte-aligned `PackData`/`UnpackData` (13 bits), invalid index assertions, and `ParseMiscDevice` `irLen` bounds (`< 2` and `> 64`).
- **`SvfExecutor.cs` (`16.19%`) & `TracingJtagTransport.cs` (`13.95%`):** Added `STATE RESET`/`TRST`/`RUNTEST`/`TDO` mismatch and JSONL `op:batch`/`tdiSha256`/`tdoSha256` trace verification.
- **`Formats` (`AlteraPofParser.cs`, `ParsedImage.cs`, `ImageFormatRegistry.cs`):** Added tests for multi-segment `ParsedImage.ToContiguousBytes()`/`ComputeSha256()`, `empty_image`, `invalid_limit`, `image_not_found`, `corrupt_gzip`, `decompressed_image_too_large` gzip bomb enforcement, `invalid_pof_header`, `truncated_pof_packet`, and `missing_pof_data`.

---

## 2. Sustained CsCheck & Hedgehog Property / Fuzz Campaign

### Suites Implemented (`tests/FpgaLoader.PropertyTests`)
- **CsCheck (`SimdAndProtocolPropertyTests.cs`, 8 multi-threaded properties):**
  1. `BitstreamSimd_ReverseBits_IsInvolutionAndMatchesScalar` (0..4099 byte spans across scalar, `Vector128`, and `Vector256` paths)
  2. `BitstreamSimd_MaskCompareAndAsciiPack_RoundTrip` (`IndexOfFirstMismatch`, `VerifyMaskedBytes`, `TryPackAsciiBits`)
  3. `TapFsm_ShortestPathTransitions_AlwaysReachTargetState`
  4. `JtagChainSelection_PackUnpackData_RoundTripsAcrossTapPositions` (1..5 TAPs, arbitrary bit alignments)
  5. `FormatParsers_NeverThrowOnArbitraryCorruptOrCompressedInputs` (`.bit`, `.fs`, `.mcs`, `.pof`, `.svf`, `.bin`, `.rbf` + `.gz`)
  6. `SvfParserAndBsdlParser_NeverThrowOnFuzzText`
  7. `GitBitstreamSource_BlocksDangerousSpecsAndAcceptsSanitizedRefs` (flag injection, `..`, rooted paths)
  8. `SpiFlashEngine_PlanWrite_MaintainsSectorAlignmentAndBoundsInvariants`
- **Hedgehog (`HedgehogFormatAndMemoryTests.cs`, 3 shrinking properties):**
  1. `IntelHexParser_ValidRecords_RoundTripAndRejectCorruptChecksums`
  2. `XilinxAndLatticeBitParsers_ExtractPayloadRoundTrip`
  3. `SpiFlash_UnalignedWritesPreserveAdjacentBytesInSector`

### Findings During Sustained Fuzzing & Resolution
1. **Mask Span Precondition Boundary (`BitstreamSimd_MaskCompareAndAsciiPack_RoundTrip`):** CsCheck shrinking (`seed 6SWAQ0IOTeJ3`) surfaced mismatched lengths when `maskRaw` was shorter than `Math.Min(a.Length, b.Length)`. Fixed the property test generator to pad non-empty masks up to `len` while keeping `Empty` masks and separate guard tests intact.
2. **Zero-Length Flash Plan Boundary (`SpiFlashEngine_PlanWrite_MaintainsSectorAlignmentAndBoundsInvariants`):** After **884,311,751** samples during the 90-second sustained fuzz pass (`seed 6OWgIK4ukCV9`), CsCheck generated `(offset: 681, length: 0, bulk: False)` and confirmed `SpiFlashEngine.PlanWrite` enforces `payloadBytes > 0`. Aligned the property oracle (`length <= 0` -> failure, otherwise `PageProgramCount > 0`), after which a final 30-second verification run passed **11/11** properties cleanly (`25.58s`).

---

## 3. Final Post-Edit Solution Verification

- `dotnet build FPGALoader.slnx -c Release --no-restore`: **0 Warning(s), 0 Error(s)**
- `dotnet test FPGALoader.slnx -c Release --no-build` (fast default mode):
  - `FpgaLoader.Core.Tests`: **53/53 Passed**
  - `FpgaLoader.Host.Tests`: **18/18 Passed**
  - `FpgaLoader.PropertyTests`: **11/11 Passed**
  - **Total:** **82/82 Passed**
