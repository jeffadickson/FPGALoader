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
  (Native/libusb/HID) (libftdi)     (XVC, RBB)         (gpiod, spidev)  (Behavioral + Faults)
```

## 2. Transport Substrate Strategy

- **USB transport** uses source-generated interop for WinUSB, usbfs, IOKit and libusb behind `IUsbEndpointIo`. HID uses its own report contract. Protocol encoders remain independent of native handles.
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

### Windows USB path (FPL-019 and FPL-020)

UsbDeviceEnumerator applies the same host policy to discovery and opening
for CLI, compatibility CLI, TUI and MCP. WindowsUsb uses Configuration
Manager to list present WinUSB service instances, read their registered
DeviceInterfaceGUIDs and obtain enabled paths. Composite functions are
grouped by parent for scans. Opening filters by interface, hub, port and
serial. A Windows location must fit the existing two positive byte fields.
Unsupported layouts can use the libusb backend. Only discovery unavailability
permits automatic fallback. An explicit backend never switches.

WinUsbIo owns an overlapped file and its WinUSB interface. Calls complete
synchronously with pinned buffers. The lock covers pipe timeout changes,
transfers and disposal. Cancellation is checked before dispatch. An in-flight
call waits for completion or the driver timeout. Short IN responses are
allowed. Failed or incomplete OUT transfers return a failure to the protocol
layer without replay. The existing session pool still owns adapter exclusion.

This reuses the system [WinUSB API](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_initialize)
and [Configuration Manager](https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_get_device_id_listw)
instead of adding a wrapper package. Existing libusb remains the portable
implementation. Neither driver installation nor DLL redistribution is needed
for a WinUSB-bound Sipeed interface.

### Portable USB path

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

### USB driver injection (FPL-021 through FPL-023)

Pass an implementation of `IUsbBackend` to `new ProgrammerService(usbBackend: driver)`.
The same instance handles catalog discovery, JTAG acquisition and USB DFU
acquisition. Register the service once per host. An injected driver bypasses
environment selection. HID and libftdi have separate contracts.

Each platform **Adapter** implements Scan and Open. The host chooses one
**Strategy** at construction. The optional **Decorator**
`UsbBackends.WithFallback(driver, alternate)` handles only known discovery
unavailability. Return `UsbBackends.Unavailable` only before claiming a
device. The caller owns the returned IUsbEndpointIo. Implement BackendId
for accurate transport diagnostics. Serialize close with transfers and
support independent devices. Synchronous Unix calls observe cancellation
before entering the OS and rely on transfer timeouts while blocked.

Linux uses [kernel usbfs requests](https://github.com/torvalds/linux/blob/master/include/uapi/linux/usbdevice_fs.h)
on x86, x64, ARM and ARM64. Grant read/write access to the device node
and ensure the chosen interface is free. Location is busnum/devnum.
macOS uses [IOKit USB interfaces](https://github.com/apple-oss-distributions/IOUSBFamily/blob/main/IOUSBFamily/Headers/IOUSBLib.h)
and CoreFoundation. Bus is the high byte of locationID and address is
USB Address. Re-scan after changing backends or reconnecting a probe.
The native drivers use system APIs through .NET interop to avoid shipping
another USB library. A managed libusb wrapper would still require libusb,
already available here as the compatibility path. See [verification and
limitations](evidence/native-usb.md).

### Gowin SRAM (FPL-024)

GowinFsParser preserves the optional 32-bit marker separately from the
payload. SramProgrammingHandler passes it through the same typed command used
by CLI, JSON and MCP. GowinDevice prepares the entire scan before erase.
Following [Gowin TN653-1.06E](https://www.gowinsemi.com/upload/database_doc/44/document/5bfcdb0e45317.pdf)
sections 2.2.5–6 and 2.2.13–16, IR updates include idle clocks. A status
capture drains pending output after erase and NOOP. The additional 20 ms
settling interval is a host margin, with a second device check after
configuration disable and NOOP. A stale configured device cannot authorize
streaming. A single DR scan sends the image with one final TMS exit.

MPSSE byte commands carry up to 512 bytes. This bench-derived limit is
independent of the 16 KiB USB write limit. A USB write can split a command.
Neither boundary introduces a TAP transition. The adapter can acknowledge
all bytes despite a shift error, so the driver checks device status and,
when supplied, the image marker. See [physical results](evidence/primer-sram.md).

### JTAG clock selection (FPL-015 and FPL-025)

The FTDI cable profile covers both clock-programmable bridges and Sipeed
debuggers which share the same VID/PID. The USB backend attaches
`AdapterManagedJtagClock` to the acquired endpoint. On 0403:6010, either
the SIPEED / JTAG Debugger descriptor pair or the FactoryAIOT Pro serial
selects this policy. Custom USB backends should expose the same capability.
The default interface value preserves standard FTDI behavior.

ProgrammingPlanCompiler cannot inspect hardware during offline planning.
For physical ftdi-mpsse, EffectiveClockHz is nullable and RequestedClockHz
preserves the caller's ceiling. AdapterSessionFactory configures MPSSE once.
When a Sipeed debugger owns TCK and the user omits FrequencyHz, initialization
sets up the pins without issuing a divisor. Explicit requests fail before
pin setup. Runtime rate changes including SVF FREQUENCY fail at the transport.
An earlier SVF statement may already have executed. No host delay is used
to simulate a lower peak frequency. See [bench evidence](evidence/primer-clock.md).
