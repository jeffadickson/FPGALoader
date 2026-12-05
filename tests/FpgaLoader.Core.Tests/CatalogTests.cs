using FpgaLoader.Abstractions;
using FpgaLoader.Catalog;

namespace FpgaLoader.Core.Tests;

public sealed class CatalogTests
{
    [Fact]
    public void DefaultCatalog_LoadsFullUpstreamDatabaseAndValidatesReferentialIntegrity()
    {
        var cat = HardwareCatalog.Default;
        Assert.True(cat.ValidateReferentialIntegrity().IsSuccess);
        Assert.True(cat.ListBoards().Count >= 170);
        Assert.True(cat.ListCables().Count >= 70);
        Assert.True(cat.ListParts().Count >= 340);
        Assert.True(cat.ListFlashQuirks().Count >= 60);

        Assert.Equal("gw2a-18c", cat.MatchPartByIdCode(0x0000081Bu)?.Id);
        Assert.Equal("xc7a35t", cat.MatchPartByIdCode(0x1362D093u)?.Id); // version nibble masked
        Assert.Equal("xc7a35t", cat.FindPartByPackageOrModel("xc7a35tcsg324")?.Id);

        foreach (string boardId in new[] { "tangprimer20k", "ac701", "alchitry_au", "ulx3s", "de10nano", "orangeCrab", "gatemate_evb_jtag", "arty_a7_35t", "zcu102", "simulated_dev" })
            Assert.NotNull(cat.FindBoard(boardId));
    }

    [Fact]
    public void RuntimeOverlay_AddsCustomBoardAndRejectsBrokenReference()
    {
        var goodJson = """
        {
          "boards": [
            {
              "id": "custom_dock",
              "displayName": "Custom Dock",
              "partId": "gw2a-18c",
              "cableId": "ft2232",
              "cableInterface": "A",
              "defaultClockHz": 6000000,
              "flashMode": "jtag-spi",
              "hasExternalFlash": true,
              "qualification": "Experimental"
            }
          ]
        }
        """;
        var merged = HardwareCatalog.Default.WithOverlayJson(goodJson);
        Assert.True(merged.IsSuccess);
        Assert.Equal("Custom Dock", merged.Value!.FindBoard("custom_dock")?.DisplayName);

        var badJson = """
        {
          "boards": [
            {
              "id": "broken_board",
              "displayName": "Broken",
              "partId": "nonexistent_part",
              "cableId": "ft2232",
              "hasExternalFlash": false,
              "qualification": "Experimental"
            }
          ]
        }
        """;
        var failed = HardwareCatalog.Default.WithOverlayJson(badJson);
        Assert.True(failed.IsFailure);
        Assert.Equal("missing_board_part", failed.Error!.Code);
    }
}
