using System.Text.Json;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Cli;
using FpgaLoader.Cli.Compat;
using FpgaLoader.Commands;
using LogForge.StaticLogger;
using ModelContextProtocol.Protocol;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class Round4HostRegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round4HostRegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        Log.Flush(TimeSpan.FromMilliseconds(100));
        Log.SetEnabled(false);
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ModernCli_SupportsHexOffset_ValidatesCatalogKind_AndHandlesCancellation()
    {
        string binPath = Path.Combine(tempDir, "fw.bin");
        await File.WriteAllBytesAsync(binPath, [0xAA, 0xBB, 0xCC, 0xDD]);
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);

        using var outW = new StringWriter();
        using var errW = new StringWriter();
        int rc = await ModernCli.RunAsync(
            ["flash", "write", binPath, "--board", "tangprimer20k", "--simulate", "--dry-run", "--offset", "0x1000", "--json"],
            svc, outW, errW);
        Assert.Equal(0, rc);
        using var doc = JsonDocument.Parse(outW.ToString());
        Assert.Equal(0x1000L, doc.RootElement.GetProperty("value").GetProperty("offset").GetInt64());

        using var badOut = new StringWriter();
        using var badErr = new StringWriter();
        int badKind = await ModernCli.RunAsync(["catalog", "invalid_kind", "--json"], svc, badOut, badErr);
        Assert.Equal(1, badKind);
        Assert.Contains("invalid_catalog_kind", badOut.ToString());

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int cancelCode = await ModernCli.RunAsync(["detect", "--board", "tangprimer20k", "--simulate"], svc, badOut, badErr, cancellationToken: cts.Token);
        Assert.Equal(130, cancelCode);
    }

    [Fact]
    public async Task CompatCli_RejectsConflicts_HonorsFileTypeOverSvf_ParsesHexSize_AndReturns130OnCancel()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        using var outW = new StringWriter();
        using var errW = new StringWriter();

        Assert.Equal(2, await CompatArgTranslator.RunAsync(["-f", "-m", "dummy.bin"], svc, outW, errW));
        Assert.Equal(2, await CompatArgTranslator.RunAsync(["--protect-flash", "--unprotect-flash"], svc, outW, errW));
        Assert.Equal(2, await CompatArgTranslator.RunAsync(["--list-boards", "--list-cables"], svc, outW, errW));

        // --detect -f remains valid in openFPGALoader compat mode
        int detectFlash = await CompatArgTranslator.RunAsync(["-b", "tangprimer20k", "--simulate", "--detect", "-f"], svc, outW, errW);
        Assert.Equal(0, detectFlash);

        // File named *.svf with --file-type bin must route as raw binary to sram.load, not svf.run
        string deceptivePath = Path.Combine(tempDir, "payload.svf");
        await File.WriteAllBytesAsync(deceptivePath, [0x01, 0x02, 0x03, 0x04]);
        using var sramOut = new StringWriter();
        using var sramErr = new StringWriter();
        int sramRc = await CompatArgTranslator.RunAsync(
            ["-b", "tangprimer20k", "--simulate", "-m", "--file-type", "raw", "--dry-run", "-v", deceptivePath],
            svc, sramOut, sramErr);
        Assert.Equal(0, sramRc);
        Assert.DoesNotContain("operationsExecuted", sramOut.ToString());
        Assert.Contains("payloadSha256", sramOut.ToString());

        // Hex --file-size on dry validation path
        using var dumpErr = new StringWriter();
        int dumpBadSize = await CompatArgTranslator.RunAsync(
            ["-b", "tangprimer20k", "--simulate", "--dump-flash", "--file-size", "0x2000", "--skip-load-bridge", Path.Combine(tempDir, "out.bin")],
            svc, new StringWriter(), dumpErr);
        Assert.Equal(0, dumpBadSize);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(130, await CompatArgTranslator.RunAsync(["--list-boards"], svc, new StringWriter(), new StringWriter(), cts.Token));
    }

    [Fact]
    public async Task ProgrammerService_AndMcp_ExposeParityParameters_AndValidateUnsupportedFlags()
    {
        string binPath = Path.Combine(tempDir, "bit.bin");
        await File.WriteAllBytesAsync(binPath, [0x01, 0x02, 0x03, 0x04]);
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);

        var skipReset = await svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "tangprimer20k", Simulate: true), binPath, SkipReset: true), CancellationToken.None);
        Assert.Equal("skip_reset_unsupported", skipReset.Error!.Code);

        var invertEdge = await svc.Registry.ExecuteAsync<AdapterConnectionOptions, DoctorReport>(
            "doctor.check", new(BoardId: "tangprimer20k", InvertReadEdge: true, Simulate: true), CancellationToken.None);
        Assert.Equal("invert_read_edge_unsupported", invertEdge.Error!.Code);

        var customPins = await svc.Registry.ExecuteAsync<AdapterConnectionOptions, DoctorReport>(
            "doctor.check", new(BoardId: "tangprimer20k", Pins: "1:2:3:4", Simulate: true), CancellationToken.None);
        Assert.Equal("custom_pins_unsupported", customPins.Error!.Code);

        var badTargetFlash = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "tangprimer20k", Simulate: true), binPath, TargetFlash: "secondary"), CancellationToken.None);
        Assert.Equal("unsupported_target_flash", badTargetFlash.Error!.Code);

        // Generic-only part must fail sram.load during plan compilation
        var genericPart = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new("sram.load", new(PartId: "ice40up5k", Simulate: true), binPath), CancellationToken.None);
        Assert.Equal("sram_not_supported_by_driver", genericPart.Error!.Code);

        // Null request rejected by registry
        var nullRes = await svc.Registry.ExecuteAsync<CatalogListRequest, CatalogListResponse>(
            "catalog.list", null!, CancellationToken.None);
        Assert.Equal("invalid_request", nullRes.Error!.Code);

        // MCP schema exposes defaultFreqHz & fileType on write_flash
        var tools = McpServerHost.BuildTools(svc, defaultSimulate: true, defaultBoard: "tangprimer20k", defaultFreqHz: 1_000_000, defaultIndexChain: 0);
        Assert.True(tools.TryGetPrimitive("write_flash", out var writeTool));
        string schemaJson = writeTool!.ProtocolTool.InputSchema.GetRawText();
        Assert.Contains("fileType", schemaJson);
        Assert.Contains("bridgePath", schemaJson);
    }
}
