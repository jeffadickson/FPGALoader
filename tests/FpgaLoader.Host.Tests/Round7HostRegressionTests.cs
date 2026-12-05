using System.Text;
using System.Text.Json;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;
using FpgaLoader.Cli;
using FpgaLoader.Cli.Compat;
using FpgaLoader.Commands;
using FpgaLoader.Tui;
using LogForge.StaticLogger;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class Round7HostRegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round7HostRegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r7-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        Log.Flush(TimeSpan.FromMilliseconds(100));
        Log.SetEnabled(false);
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private static string BuildIntelHexRecord(int byteCount, ushort addr, byte recType, ReadOnlySpan<byte> data)
    {
        int sum = byteCount + (addr >> 8) + (addr & 0xFF) + recType;
        var sb = new StringBuilder();
        sb.Append(':').Append(byteCount.ToString("X2")).Append(addr.ToString("X4")).Append(recType.ToString("X2"));
        for (int i = 0; i < data.Length; i++)
        {
            sum += data[i];
            sb.Append(data[i].ToString("X2"));
        }
        sb.Append(((byte)(-sum)).ToString("X2"));
        return sb.ToString();
    }

    [Fact]
    public async Task CompatCli_ForwardsWithFlashOnDetect_AndRejectsExtraPositionalOrConflictingDumpFlags()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        using var out1 = new StringWriter();
        using var err1 = new StringWriter();

        int rc = await CompatArgTranslator.RunAsync(
            ["--detect", "--with-flash", "-b", "tangprimer20k", "--simulate"], svc, out1, err1);
        Assert.Equal(0, rc);
        using (var doc = JsonDocument.Parse(out1.ToString()))
        {
            Assert.True(doc.RootElement.TryGetProperty("flash", out var flashProp));
            Assert.NotEqual(JsonValueKind.Null, flashProp.ValueKind);
        }

        string binFile = Path.Combine(tempDir, "fw.bin");
        await File.WriteAllBytesAsync(binFile, [0x01, 0x02, 0x03, 0x04]);

        foreach (string[] badArgs in new string[][]
        {
            ["-r", binFile],
            ["--protect-flash", binFile],
            ["--detect", binFile],
            ["--dump-flash", "--verify", Path.Combine(tempDir, "out.bin")],
            ["--dump-flash", "--skip-reset", Path.Combine(tempDir, "out2.bin")],
        })
        {
            using var bOut = new StringWriter();
            using var bErr = new StringWriter();
            int badRc = await CompatArgTranslator.RunAsync(badArgs, svc, bOut, bErr);
            Assert.Equal(2, badRc);
        }
    }

    [Fact]
    public async Task ProgrammerService_PlansDeviceInspect_LocksDfuByPhysicalDevice_AndRejectsNonZeroDfuHexBase()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);

        var inspectPlan = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new("device.inspect", new(BoardId: "tangprimer20k", Simulate: true)), CancellationToken.None);
        Assert.True(inspectPlan.IsSuccess, inspectPlan.Error?.Message);

        // Two DFU plans targeting same VID:PID with different --cable presets must share the same DFU AdapterKey
        var dfuPlanA = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile",
            new("flash.write", new(CableId: "ft2232", VendorId: 0x1209, ProductId: 0x5AF0, UseDfu: true)),
            CancellationToken.None);
        var dfuPlanB = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile",
            new("flash.write", new(CableId: "cmsisdap", VendorId: 0x1209, ProductId: 0x5AF0, UseDfu: true)),
            CancellationToken.None);
        Assert.True(dfuPlanA.IsSuccess, dfuPlanA.Error?.Message);
        Assert.True(dfuPlanB.IsSuccess, dfuPlanB.Error?.Message);
        Assert.StartsWith("dfu:", dfuPlanA.Value!.AdapterKey);
        Assert.Equal(dfuPlanA.Value.AdapterKey, dfuPlanB.Value!.AdapterKey);

        // Intel HEX with extended linear address 0x0001_0000 (non-zero BaseAddress) must be rejected by DFU raw write
        string hexPath = Path.Combine(tempDir, "nonzero.hex");
        string hex = string.Join('\n',
            BuildIntelHexRecord(2, 0x0000, 0x04, [0x00, 0x01]),
            BuildIntelHexRecord(4, 0x0000, 0x00, [0xDE, 0xAD, 0xBE, 0xEF]),
            ":00000001FF");
        await File.WriteAllTextAsync(hexPath, hex);

        var dfuNonZero = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write",
            new(new(BoardId: "orangeCrab", VendorId: 0x1209, ProductId: 0x5AF0, UseDfu: true), hexPath),
            CancellationToken.None);
        Assert.True(dfuNonZero.IsFailure);
        Assert.Equal("dfu_nonzero_offset_unsupported", dfuNonZero.Error!.Code);
    }

    [Fact]
    public async Task McpServerHost_ForwardsUseDfuAndExposesIndexChainOnDoctorAndPlanTools()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        var tools = McpServerHost.BuildTools(
            svc,
            defaultSimulate: false,
            defaultConnection: new AdapterConnectionOptions(BoardId: "orangeCrab", VendorId: 0x1209, ProductId: 0x5AF0, UseDfu: true, DfuAltSetting: 2));

        var doctorTool = tools.First(t => t.ProtocolTool.Name == "doctor_adapter");
        var planTool = tools.First(t => t.ProtocolTool.Name == "plan_operation");

        // Invoking doctor_adapter with defaultConnection.UseDfu == true fails with dfu_operation_unsupported (proving UseDfu propagation)
        string schemaDoc = doctorTool.ProtocolTool.InputSchema.GetRawText();
        string schemaPlan = planTool.ProtocolTool.InputSchema.GetRawText();
        Assert.Contains("indexChain", schemaDoc);
        Assert.Contains("indexChain", schemaPlan);

        await using var dummyServer = McpServer.Create(new StreamServerTransport(Stream.Null, new MemoryStream()),
            new() { ServerInfo = new Implementation { Name = "test", Version = "1.0" }, ToolCollection = tools });
        var ctx = new RequestContext<CallToolRequestParams>(
            dummyServer,
            new JsonRpcRequest { Method = "tools/call", Id = new RequestId(1) },
            new CallToolRequestParams
            {
                Name = "doctor_adapter",
                Arguments = new Dictionary<string, JsonElement>()
            });
        var mcpEx = await Assert.ThrowsAsync<McpException>(async () =>
            await doctorTool.InvokeAsync(ctx, CancellationToken.None));
        Assert.Contains("dfu_operation_unsupported", mcpEx.Message);
    }

    [Fact]
    public async Task Tui_HandlesNarrow20x12Frames_ClampsLogScrollOnHomeDown_AndClearsStaleErrorsAndAltKeys()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        using var state = new FpgaTuiState
        {
            Simulate = true,
            ShowLogDetails = true,
        };
        state.SetLoggingEnabled(true);
        for (int i = 0; i < 20; i++)
            Log.Info($"msg {i}", ("idx", (long)i));
        Assert.Equal(20, state.SnapshotLogs().Length);

        // Verify Home -> DownArrow immediately decrements from clamped maxScroll rather than getting stuck at 20
        state.ActiveTab = TuiTab.Logs;
        await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.Home, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(19, state.LogScrollOffset);
        await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(18, state.LogScrollOffset);

        // EditImagePath ignores Alt+<char>, clears stale LastError on Enter, and scrolls cursor at width 20
        state.LastError = CommandError.Execution("stale", "old error");
        await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo('e', ConsoleKey.E, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo('x', ConsoleKey.X, false, alt: true, control: false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(string.Empty, state.InputBuffer);

        foreach (char c in "very/long/sub/path/bitstream_v2.bit")
        {
            await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false),
                state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        }
        var narrowPromptFrame = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 20, 12, useAnsiColors: false);
        Assert.Equal(12, narrowPromptFrame.Lines.Length);
        Assert.Contains("_", narrowPromptFrame.Lines[^1]);

        await FpgaTuiController.HandleKeyAsync(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Null(state.LastError);

        // Render narrow 20x12 across all tabs cleanly
        foreach (var tab in Enum.GetValues<TuiTab>())
        {
            state.ActiveTab = tab;
            var f = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 20, 12, useAnsiColors: false);
            Assert.Equal(12, f.Lines.Length);
        }

        // Redirected stdin in headless test runner returns false / exit code 2
        if (Console.IsInputRedirected)
        {
            using var tuiOut = new StringWriter();
            using var tuiErr = new StringWriter();
            bool ran = await FpgaTuiApp.RunAsync(svc, HostAuthorizationPolicy.InteractiveCli, state, null, tuiErr, CancellationToken.None);
            Assert.False(ran);
            Assert.Contains("redirected", tuiErr.ToString(), StringComparison.OrdinalIgnoreCase);

            int cliRc = await ModernCli.RunAsync(["tui", "--simulate"], svc, tuiOut, tuiErr);
            Assert.Equal(2, cliRc);
        }
    }
}
