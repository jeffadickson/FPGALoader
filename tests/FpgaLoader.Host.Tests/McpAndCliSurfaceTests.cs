using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Cli;
using FpgaLoader.Cli.Compat;
using FpgaLoader.Commands;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Tui;
using LogForge.StaticLogger;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FpgaLoader.Host.Tests;

[CollectionDefinition("GlobalLogForge", DisableParallelization = true)]
public sealed class GlobalLogForgeCollection;

[Collection("GlobalLogForge")]
public sealed class McpAndCliSurfaceTests : IDisposable
{
    private readonly string tempDir;

    public McpAndCliSurfaceTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-host-r1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private string WriteGowinFs(string name = "dock.fs")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, """
        //Part Number: GW2A-LV18PG256C8/I7
        0000011000000000000000000000000000000000000000000000100000011011
        1010101011110000
        """);
        return path;
    }

    [Fact]
    public async Task FlashDump_ReadOnlyPolicyRejectsBridgeLoad_AndAllowsSkipLoadBridge()
    {
        var readOnlySvc = new ProgrammerService(HostAuthorizationPolicy.ReadOnlyOnly);
        string dumpPath = Path.Combine(tempDir, "ro-dump.bin");

        var blocked = await readOnlySvc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump", new(new(BoardId: "tangprimer20k", Simulate: true), dumpPath, 0, 256, SkipLoadBridge: false), CancellationToken.None);
        Assert.True(blocked.IsFailure);
        Assert.Equal("volatile_write_disabled", blocked.Error!.Code);
        Assert.False(File.Exists(dumpPath));

        var allowed = await readOnlySvc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump", new(new(BoardId: "tangprimer20k", Simulate: true), dumpPath, 0, 256, SkipLoadBridge: true), CancellationToken.None);
        Assert.True(allowed.IsSuccess, allowed.Error?.Message);
        Assert.Equal(256, File.ReadAllBytes(dumpPath).Length);
    }

    [Fact]
    public async Task ProgrammerService_EnforcesWorkspaceConfinement_Sha256Pinning_AndNoDumpOverwrite()
    {
        string fsPath = WriteGowinFs();
        var svc = new ProgrammerService(
            new HostAuthorizationPolicy(AllowVolatileWrite: true),
            workspaceRoot: tempDir,
            allowDumpOverwrite: false);

        // Escape outside workspaceRoot is blocked
        var escape = await svc.Registry.ExecuteAsync<ImageInspectRequest, ImageInspectResponse>(
            "image.inspect", new(Path.Combine("..", "outside.fs")), CancellationToken.None);
        Assert.True(escape.IsFailure);
        Assert.Equal("path_outside_workspace", escape.Error!.Code);

        // Mismatched SHA-256 is blocked before hardware load
        var badHash = await svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "tangprimer20k", Simulate: true), "dock.fs",
                ExpectedSha256: new string('0', 64)), CancellationToken.None);
        Assert.True(badHash.IsFailure);
        Assert.Equal("sha256_mismatch", badHash.Error!.Code);

        // Correct SHA-256 succeeds
        var info = await svc.Registry.ExecuteAsync<ImageInspectRequest, ImageInspectResponse>(
            "image.inspect", new("dock.fs"), CancellationToken.None);
        Assert.True(info.IsSuccess);
        var okHash = await svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "tangprimer20k", Simulate: true), "dock.fs",
                ExpectedSha256: info.Value!.Sha256), CancellationToken.None);
        Assert.True(okHash.IsSuccess, okHash.Error?.Message);

        // Non-overwrite flash.dump refuses existing destination
        string outFile = Path.Combine(tempDir, "existing.bin");
        File.WriteAllBytes(outFile, [1, 2, 3]);
        var noOverwrite = await svc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump", new(new(BoardId: "tangprimer20k", Simulate: true), "existing.bin", 0, 64, SkipLoadBridge: true),
            CancellationToken.None);
        Assert.True(noOverwrite.IsFailure);
        Assert.Equal("dump_target_exists", noOverwrite.Error!.Code);
    }

    [Fact]
    public async Task McpTools_EnforceEndpointLockdown_AndStructuredOutcomeUnknown()
    {
        var simFlash = new SimulatedSpiFlash { InjectFaultOnWriteTransferNumber = 2 };
        var svc = new ProgrammerService(
            new HostAuthorizationPolicy(AllowVolatileWrite: true, AllowPersistentWrite: true),
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(simFlash), simFlash),
            workspaceRoot: tempDir);

        var tools = McpServerHost.BuildTools(svc, defaultSimulate: true, defaultBoard: "tangprimer20k");
        var loadTool = tools.Single(t => t.ProtocolTool.Name == "load_sram");

        // Verify load_sram no longer exposes arbitrary board/cable/simulate override parameters
        string schemaJson = loadTool.ProtocolTool.InputSchema.GetRawText();
        Assert.DoesNotContain("\"board\"", schemaJson);
        Assert.DoesNotContain("\"simulate\"", schemaJson);
        Assert.Contains("expectedSha256", schemaJson);

        string fwPath = Path.Combine(tempDir, "fw.bin");
        await File.WriteAllBytesAsync(fwPath, new byte[256]);
        var res = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "tangprimer20k", Simulate: true), "fw.bin"), CancellationToken.None);
        Assert.True(res.IsFailure);
        Assert.True(res.Error!.OutcomeUnknown);
        Assert.NotNull(res.Error.Recovery);

        // Invoke write_flash directly through McpServerTool.InvokeAsync to confirm McpException propagates OutcomeUnknown JSON
        await using var dummyServer = McpServer.Create(new StreamServerTransport(Stream.Null, new MemoryStream()),
            new() { ServerInfo = new Implementation { Name = "test", Version = "1.0" }, ToolCollection = tools });

        var inspectTool = tools.Single(t => t.ProtocolTool.Name == "inspect_image");
        var okCtx = new RequestContext<CallToolRequestParams>(
            dummyServer,
            new JsonRpcRequest { Method = "tools/call", Id = new RequestId(1) },
            new CallToolRequestParams
            {
                Name = "inspect_image",
                Arguments = new Dictionary<string, JsonElement> { ["imagePath"] = JsonSerializer.SerializeToElement("fw.bin") }
            });
        var inspectRes = await inspectTool.InvokeAsync(okCtx, CancellationToken.None);
        Assert.NotEqual(true, inspectRes.IsError);

        var simFlashMcp = new SimulatedSpiFlash { InjectFaultOnWriteTransferNumber = 2 };
        var svcMcp = new ProgrammerService(
            new HostAuthorizationPolicy(AllowVolatileWrite: true, AllowPersistentWrite: true),
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(simFlashMcp), simFlashMcp),
            workspaceRoot: tempDir);
        var mcpTools = McpServerHost.BuildTools(svcMcp, defaultSimulate: true, defaultBoard: "tangprimer20k");
        var writeTool = mcpTools.Single(t => t.ProtocolTool.Name == "write_flash");
        await using var mcpServer2 = McpServer.Create(new StreamServerTransport(Stream.Null, new MemoryStream()),
            new() { ServerInfo = new Implementation { Name = "test", Version = "1.0" }, ToolCollection = mcpTools });
        var failCtx = new RequestContext<CallToolRequestParams>(
            mcpServer2,
            new JsonRpcRequest { Method = "tools/call", Id = new RequestId(2) },
            new CallToolRequestParams
            {
                Name = "write_flash",
                Arguments = new Dictionary<string, JsonElement> { ["imagePath"] = JsonSerializer.SerializeToElement("fw.bin") }
            });
        var mcpEx = await Assert.ThrowsAsync<McpException>(async () => await writeTool.InvokeAsync(failCtx, CancellationToken.None));
        Assert.Contains("\"outcomeUnknown\":true", mcpEx.Message);
        Assert.Contains("\"recovery\"", mcpEx.Message);

        // OutcomeUnknown error surfaced cleanly by CompatArgTranslator
        var compOut = new StringWriter();
        var compErr = new StringWriter();
        var simFlash2 = new SimulatedSpiFlash { InjectFaultOnWriteTransferNumber = 2 };
        var svc2 = new ProgrammerService(
            new HostAuthorizationPolicy(AllowVolatileWrite: true, AllowPersistentWrite: true),
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(simFlash2), simFlash2));
        int rc = await CompatArgTranslator.RunAsync(["-b", "tangprimer20k", "--simulate", "-f", fwPath], svc2, compOut, compErr);
        Assert.Equal(1, rc);
        Assert.Contains("OutcomeUnknown recovery:", compErr.ToString());
    }

    [Fact]
    public async Task ModernCli_ValidatesLogLevels_PlanSubcommand_AndExtendedJsonBatchCommands()
    {
        string fsPath = WriteGowinFs();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        int badLogRc = await ModernCli.RunAsync(["catalog", "boards", "--log-level", "bogus"], stdout: stdout, stderr: stderr);
        Assert.Equal(2, badLogRc);
        Assert.Contains("Invalid --log-level", stderr.ToString());

        int offLogRc = await ModernCli.RunAsync(["catalog", "boards", "--log-level", "off"], stdout: new StringWriter(), stderr: new StringWriter());
        Assert.Equal(0, offLogRc);
        Assert.False(Log.IsAnyEnabled);

        var planOut = new StringWriter();
        int planRc = await ModernCli.RunAsync(
            ["plan", "sram.load", fsPath, "--board", "tangprimer20k", "--simulate", "--json"],
            stdout: planOut, stderr: new StringWriter());
        Assert.Equal(0, planRc);
        Assert.Contains("sram.load", planOut.ToString());

        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
        var jsonOut = new StringWriter();
        int batchRc = await ModernCli.RunJsonBatchAsync(
            svc,
            new StringReader(JsonSerializer.Serialize(new
            {
                command = "plan.compile",
                operation = "sram.load",
                connection = new { boardId = "tangprimer20k", simulate = true },
                imagePath = fsPath
            })),
            jsonOut,
            CancellationToken.None);
        Assert.Equal(0, batchRc);
        Assert.Contains("\"isSuccess\": true", jsonOut.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompatCli_RejectsOutOfRangeAltSetting()
    {
        int rc = await CompatArgTranslator.RunAsync(["--altsetting", "300"], stdout: new StringWriter(), stderr: new StringWriter());
        Assert.Equal(2, rc);
    }

    [Fact]
    public void TuiRenderer_HandlesNarrowWidths_AndDisposeRestoresZeroOverheadLogging()
    {
        using var state = new FpgaTuiState();
        Assert.True(state.SetLoggingEnabled(true));
        Assert.True(Log.IsAnyEnabled);

        foreach (TuiTab tab in new[] { TuiTab.Dashboard, TuiTab.Catalog, TuiTab.Operations, TuiTab.Logs })
        {
            state.ActiveTab = tab;
            var frame = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, width: 32, height: 12, useAnsiColors: false);
            Assert.Equal(12, frame.Lines.Length);
            Assert.All(frame.Lines, line => Assert.True(line.Length <= 32, $"Tab {tab} overflowed width 32: '{line}'"));
        }

        state.Dispose();
        Assert.False(state.HasAttachedLogSink);
        Assert.False(Log.IsAnyEnabled);
    }

    [Fact]
    public async Task DumpFlash_HandlesMultiChunkChannelBackpressure_AndConsumerIoFailure()
    {
        var flash = new SimulatedSpiFlash(sizeBytes: 64 * 1024);
        var svc = new ProgrammerService(
            HostAuthorizationPolicy.InteractiveCli,
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(flash), flash));

        // Multi-chunk dump > 16384 bytes exercises Channel bounded backpressure
        byte[] fw = new byte[40_000];
        for (int i = 0; i < fw.Length; i++) fw[i] = (byte)(i * 13 + 7);
        string fwPath = Path.Combine(tempDir, "large.bin");
        await File.WriteAllBytesAsync(fwPath, fw);

        var writeRes = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "tangprimer20k", Simulate: true), fwPath, Verify: true), CancellationToken.None);
        Assert.True(writeRes.IsSuccess, writeRes.Error?.Message);

        string outPath = Path.Combine(tempDir, "large-dump.bin");
        var dumpRes = await svc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump", new(new(BoardId: "tangprimer20k", Simulate: true), outPath, 0, fw.Length), CancellationToken.None);
        Assert.True(dumpRes.IsSuccess, dumpRes.Error?.Message);
        Assert.Equal(fw, await File.ReadAllBytesAsync(outPath));

        // OutputPath pointing to an existing directory triggers clean CommandResult failure without leaving .tmp files
        string dirTarget = Path.Combine(tempDir, "dir-collision");
        Directory.CreateDirectory(dirTarget);
        var failRes = await svc.Registry.ExecuteAsync<FlashDumpRequest, FlashDumpReceipt>(
            "flash.dump", new(new(BoardId: "tangprimer20k", Simulate: true), dirTarget, 0, 256), CancellationToken.None);
        Assert.True(failRes.IsFailure);
        Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
    }

    [Fact]
    public async Task RunJsonBatch_HandlesMalformedOmittedConnectionAndNullFieldsCleanly()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);

        foreach (string raw in new[]
        {
            "",
            "{invalid json",
            "{}",
            JsonSerializer.Serialize(new { command = "nonexistent.op" }),
            JsonSerializer.Serialize(new { command = "catalog.list", kind = (string?)null }),
            // Exercise omitted connection defaults offline. A default chain.detect opens real hardware.
            JsonSerializer.Serialize(new { command = "plan.compile", operation = "chain.detect" }),
            JsonSerializer.Serialize(new { command = "chain.detect", connection = new { simulate = true } }),
        })
        {
            var outWriter = new StringWriter();
            int rc = await ModernCli.RunJsonBatchAsync(svc, new StringReader(raw), outWriter, CancellationToken.None);
            string json = outWriter.ToString();
            Assert.Contains("isSuccess", json);
            if (raw.Contains("catalog.list"))
                Assert.Equal(0, rc);
            else if (raw.Contains("chain.detect"))
                Assert.Equal(0, rc);
            else
                Assert.Equal(1, rc);
        }
    }

    [Fact]
    public async Task WriteFlash_MultiSegmentPreValidatesAllSegmentsBeforeErasingFlash()
    {
        var flash = new SimulatedSpiFlash(sizeBytes: 64 * 1024);
        // Pre-seed byte 0 with 0x5A so we can verify flash wasn't erased if segment 1 is out of range
        var seedEng = new FpgaLoader.Memory.SpiFlashEngine(flash, HardwareCatalog.Default);
        var geom = (await seedEng.DetectAsync(CancellationToken.None)).Value!;
        Assert.True((await seedEng.WriteAndVerifyAsync(geom, 0, new byte[] { 0x5A }, false, false, true, null, CancellationToken.None)).IsSuccess);

        // Two-segment .mcs where segment 0 is at 0x0000 and segment 1 is at 0x01000000 (exceeds 4 MiB W25Q32 / 64 KiB simulated flash)
        string mcsPath = Path.Combine(tempDir, "bad-seg1.mcs");
        await File.WriteAllTextAsync(mcsPath, string.Join('\n', [
            ":020000040000FA",
            ":0400000001020304F2",
            ":020000040100F9",
            ":04000000AABBCCDDEE",
            ":00000001FF"
        ]));

        var svc = new ProgrammerService(
            HostAuthorizationPolicy.InteractiveCli,
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(flash), flash));

        var res = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "tangprimer20k", Simulate: true), mcsPath), CancellationToken.None);
        Assert.True(res.IsFailure);
        Assert.Equal("flash_range_overflow", res.Error!.Code);
        Assert.False(res.Error.OutcomeUnknown);

        // Flash contents at 0x0000 must still be intact (0x5A)
        var readBack = await seedEng.ReadAsync(geom, 0, 1, null, CancellationToken.None);
        Assert.Equal((byte)0x5A, readBack.Value![0]);
    }
}
