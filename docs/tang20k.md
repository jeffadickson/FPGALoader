# Tang 20K bench handoff

## Sipeed 20K Base detection

On 2026-12-17 the SIPEED JTAG Debugger enumerated as 0403:6010 with
serial `FactoryAIOT Pro`. Channel A used WinUSB. Channel B was the serial
interface and was left alone. The serial may be shared by another probe.
The scan and open paths both stop at the first NUL. Preserve the spaces
and case when selecting an adapter.

After the owner releases the board for detection, run these commands from
the checkout root with a Release build. Check the scan before running detect.
If multiple devices share the serial, add `--bus` and `--dev` with their
current values. WinUSB reported hub 4, port 3 on this bench. Libusb
reported bus 1, address 28. Never reuse locations across backends or
after reconnecting.

```powershell
$d = 'src/FpgaLoader.Cli/bin/Release/net11.0'
if (!(Test-Path -LiteralPath $d -PathType Container)) { throw 'Build Release first' }
$cli = Join-Path $d 'fpgaloader.dll'
dotnet $cli usb scan --json
dotnet $cli detect --cable ft2232 --ftdi-channel A --ftdi-serial 'FactoryAIOT Pro' --json
```

All three detections returned one TAP at index 0, IDCODE 0x0000081B,
no BYPASS, and catalog match gw2a-18c. This checks JTAG identification
only. No flash probe, memory programming, erase or design verification
was performed. See the [original libusb evidence](evidence/usb-discovery.md)
and [native Windows comparison](evidence/winusb.md).

For a fresh-process check of loaded modules after exclusive release,
run the following from the solution root. The tool requires the named
SIPEED probe and invokes only usb.scan and chain.detect through a read-only host.

```powershell
if (!(Test-Path -LiteralPath tools -PathType Container)) { throw 'Missing tools' }
dotnet run --file tools/Tang20kDetection.cs -c Release -- --detect 'FactoryAIOT Pro'
```

## While the board is busy

Leave the board with its current owner. Do not enumerate USB, start a programmer,
run doctor, detect or reset, or change drivers or switches. The following commands
from the checkout root require only a Release build. The two plans never open
a session and the last command uses the model.

```powershell
$d = 'src/FpgaLoader.Cli/bin/Release/net11.0'
if (!(Test-Path -LiteralPath $d -PathType Container)) { throw 'Build Release first' }
$cli = Join-Path $d 'fpgaloader.dll'
dotnet $cli plan sram.load --board tangnano20k --json
dotnet $cli plan sram.load --board tangprimer20k --json
dotnet $cli detect --simulate --board tangprimer20k --json
```

The catalog currently maps both to gw2a-18c and ft2232. That mapping does
not establish the fitted FPGA, USB probe, interface, or board-level pinout.
A matching family ID alone cannot distinguish Nano and Primer.
Check the silkscreen, carrier, schematic, exact FPGA marking, probe model,
serial and JTAG channel before using either profile. Do not assume that
an onboard debugger speaks FTDI MPSSE. Stop if its protocol is unsupported.

## Only after exclusive release

1. Confirm the other session has stopped and the owner permits JTAG activity.
   Save the current design, configuration sources and recovery instructions.
   JTAG discovery can change TAP state. Require a known-good, board-specific
   bitstream and constraints before any SRAM test.
2. Record the commit, backend and library version, probe identity, driver, channel,
   board revision, supply configuration and starting clock. Start with
   `detect` on the verified adapter, using `--board`, `--ftdi-serial`,
   `--ftdi-channel` and `--json`. Omit flash probing. The FactoryAIOT Pro
   debugger ignores tested clock requests. Omit `--freq` only when the target
   tolerates adapter timing. Use a programmable probe for a strict ceiling.
   See [clock measurements](evidence/primer-clock.md).
   Confirm one stable TAP across repeats and compare against the actual
   datasheet. This catalog expects ID 0x0000081B masked by 0x0FFFFFFF.
   Stop on ambiguity, unexpected TAP count, unstable reads or driver errors.
3. Inspect the approved image offline. Record its payload SHA-256, then
   use `plan sram.load` with the image, target and `--expected-sha256`.
   Only with permission to replace the running logic, perform SRAM loading.
   Record pre/post status and independently observe expected design behavior.
   Restore the original configuration when finished.
4. Treat flash as a separate experiment. Verify MODE[2:0] = 011 independently
   before even considering `--gowin-mode-011`. The flag confirms a fact, it
   does not sense or set pins. Do not infer this mode from the board name.
   With authorization for instruction changes, first check `detect --with-flash`.
   Compare JEDEC and SFDP against the fitted component and independently
   validate TDO alignment, clock timing, chip select and idle behavior.
   Obtain two matching full dumps and an independent backup before requesting
   any persistent changes. Never experiment on the only boot image.
5. An unknown outcome requires inspecting the affected range and reconciling
   the result. Do not replay automatically. Record failures and recovery,
   including the affected board, operation, transport, revision and hashes.
   No bench qualification is claimed by this procedure.

## Protocol scope

The experimental provider follows [Gowin TN653-1.06E, page 27, figures
2-21 and 2-22](https://www.gowinsemi.com/upload/database_doc/44/document/5bfcdb0e45317.pdf#page=33).
It borrows the existing JTAG session and uses the existing TAP builder and
bit-reversal library. A direct SPI controller does not provide this scan
sequence. The diagram shows transmission. Response timing, actual wiring,
and reset behavior remain bench questions. Multi-TAP forwarding, other mode
settings, Xilinx physical SPI tunnels and arbitrary external bridge protocols
are outside this implementation. No Xilinx bridge protocol or compatible
bridge image was supplied. A bitstream name alone does not specify framing.

## StateForge SRAM check (FPL-024, 2026-12-18)

The confirmed board in this run was a Tang Primer 20K Dock with PG256
pinout. The StateForge Nano QFN88 demo shares its IDCODE and is incompatible.
Use the verified Primer file and [recorded hashes](evidence/primer-sram.md).
Keep the serial port open with the StateForge BoardTest listener before the
load. Its deadline is 30 seconds. A running design that already produces
serial output can invalidate a strict transcript. Stop on a listener failure.

For a transport-only check with exclusive access and a confirmed **single**
Gowin TAP, the opt-in tool below shifts BYPASS and resets the TAP to idle.
Do not run it on a mixed chain. It samples the last shifted bit only.

~~~powershell
if (!(Test-Path -LiteralPath tools -PathType Container)) { throw }
dotnet run --file tools/PrimerBypass.cs -c Release -- --bypass 'FactoryAIOT Pro'
~~~

On an unknown outcome, preserve the trace, check JTAG status and UART,
and reconcile the running design before considering another load. A clear
DONE can mean SRAM is blank. No automatic retries or boot-image reload.
This test leaves the demo running in volatile SRAM only.
