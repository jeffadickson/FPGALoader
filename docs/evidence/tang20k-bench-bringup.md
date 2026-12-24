# Tang Primer 20K Dock Bench Bring-Up Evidence (2026-12-21)

Hardware verification performed on a connected **Sipeed Tang Primer 20K Dock** (`GW2A-LV18PG256C8/I7`, `gw2a-18c`) starting from `fda11a4` with `libusb-1.0.dll` loaded via `FPGALOADER_LIBUSB_PATH`.

**Safety scope:** Only read-only USB/JTAG discovery, status reads, a volatile SRAM load of `udp_18k.fs` (verified with `--expected-sha256`), `device reset`, and a read-only `detect --with-flash --gowin-mode-011` probe were executed. **No flash writes or erases were issued.**

## Environment

| Item | Value |
|---|---|
| OS | Windows (PowerShell 5.1) |
| .NET SDK | `.NET 11.0` (`Release` build of `src/FpgaLoader.Cli/bin/Release/net11.0/fpgaloader.dll`) |
| Native `libusb` | `J:\dev\tools\msys64\ucrt64\bin\libusb-1.0.dll` (via `FPGALOADER_LIBUSB_PATH`) |
| USB Adapter | `0x0403:0x6010`, Bus `1`, Device `40`, Interface `A` (WinUSB `JTAG Debugger`) |
| Manufacturer / Product | `SIPEED` / `JTAG Debugger` |
| Serial descriptor | `FactoryAIOT Pro\0\u0011"3DUal` (matched catalog cable `busblaster` during scan) |
| Target FPGA | `gw2a-18c`, expected IDCODE `0x0000081B` (mask `0x0FFFFFFF`) |
| Test SRAM image | `J:\dev\ILAForge\upstream-tangprimer-20k\Ethernet\verilog_UDP\udp_18k\udp_18k.fs` (907,418 bytes) |
| Image SHA-256 | `d64bb0e7189b89ae9d6a2f281f967c0c04df3afe544425454d188f537a3ff391` |

## Code Changes Needed for Bring-Up

1. `src/FpgaLoader.Transports.Usb/LibUsbNative.cs`: Added `FPGALOADER_LIBUSB_PATH` lookup and Windows `libusb-1.0.dll` / `hidapi.dll` resolver candidates.
2. `src/FpgaLoader.Transports.Usb/FtdiMpsseUsbTransport.cs`: Chunked `ExecuteBatchAsync` bulk writes into `4096`-byte slices (`10_000` ms timeout per chunk) so 900+ KB SRAM bitstreams do not exceed a single USB bulk transfer timeout.
3. `src/FpgaLoader.Devices/VendorDevices.cs` (`GowinDevice.LoadSramAsync`): Updated to the bench-proven GW2A-18C SRAM sequence (`CONFIG_ENABLE` -> poll `0x80` -> `SRAM_ERASE` -> `NOOP` -> poll `0x20` -> `ERASE_DONE` -> `NOOP` -> `CONFIG_DISABLE` -> `NOOP` -> poll `~0x80` -> `CONFIG_ENABLE` -> `INIT_ADDR` -> `SRAM_WRITE` -> DR shift -> `XFER_DONE` -> `CONFIG_DISABLE` -> `NOOP` -> poll `DONE` `0x2000`, verify `(status & 0x0F) == 0`).

## Observed Bench Results

| Step | Command | Result |
|---|---|---|
| 1. USB scan | `fpgaloader usb scan --json` | `isSuccess: true`; `0x0403:0x6010`, bus `1`, addr `40`, `SIPEED` `JTAG Debugger` |
| 2. Doctor | `fpgaloader doctor --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true`; `Adapter 'ft2232' healthy; detected 1 TAP(s).`; `idCode: 2075` (`0x0000081B`) |
| 3. Detect #1 | `fpgaloader detect --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true`; 1 TAP `0x0000081B` matched `gw2a-18c` |
| 4. Detect #2 | `fpgaloader detect --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true`; 1 TAP `0x0000081B` matched `gw2a-18c` (repeatable) |
| 5. Initial status | `fpgaloader device status --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true`; `IDCODE=0x0000081B STATUS=0x00006020 DONE=True` |
| 6. Image inspect | `fpgaloader image inspect <udp_18k.fs> --json` | `isSuccess: true`; `GowinFs`, `907418` bytes, `expectedIdCode: 0x0000081B`, SHA-256 `d64bb0e7189b89ae9d6a2f281f967c0c04df3afe544425454d188f537a3ff391` |
| 7. Offline plan | `fpgaloader plan sram.load <udp_18k.fs> --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 6000000 --expected-sha256 <sha> --json` | `isSuccess: true`; profile `gowin/sram.load/ftdi-mpsse`, `6000000 Hz` |
| 8. Live SRAM load | `fpgaloader sram load <udp_18k.fs> --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 6000000 --expected-sha256 <sha> --json` | `isSuccess: true`; `bytesTransferred: 907418`, `statusRegister: 8224` (`0x00002020`), `verified: true`, elapsed **`2534 ms`** |
| 9. Device reset | `fpgaloader device reset --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true` |
| 10. Post-reset status | `fpgaloader device status --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: true`; `IDCODE=0x0000081B STATUS=0x00002020 DONE=True` |
| 11. Read-only flash probe | `fpgaloader detect --with-flash --gowin-mode-011 --board tangprimer20k --bus 1 --dev 40 --ftdi-channel A --freq 1000000 --json` | `isSuccess: false`; `code: "no_spi_flash"`, `context: ["probe SPI flash JEDEC ID"]` (all `0xFF`/`0x00` received) |

## Scope & Open Items

- **Verified on live hardware:** `usb scan`, `doctor`, repeatable `detect`, `device status`, volatile `sram load` (907,418 bytes in 2.53 s @ 6 MHz with `DONE_FINAL=1` and zero error bits), and `device reset`.
- **Not yet qualified on live hardware:** External SPI flash forwarding via `--gowin-mode-011` returned `no_spi_flash` (all `0xFF`/`0x00`). Physical `MODE[2:0]` switch configuration and TN653 Fig. 2-22 response timing remain open bench items.
- Note on `STATUS`: Initial boot status reported `0x00006020` (both `DONE_FINAL` `0x2000` and `SECURITY_FINAL` `0x4000`); after SRAM load of `udp_18k.fs` and reset, status reported `0x00002020` (`DONE_FINAL` `0x2000`, `0x0F` error nibble clear).
