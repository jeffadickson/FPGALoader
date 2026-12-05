using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Simulated;

namespace FpgaLoader.Core.Tests;

public sealed class JtagAndSvfTests
{
    [Fact]
    public void TapFsm_ShortestPathsReachEveryTargetStateFromEverySourceState()
    {
        foreach (TapState from in Enum.GetValues<TapState>())
        {
            foreach (TapState to in Enum.GetValues<TapState>())
            {
                var (len, bits) = TapFsm.GetTmsPath(from, to);
                TapState cur = from;
                for (int i = 0; i < len; i++)
                    cur = TapFsm.NextState(cur, ((bits >> i) & 1u) != 0);
                Assert.Equal(to, cur);
            }
        }
    }

    [Fact]
    public async Task ChainDiscoveryAndSelectedTapRouting_WorkAcrossMixedChain()
    {
        var sim = new SimulatedJtagTransport(
        [
            new SimulatedTapDevice(0x149511C3u, 4),
            new SimulatedTapDevice(0x0362D093u, 6),
            new SimulatedTapDevice(null, 4), // BYPASS-only neighbor
        ]);

        var discovered = await JtagChainController.DiscoverChainAsync(sim, CancellationToken.None);
        Assert.True(discovered.IsSuccess);
        Assert.Equal(3, discovered.Value!.Count);
        Assert.Equal(0x149511C3u, discovered.Value[0].IdCode);
        Assert.Equal(0x0362D093u, discovered.Value[1].IdCode);
        Assert.True(discovered.Value[2].IsBypass);

        var twoTapSim = new SimulatedJtagTransport(
        [
            new SimulatedTapDevice(0x149511C3u, 4),
            new SimulatedTapDevice(0x0362D093u, 6),
        ]);
        var selection = new JtagChainSelection([new(0x149511C3u, 4), new(0x0362D093u, 6)], selectedIndex: 1);
        var verified = await selection.VerifyChainAsync(twoTapSim, CancellationToken.None);
        Assert.True(verified.IsSuccess);

        // Pack IR and DR for selected TAP index 1
        byte[] packedIr = selection.PackInstruction(0x09u);
        byte[] packedDr = selection.PackData(32, new byte[4]);
        var b = new JtagBatchBuilder(twoTapSim.CurrentState);
        b.ShiftIr(selection.TotalIrBits, packedIr);
        var drHandle = b.ShiftDr(selection.PackDataBitCount(32), packedDr, captureTdo: true);
        var exec = await twoTapSim.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(exec.IsSuccess);

        byte[] selectedOut = selection.UnpackData(32, drHandle.Slice(exec.Value!));
        Assert.Equal(0x0362D093u, BitConverter.ToUInt32(selectedOut));
    }

    [Fact]
    public async Task SvfExecutor_ExecutesAndReportsExactLineOnTdoMismatch()
    {
        var sim = SimulatedJtagTransport.CreateGowinDock();
        string goodSvf = """
        STATE RESET IDLE;
        SIR 8 TDI (11);
        SDR 32 TDI (00000000) TDO (0000081B) MASK (0FFFFFFF);
        """;
        var plan = SvfParser.Parse(goodSvf);
        Assert.True(plan.IsSuccess);

        var sw = new StringWriter();
        await using var traced = new TracingJtagTransport(sim, sw, "tangprimer20k");
        var res = await SvfExecutor.ExecuteAsync(plan.Value!, traced, CancellationToken.None);
        Assert.True(res.IsSuccess);
        Assert.Equal(3, res.Value);
        Assert.Contains("\"version\":1", sw.ToString());
        Assert.Contains("tdiSha256", sw.ToString());

        string badSvf = """
        STATE RESET IDLE;
        SIR 8 TDI (11);
        SDR 32 TDI (00000000) TDO (DEADBEEF) MASK (FFFFFFFF);
        """;
        var badPlan = SvfParser.Parse(badSvf);
        var fail = await SvfExecutor.ExecuteAsync(badPlan.Value!, sim, CancellationToken.None);
        Assert.True(fail.IsFailure);
        Assert.Equal("svf_tdo_mismatch", fail.Error!.Code);
        Assert.Contains("line 3", fail.Error.Message);
    }
}
