using System.Text.Json;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Devices;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class Round4RegressionTests
{
    private sealed class ScriptedUsbIo : IUsbEndpointIo
    {
        public List<byte[]> BulkWrites { get; } = [];
        public Queue<byte[]> BulkReads { get; } = new();
        public List<(byte Request, ushort Value, ushort Index, int Len)> ControlCalls { get; } = [];
        public Func<byte, ushort, ushort, Memory<byte>, int>? ControlHandler { get; init; }

        public ValueTask<CommandResult<int>> ControlTransferAsync(
            byte requestType, byte request, ushort value, ushort index, Memory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            ControlCalls.Add((request, value, index, data.Length));
            int rc = ControlHandler is not null ? ControlHandler(request, value, index, data) : data.Length;
            return ValueTask.FromResult(CommandResult<int>.Ok(rc));
        }

        public ValueTask<CommandResult<int>> BulkWriteAsync(
            byte endpointOut, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken cancellationToken)
        {
            BulkWrites.Add(data.ToArray());
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }

        public ValueTask<CommandResult<byte[]>> BulkReadAsync(
            byte endpointIn, int maxBytes, int timeoutMs, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandResult<byte[]>.Ok(BulkReads.Count > 0 ? BulkReads.Dequeue() : new byte[Math.Min(64, maxBytes)]));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DirtyJtag_UsesCorrectedTms0x10_ClkReadoutInByte0_AndTdo0x08()
    {
        await using var usb = new ScriptedUsbIo();
        // ResetToIdle writes CmdClk, SigTms(0x10), 5
        await using var dirty = new DirtyJtagTransport(usb);
        Assert.True((await dirty.ResetToIdleAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(0x06, usb.BulkWrites[0][0]);
        Assert.Equal(0x10, usb.BulkWrites[0][1]); // SIG_TMS = 0x10

        usb.BulkWrites.Clear();
        // Shift 2 bits with captureTdo + endState RunTestIdle (exits on last bit via CMD_CLK | 0x80)
        var b = new JtagBatchBuilder(TapState.RunTestIdle);
        var h = b.ShiftDr(2, [0x01], captureTdo: true, TapState.RunTestIdle);
        usb.BulkReads.Enqueue([0x08]); // bit 0 TDO=1 (SIG_TDO=0x08)
        usb.BulkReads.Enqueue([0x00]); // bit 1 TDO=0

        var res = await dirty.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(1UL, h.ReadUInt64(res.Value!));

        // Expect CMD_CLK|0x80 (0x86) on byte 0 and TMS=0x10 on exit bit (without 0x80 in byte 1)
        Assert.Contains(usb.BulkWrites, p => p.Length == 3 && p[0] == 0x86 && p[1] == 0x04);
        Assert.Contains(usb.BulkWrites, p => p.Length == 3 && p[0] == 0x86 && p[1] == 0x10);
    }

    [Fact]
    public async Task UsbDfu_ClearsDfuError_PollsBusyAndManifest_AndRejectsShortStatus()
    {
        int statusStep = 0;
        byte[] MakeStatus(byte status, byte pollMs, byte state) => [status, pollMs, 0, 0, state, 0];

        await using var usb = new ScriptedUsbIo
        {
            ControlHandler = (req, _, _, data) =>
            {
                if (req == 3 && data.Length >= 6)
                {
                    byte[] frame = statusStep++ switch
                    {
                        0 => MakeStatus(0x00, 1, 10), // dfuERROR initially -> triggers DFU_CLRSTATUS
                        1 => MakeStatus(0x00, 1, 4),  // dfuDNBUSY
                        2 => MakeStatus(0x00, 1, 5),  // dfuDNLOAD-IDLE
                        3 => MakeStatus(0x00, 1, 7),  // dfuMANIFEST
                        _ => MakeStatus(0x00, 1, 2),  // dfuIDLE
                    };
                    frame.CopyTo(data.Span);
                    return 6;
                }
                return data.Length;
            }
        };

        await using var dfu = new UsbDfuTransport(usb, blockSize: 4);
        var dl = await dfu.DownloadAsync(0, new byte[] { 1, 2, 3, 4 }, null, CancellationToken.None);
        Assert.True(dl.IsSuccess, dl.Error?.Message);
        Assert.Contains(usb.ControlCalls, c => c.Request == 4); // DFU_CLRSTATUS sent

        // Short status (< 6 bytes) must fail cleanly
        await using var shortUsb = new ScriptedUsbIo { ControlHandler = (req, _, _, _) => req == 3 ? 3 : 0 };
        await using var dfuShort = new UsbDfuTransport(shortUsb);
        var st = await dfuShort.GetStatusAsync(CancellationToken.None);
        Assert.True(st.IsFailure);
        Assert.Equal("dfu_short_status", st.Error!.Code);
    }

    [Fact]
    public void HardwareCatalog_OverlayOverridesFlashQuirks_AndRejectsInvalidEntries()
    {
        string quirkOverlay = """
        {
          "flashQuirks": [
            {
              "manufacturerId": "0xEF",
              "memoryTypeAndCapacity": "0x4018",
              "vendorName": "Winbond Custom Override",
              "overrideSizeBytes": 16777216,
              "pageSizeBytes": 256,
              "sectorSizeBytes": 4096
            }
          ]
        }
        """;
        var merged = HardwareCatalog.Default.WithOverlayJson(quirkOverlay);
        Assert.True(merged.IsSuccess, merged.Error?.Message);
        var matched = merged.Value!.FindFlashQuirk(0xEF, 0x4018);
        Assert.NotNull(matched);
        Assert.Equal("Winbond Custom Override", matched!.VendorName);

        // Numeric undefined enum must be rejected
        string badEnum = """
        {
          "cables": [
            { "id": "bad", "displayName": "Bad", "driverKind": "simulated", "defaultClockHz": 1000, "maxClockHz": 1000, "supportsJtag": true, "qualification": "999" }
          ]
        }
        """;
        Assert.True(HardwareCatalog.Default.WithOverlayJson(badEnum).IsFailure);

        // Duplicate IDs inside same overlay must be rejected
        string dupOverlay = """
        {
          "cables": [
            { "id": "dup", "displayName": "One", "driverKind": "simulated", "defaultClockHz": 1000, "maxClockHz": 1000, "supportsJtag": true, "qualification": "Experimental" },
            { "id": "DUP", "displayName": "Two", "driverKind": "simulated", "defaultClockHz": 1000, "maxClockHz": 1000, "supportsJtag": true, "qualification": "Experimental" }
          ]
        }
        """;
        Assert.True(HardwareCatalog.Default.WithOverlayJson(dupOverlay).IsFailure);

        // Non-positive quirk size must fail integrity validation
        string badQuirkSize = """
        {
          "flashQuirks": [
            { "manufacturerId": "0xEF", "vendorName": "Bad", "pageSizeBytes": 0 }
          ]
        }
        """;
        Assert.True(HardwareCatalog.Default.WithOverlayJson(badQuirkSize).IsFailure);
    }

    [Fact]
    public async Task CommandResult_AndRegistry_EnforceJsonValuesAndNullGuards()
    {
        var zero = CommandResult<int>.Ok(0);
        string zeroJson = JsonSerializer.Serialize(zero, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"value\":0", zeroJson);

        var falsy = CommandResult<bool>.Ok(false);
        string falseJson = JsonSerializer.Serialize(falsy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"value\":false", falseJson);

        var unit = CommandResult<Unit>.Ok(Unit.Value);
        string unitJson = JsonSerializer.Serialize(unit, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("\"value\"", unitJson);

        Assert.Throws<ArgumentException>(() => CommandResult<int>.Fail("x", "missing recovery", outcomeUnknown: true));

        var reg = new CommandRegistry();
        var missingId = await reg.ExecuteAsync<int, int>(null, 1, CancellationToken.None);
        Assert.True(missingId.IsFailure);
        Assert.Equal("unknown_command", missingId.Error!.Code);

        var nullReq = await reg.ExecuteAsync<string, int>("any", null!, CancellationToken.None);
        Assert.True(nullReq.IsFailure);
        Assert.Equal("unknown_command", nullReq.Error!.Code);
    }

    [Fact]
    public async Task XilinxDevice_OpenSpiBridgeAsync_ChecksProviderBeforeTouchingSram()
    {
        await using var sim = SimulatedJtagTransport.CreateArtix7();
        sim.FailOnBatchNumber = 1; // Would fail with JTAG batch error if SRAM load ran before attachedSpiProvider check
        PartDescriptor artix = HardwareCatalog.Default.ListParts().First(p => p.Family == "xilinx-7");
        var dev = new XilinxDevice(artix, sim, chain: null, attachedSpiProvider: null);

        var res = await dev.OpenSpiBridgeAsync(new BridgeSelection("bridge.bit", SkipLoadBridge: false),
            new byte[] { 0xFF, 0xFF }, progress: null, CancellationToken.None);

        Assert.True(res.IsFailure);
        Assert.Equal("xilinx_bscan_spi_unavailable", res.Error!.Code);
    }

    [Fact]
    public async Task RemoteBitbang_RejectsInvalidPorts()
    {
        var r0 = await RemoteBitbangTransport.ConnectAsync("127.0.0.1", 0, CancellationToken.None);
        Assert.True(r0.IsFailure);
        Assert.Equal("invalid_rbb_endpoint", r0.Error!.Code);

        var rHigh = await RemoteBitbangTransport.ConnectAsync("127.0.0.1", 70000, CancellationToken.None);
        Assert.True(rHigh.IsFailure);
        Assert.Equal("invalid_rbb_endpoint", rHigh.Error!.Code);
    }
}
