using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;

namespace FpgaLoader.Commands;

internal sealed record ResolvedEndpoint(
        HardwareCatalog Catalog,
        CableDescriptor Cable,
        PartDescriptor? Part,
        BoardDescriptor? Board,
        uint ClockHz,
        string AdapterKey)
{
    // A direct MPSSE SPI engine cannot stand in for a board-specific JTAG tunnel.
    internal bool IsSimulated(AdapterConnectionOptions connection) =>
        connection.Simulate || Cable.DriverKind == "simulated";

    internal CommandError? SpiError(AdapterConnectionOptions connection, bool hasExplicitBridge = false) =>
        connection.UseDfu
            ? CommandError.Validation("dfu_operation_unsupported", "DFU supports only flash.write.")
            : connection.GowinMode011 && !IsSimulated(connection) &&
              Cable.DriverKind == "ftdi-mpsse" && Part is { Id: "gw2a-18c", Family: "gowin", IrWidth: 8, IdCode: 0x81B, IdCodeMask: 0x0FFFFFFF }
                ? null
            : !IsSimulated(connection) && hasExplicitBridge &&
              Part is { Family: "xilinx-7" or "xilinx-usp" } &&
              Cable.DriverKind is "ftdi-mpsse" or "ftdi-legacy" or "ch347" or "dirty-jtag" or "cmsis-dap" or "usb-blaster" or "xvc" or "remote-bitbang"
                ? null
            : !IsSimulated(connection)
                ? CommandError.Validation("spi_bridge_unavailable",
                    "No JTAG-to-SPI provider is enabled for this profile. No adapter was opened.")
                : Part is { Family: not ("gowin" or "xilinx-7" or "xilinx-usp") }
                    ? CommandError.Validation("spi_bridge_unsupported", $"No SPI bridge for {Part.Family}.")
                    : null;
}
