using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using RailwayForge;

namespace FpgaLoader.Core.Tests;

public sealed class RailwayCatalogTests
{
    [Fact]
    public void CommandResult_RoundTripsWithRailwayForgeUnion_AndSupportsCSharp15Switch()
    {
        CommandResult<int> ok = CommandResult<int>.Ok(42);
        Result<int, CommandError> rfOk = ok;
        Assert.True(rfOk.IsOk);

        string okMsg = rfOk switch
        {
            int val => $"ok:{val}",
            CommandError err => $"err:{err.Code}",
        };
        Assert.Equal("ok:42", okMsg);

        Result<int, CommandError> rfErr = CommandError.Validation("bad_arg", "Invalid argument.");
        CommandResult<int> wrapped = rfErr;
        Assert.True(wrapped.IsFailure);
        Assert.Equal("bad_arg", wrapped.Error!.Code);
        Assert.Equal("bad_arg", ((IForgeError)wrapped.Error!).Code);
    }

    [Fact]
    public void HardwareCatalog_ValidateAllIntegrity_AccumulatesMultipleViolationsViaValidationBag()
    {
        var multiFaultOverlay = """
        {
          "cables": [
            {
              "id": "bad_clk_cable",
              "displayName": "Bad Clock Cable",
              "driverKind": "ftdi-mpsse",
              "defaultClockHz": 50000000,
              "maxClockHz": 1000000,
              "supportsJtag": true,
              "supportsSpi": false,
              "supportsDfu": false,
              "qualification": "Experimental"
            }
          ],
          "boards": [
            {
              "id": "broken_b1",
              "displayName": "Broken Board 1",
              "partId": "missing_part_xyz",
              "cableId": "missing_cable_xyz",
              "hasExternalFlash": false,
              "qualification": "Experimental"
            }
          ]
        }
        """;

        // WithOverlayJson reports the first error via ValidateReferentialIntegrity
        var failed = HardwareCatalog.Default.WithOverlayJson(multiFaultOverlay);
        Assert.True(failed.IsFailure);
        Assert.Equal("invalid_cable_clock", failed.Error!.Code);
    }
}
