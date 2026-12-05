using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;
using FpgaLoader.Cli;
using FpgaLoader.Cli.Compat;
using FpgaLoader.Commands;
using FpgaLoader.Tui;
using LogForge.StaticLogger;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class Round6HostRegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round6HostRegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r6-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        Log.Flush(TimeSpan.FromMilliseconds(100));
        Log.SetEnabled(false);
        Environment.SetEnvironmentVariable("FPGALOADER_SOJ_DIR", null);
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ProgrammerService_ValidatesDfuRestrictions_PlanOperations_AndSvfGitRefAndSha256()
    {
        byte[] bin = [0xAA, 0x99, 0x55, 0x66, 0x00, 0x00, 0x00, 0x00];
        string binPath = Path.Combine(tempDir, "gateware.bin");
        await File.WriteAllBytesAsync(binPath, bin);

        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);

        // --dfu rejected on doctor.check and sram.load (not silently falling back to JTAG)
        var dfuDoc = await svc.Registry.ExecuteAsync<AdapterConnectionOptions, DoctorReport>(
            "doctor.check", new(BoardId: "orangeCrab", UseDfu: true, VendorId: 0x1209, ProductId: 0x5AF0), CancellationToken.None);
        Assert.True(dfuDoc.IsFailure);
        Assert.Equal("dfu_operation_unsupported", dfuDoc.Error!.Code);

        var dfuSram = await svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "orangeCrab", UseDfu: true, VendorId: 0x1209, ProductId: 0x5AF0), binPath), CancellationToken.None);
        Assert.True(dfuSram.IsFailure);
        Assert.Equal("dfu_operation_unsupported", dfuSram.Error!.Code);

        // --dfu flash.write rejects unsupported non-zero offset & verify & bulkErase & unprotectFirst
        var dfuOff = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "orangeCrab", UseDfu: true, VendorId: 0x1209, ProductId: 0x5AF0), binPath, Offset: 0x1000), CancellationToken.None);
        Assert.True(dfuOff.IsFailure);
        Assert.Equal("dfu_flag_unsupported", dfuOff.Error!.Code);

        var dfuVer = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "orangeCrab", UseDfu: true, VendorId: 0x1209, ProductId: 0x5AF0), binPath, Verify: true), CancellationToken.None);
        Assert.Equal("dfu_flag_unsupported", dfuVer.Error!.Code);

        // plan.compile rejects unknown operation
        var badPlan = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new("not.a.real.op", new(BoardId: "tangprimer20k", Simulate: true)), CancellationToken.None);
        Assert.True(badPlan.IsFailure);
        Assert.Equal("unknown_operation", badPlan.Error!.Code);

        // plan.compile verifies ExpectedSha256 when provided
        var badShaPlan = await svc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile",
            new("sram.load", new(BoardId: "tangprimer20k", Simulate: true), binPath, ExpectedSha256: new string('0', 64)),
            CancellationToken.None);
        Assert.True(badShaPlan.IsFailure);
        Assert.Equal("sha256_mismatch", badShaPlan.Error!.Code);

        // svf.run supports git:<rev>:<path> and ExpectedSha256
        RunGit(tempDir, "init");
        RunGit(tempDir, "config user.email test@example.com");
        RunGit(tempDir, "config user.name TestUser");
        string svfPath = Path.Combine(tempDir, "prog.svf");
        byte[] svfBytes = "STATE RESET IDLE;\n"u8.ToArray();
        await File.WriteAllBytesAsync(svfPath, svfBytes);
        RunGit(tempDir, "add prog.svf");
        RunGit(tempDir, "commit -m add_svf");

        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(svfBytes));
        var svfRes = await svc.Registry.ExecuteAsync<SvfRunRequest, SvfRunReceipt>(
            "svf.run", new(new(BoardId: "tangprimer20k", Simulate: true), "git:HEAD:prog.svf", DryRun: false, ExpectedSha256: expectedSha),
            CancellationToken.None);
        Assert.True(svfRes.IsSuccess, svfRes.Error?.Message);

        var svfBadSha = await svc.Registry.ExecuteAsync<SvfRunRequest, SvfRunReceipt>(
            "svf.run", new(new(BoardId: "tangprimer20k", Simulate: true), "git:HEAD:prog.svf", DryRun: false, ExpectedSha256: new string('a', 64)),
            CancellationToken.None);
        Assert.True(svfBadSha.IsFailure);
        Assert.Equal("sha256_mismatch", svfBadSha.Error!.Code);
    }

    [Fact]
    public async Task OpenSpiFromSession_AutoResolvesDefaultBridgeFromSojDirEnvVar()
    {
        string sojDir = Path.Combine(tempDir, "soj");
        Directory.CreateDirectory(sojDir);
        string defaultBridgeName = HardwareCatalog.Default.FindPart("xc7a35t")!.DefaultBridgeName!;
        byte[] dummyBridge = BuildMinimalXilinxBit("7a35tcsg324");
        string bridgeFile = Path.Combine(sojDir, defaultBridgeName);
        if (defaultBridgeName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            await using var fs = File.Create(bridgeFile);
            await using var gz = new GZipStream(fs, CompressionLevel.Fastest);
            await gz.WriteAsync(dummyBridge);
        }
        else
        {
            await File.WriteAllBytesAsync(bridgeFile, dummyBridge);
        }
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "app.bin"), [0x01, 0x02, 0x03, 0x04]);

        Environment.SetEnvironmentVariable("FPGALOADER_SOJ_DIR", sojDir);
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);

        // Calling flash.write without explicit BridgePath succeeds because DefaultBridgeName is resolved via FPGALOADER_SOJ_DIR
        var res = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write",
            new(new(BoardId: "arty_a7_35t", Simulate: true), Path.Combine(tempDir, "app.bin"), SkipLoadBridge: false, Verify: false),
            CancellationToken.None);
        Assert.True(res.IsSuccess, res.Error?.Message);
    }

    private static byte[] BuildMinimalXilinxBit(string part)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01]);
        ms.WriteByte((byte)'b');
        byte[] bBytes = Encoding.ASCII.GetBytes(part + "\0");
        Span<byte> len2 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)bBytes.Length);
        ms.Write(len2);
        ms.Write(bBytes);
        byte[] payload = [0xFF, 0xFF, 0xFF, 0xFF, 0xAA, 0x99, 0x55, 0x66, 0x30, 0x01, 0x80, 0x01, 0x03, 0x62, 0xD0, 0x93];
        ms.WriteByte((byte)'e');
        Span<byte> len4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len4, (uint)payload.Length);
        ms.Write(len4);
        ms.Write(payload);
        return ms.ToArray();
    }

    [Fact]
    public async Task ModernCliJson_RejectsNonObjectRoots_AndCompatRejectsInvalidFlagCombinations()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        foreach (string nonObj in new[] { "[]", "null", "123" })
        {
            using var input = new StringReader(nonObj);
            using var output = new StringWriter();
            int rc = await ModernCli.RunJsonBatchAsync(svc, input, output, CancellationToken.None);
            Assert.Equal(1, rc);
            Assert.Contains("invalid_json", output.ToString());
        }

        string binFile = Path.Combine(tempDir, "test.bin");
        await File.WriteAllBytesAsync(binFile, [0x01, 0x02, 0x03, 0x04]);
        using var cOut = new StringWriter();
        using var cErr = new StringWriter();
        Assert.Equal(2, await CompatArgTranslator.RunAsync(["-m", "--verify", binFile], svc, cOut, cErr));
        Assert.Equal(2, await CompatArgTranslator.RunAsync(["-m", "-o", "0x1000", binFile], svc, cOut, cErr));

        string svfFile = Path.Combine(tempDir, "test.svf");
        await File.WriteAllTextAsync(svfFile, "STATE RESET IDLE;");
        Assert.Equal(2, await CompatArgTranslator.RunAsync(["--verify", svfFile], svc, cOut, cErr));
    }

    [Fact]
    public async Task Tui_RenderSnapshotIsRaceFree_SupportsEndKeyOnCatalog_AndFormatsConfirmPromptPerAction()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        using var state = new FpgaTuiState
        {
            ActiveTab = TuiTab.Catalog,
            CatalogKind = TuiCatalogKind.Parts,
            ImagePath = "top.bit",
            Simulate = true,
        };

        // End jumps to last filtered catalog item cleanly when clamped on render
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('\0', ConsoleKey.End, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        var frameCat = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 120, 28, useAnsiColors: false);
        Assert.Equal(HardwareCatalog.Default.ListParts().Count - 1, state.SelectedCatalogIndex);

        // ResetDevice confirm prompt does NOT mention fake image/offset
        state.ActiveTab = TuiTab.Operations;
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('r', ConsoleKey.R, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        var resetFrame = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 120, 28, useAnsiColors: false);
        Assert.Contains("Confirm device.reset", resetFrame.Lines[^1]);
        Assert.DoesNotContain("off=0x", resetFrame.Lines[^1]);

        // Cancel prompt and hammer concurrent LastError toggling vs RenderFrame
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);

        using var raceCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var writer = Task.Run(() =>
        {
            int n = 0;
            while (!raceCts.IsCancellationRequested)
            {
                state.LastError = (n++ & 1) == 0 ? CommandError.Execution("e", "msg") : null;
                state.StatusBanner = $"tick {n}";
            }
        });
        var reader = Task.Run(() =>
        {
            while (!raceCts.IsCancellationRequested)
                _ = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 100, 24, useAnsiColors: false);
        });
        await Task.WhenAll(writer, reader);
        _ = frameCat;
    }

    private static void RunGit(string cwd, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
    }
}
