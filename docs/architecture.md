# FPGALoader Clean-Room Architecture

## 1. Layered Design

`FPGALoader` decomposes universal FPGA programming into pure managed domain libraries, pluggable transport substrates, a shared typed command service, and thin CLI/MCP hosts:

```text
  fpgaloader (Modern CLI + JSON + MCP)      openfpgaloader-cs (Compat Flag CLI)
                   \                                       /
                    +---> CommandRegistry & ProgrammerService <--- Two-Phase Planner + Auth + AdapterSessionPool
                                         |
          +------------------------------+------------------------------+
          |                              |                              |
   FpgaLoader.Catalog            FpgaLoader.Formats             FpgaLoader.Devices
  (FrozenDictionary + JSON)     (Span/Stream + GZip)         (Capability Traits + Bridges)
                                         |
                        +----------------+----------------+
                        |                                 |
                 FpgaLoader.Jtag                  FpgaLoader.Memory
            (16-State FSM, Batch, SVF)      (JEDEC/SFDP SPI, CFI BPI, OTP)
                        |                                 |
                        +----------------+----------------+
                                         |
         +---------------+---------------+---------------+---------------+
         |               |               |               |               |
   Transports.Usb   FtdiLegacy    Transports.Network   Transports.Linux  Transports.Simulated
  (libusb+hidapi)   (libftdi)       (XVC, RBB)         (gpiod, spidev)  (Behavioral + Faults)
```

## 2. Transport Substrate Strategy

- **Primary USB Substrate (`FpgaLoader.Transports.Usb`)**: Uses `[LibraryImport]` P/Invoke over `libusb-1.0` and `hidapi` behind an injectable `IUsbEndpointIo` seam so all USB packet encoders (FTDI MPSSE/SPI, CH347, CMSIS-DAP, DirtyJTAG, USB DFU 1.1) are 100% unit-testable without physical hardware.
- **Optional Legacy Backend (`FpgaLoader.Transports.FtdiLegacy`)**: Wraps `libftdi` behind the same `IBatchedJtagTransport` contract for A/B differential trace parity on existing FTDI setups.
- **Network Transports (`FpgaLoader.Transports.Network`)**: Pure managed async TCP `XvcClientTransport`, `XvcServerHost`, and `RemoteBitbangTransport`.
- **Simulation Transport (`FpgaLoader.Transports.Simulated`)**: Stateful multi-TAP IEEE 1149.1 behavioral model and JESD216 SFDP SPI flash model with fault injection for `OutcomeUnknown` testing.

## 3. Qualification & Milestone Roadmap

| Milestone | Scope | Gate |
| --- | --- | --- |
| **M0** | Solution skeleton, `Abstractions`, `Catalog`, `Formats`, `Jtag`, `Memory`, `Devices`, `Commands`, `Transports.Simulated`, `Cli`, `Cli.Compat`, `McpServerHost` | Zero-warning build, parser/FSM/SFDP/XVC/USB-framing tests, CLI + Compat + MCP parity tests |
| **M1** | Live `libusb-1.0` FTDI MPSSE + `libftdi` differential parity on Gowin GW2A-18C & Xilinx Series 7 / Kria multi-TAP | Version-1 JSONL trace parity + bench SRAM verification |
| **M2** | Bench SPI/BPI flash qualification via SFDP + `spiOverJtag` bridges + `OutcomeUnknown` fault recovery | Read-only JEDEC/dump then erase/write/verify on physical flash |
| **M3** | Live `libusb-1.0` / `hidapi` drivers for CH347, CMSIS-DAP, DirtyJTAG, USB-Blaster I–III, XPCU, J-Link, GWU2X, CH552, ESP-USB-JTAG, DFU, `libgpiod`, `spidev` | Per-cable framing + bench smoke logs |
| **M4** | Full family promotion across Lattice, Altera/Intel, Efinix, Anlogic, Cologne Chip, QuickLogic, and SVF/XSVF hardware parity | Per-family `docs/evidence/` qualification records |

## Offline preflight and ownership

The USB backend uses the .NET [native library resolver](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/native-library-loading)
and existing [libusb string descriptor API](https://libusb.sourceforge.io/api-1.0/group__libusb__desc.html).
UsbDiscovery isolates descriptor decoding, catalog matching and the Windows
OSS CAD Suite fallback from native calls. Only the returned ASCII prefix
before NUL is used. Nonprintable prefixes and invalid lengths yield null.
Serial comparison is ordinal. When several locations match, the backend
keeps unreadable serials as possible matches and refuses an ambiguous claim.
Bus and device address filters run before serial matching. No catalog row
order is used to resolve a shared VID/PID.

ProgrammerService wires CommandRegistryBuilder to EndpointResolver,
ProgrammingPlanCompiler, AdapterSessionFactory, DeviceDiscoveryHandler,
SramProgrammingHandler and FlashProgrammingHandler. ProgrammerFiles owns
workspace-relative input resolution. The compiler has no session factory.
Image-free profiles answer capability queries. Image-bearing previews also
validate the supplied data. Discovery, target identity, geometry, protection,
electrical timing and readback still require execution.

The session owns JTAG disposal. A GW2A SPI view borrows it for exactly one
exclusive operation. A simulated flash remains a separate model. The
qualification key combines family, operation and backend. Catalog entries
cannot promote a plan to BenchQualified. Unsupported combinations fail with
a validation code. See [Tang 20K](tang20k.md) for protocol assumptions.

Regenerate the [board table](support-matrix.md) from the solution root with
`dotnet run --file tools/SupportMatrix.cs -c Release`. Check the exit code
and compare stdout before replacing the table. The tool uses a read-only
host and plan.compile exclusively. No adapter discovery is performed.
