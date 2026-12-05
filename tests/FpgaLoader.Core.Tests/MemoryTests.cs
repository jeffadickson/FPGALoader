using FpgaLoader.Memory;
using FpgaLoader.Transports.Simulated;

namespace FpgaLoader.Core.Tests;

public sealed class MemoryTests
{
    [Fact]
    public async Task SpiFlashEngine_DetectsSfdp_ProgramsVerifiesDumpsAndHandlesSst26Unlock()
    {
        await using var flash = new SimulatedSpiFlash(sizeBytes: 2 * 1024 * 1024, mfgId: 0xBF, memType: 0x26, capCode: 0x41, sst26Mode: true, initialStatus: 0x1C);
        var engine = new SpiFlashEngine(flash);

        var geom = await engine.DetectAsync(CancellationToken.None);
        Assert.True(geom.IsSuccess);
        Assert.True(geom.Value!.SfdpDiscovered);
        Assert.True(geom.Value.RequiresGlobalBlockUnlock);
        Assert.Equal(2 * 1024 * 1024, geom.Value.SizeBytes);

        byte[] data = Enumerable.Range(0, 1024).Select(i => (byte)(i * 13)).ToArray();
        var wr = await engine.WriteAndVerifyAsync(geom.Value, offset: 4096, data, bulkErase: false, unprotectFirst: true, verify: true, null, CancellationToken.None);
        Assert.True(wr.IsSuccess);

        var rd = await engine.ReadAsync(geom.Value, 4096, 1024, null, CancellationToken.None);
        Assert.True(rd.IsSuccess);
        Assert.Equal(data, rd.Value);
    }

    [Fact]
    public async Task SpiFlashEngine_ReportsOutcomeUnknownOnMidWriteTimeout()
    {
        await using var flash = new SimulatedSpiFlash(sizeBytes: 1024 * 1024);
        var engine = new SpiFlashEngine(flash);
        var geom = (await engine.DetectAsync(CancellationToken.None)).Value!;

        // 1st write transfer is sector erase, 2nd is first page program, 3rd is second page program -> inject fault on 3rd!
        flash.InjectFaultOnWriteTransferNumber = 3;
        byte[] payload = new byte[512];
        Array.Fill(payload, (byte)0xA5);

        var wr = await engine.WriteAndVerifyAsync(geom, 0, payload, bulkErase: false, unprotectFirst: false, verify: true, null, CancellationToken.None);
        Assert.True(wr.IsFailure);
        Assert.True(wr.Error!.OutcomeUnknown);
        Assert.NotNull(wr.Error.Recovery);
        Assert.Equal(256, wr.Error.Recovery!.LastConfirmedOffset);
        Assert.Equal(256, wr.Error.Recovery.AffectedOffset);
    }

    [Fact]
    public void BpiFlashEngine_ParsesCfiQueryTable()
    {
        byte[] cfi = new byte[64];
        cfi[0x10] = (byte)'Q'; cfi[0x11] = (byte)'R'; cfi[0x12] = (byte)'Y';
        cfi[0x13] = 0x02; cfi[0x14] = 0x00; // AMD/Spansion primary command set
        cfi[0x27] = 24;                     // 2^24 = 16 MiB
        cfi[0x2A] = 6; cfi[0x2B] = 0;       // 64-byte write buffer
        cfi[0x2C] = 1;                      // 1 erase region
        cfi[0x2D] = 0x7F; cfi[0x2E] = 0x00; // 128 blocks
        cfi[0x2F] = 0x00; cfi[0x30] = 0x02; // 0x0200 * 256 = 128 KiB block

        var res = BpiFlashEngine.ParseCfiQuery(cfi);
        Assert.True(res.IsSuccess);
        Assert.Equal(16L * 1024 * 1024, res.Value!.SizeBytes);
        Assert.Equal(64, res.Value.WriteBufferBytes);
        Assert.Single(res.Value.EraseRegions);
        Assert.Equal((128, 128 * 1024), res.Value.EraseRegions[0]);
    }
}
