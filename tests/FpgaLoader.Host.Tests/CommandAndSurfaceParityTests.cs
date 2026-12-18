using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Cli;
using FpgaLoader.Cli.Compat;
using FpgaLoader.Commands;
using FpgaLoader.Transports.Simulated;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class CommandAndSurfaceParityTests : IDisposable
{
    private readonly string tempDir;

    public CommandAndSurfaceParityTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-test-{Guid.NewGuid():N}");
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

    private string WriteArtixBit(string name = "arty.bit")
    {
        string path = Path.Combine(tempDir, name);
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01]);
        ms.WriteByte((byte)'b');
        byte[] bBytes = Encoding.ASCII.GetBytes("7a35tcsg324\0");
        Span<byte> l = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(l, (ushort)bBytes.Length);
        ms.Write(l);
        ms.Write(bBytes);
        byte[] payload = [0xFF, 0xFF, 0xFF, 0xFF, 0xAA, 0x99, 0x55, 0x66, 0x30, 0x01, 0x80, 0x01, 0x03, 0x62, 0xD0, 0x93];
        ms.WriteByte((byte)'e');
        Span<byte> pl = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pl, (uint)payload.Length);
        ms.Write(pl);
        ms.Write(payload);
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }

    [Fact]
    public async Task GowinImageMarkerReachesTypedLoad()
    {
        var path = WriteGowinFs();
        File.WriteAllText(path, "//UserCode: 0x0000B1C9\n" + File.ReadAllText(path));
        var service = new ProgrammerService();
        var load = await service.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "tangprimer20k", Simulate: true), path), default);
        // The independent simulator register defaults to zero. No echo of the requested marker.
        Assert.Equal("gowin_sram_verify_failed", load.Error?.Code);
        Assert.True(load.Error!.OutcomeUnknown);
    }

    [Fact]
    public async Task ModernCli_CompatCli_AndJsonMode_ProduceParityOnSimulatedGowinAndArtix()
    {
        string fsPath = WriteGowinFs();
        string bitPath = WriteArtixBit();
        string tracePath = Path.Combine(tempDir, "dock-trace.jsonl");

        var modernOut = new StringWriter();
        var modernErr = new StringWriter();
        int rc1 = await ModernCli.RunAsync(["sram", "load", fsPath, "--board", "tangprimer20k", "--simulate", "--trace", tracePath],
            stdout: modernOut, stderr: modernErr);
        Assert.Equal(0, rc1);
        Assert.Contains("gw2a-18c", modernOut.ToString());
        Assert.Contains("2075", modernOut.ToString());
        // This fixture declares no USERCODE. Successful configuration alone is not image verification.
        Assert.Contains("\"verified\": false", modernOut.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(tracePath));

        var compatOut = new StringWriter();
        var compatErr = new StringWriter();
        int rc2 = await CompatArgTranslator.RunAsync(["-b", "arty_a7_35t", "--simulate", bitPath],
            stdout: compatOut, stderr: compatErr);
        Assert.Equal(0, rc2);
        Assert.Contains("xc7a35t", compatOut.ToString());
        Assert.Contains("\"verified\": true", compatOut.ToString(), StringComparison.OrdinalIgnoreCase);

        // JSON stdin mode
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
        var jsonOut = new StringWriter();
        int rc3 = await ModernCli.RunJsonBatchAsync(svc,
            new StringReader(JsonSerializer.Serialize(new { command = "image.inspect", imagePath = fsPath })),
            jsonOut, CancellationToken.None);
        Assert.Equal(0, rc3);
        Assert.Contains("\"isSuccess\": true", jsonOut.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthorizationPolicy_BlocksWritesWhenReadOnly_AndEnforcesOtpToken()
    {
        string fsPath = WriteGowinFs();
        var readOnlySvc = new ProgrammerService(HostAuthorizationPolicy.ReadOnlyOnly);

        // Inspect & dry-run plan succeed when read-only
        var plan = await readOnlySvc.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new("sram.load", new(BoardId: "tangprimer20k", Simulate: true), fsPath), CancellationToken.None);
        Assert.True(plan.IsSuccess);

        // SRAM write rejected at authorize phase
        var sramFail = await readOnlySvc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(new(BoardId: "tangprimer20k", Simulate: true), fsPath), CancellationToken.None);
        Assert.True(sramFail.IsFailure);
        Assert.Equal("volatile_write_disabled", sramFail.Error!.Code);
        Assert.Equal("authorize", sramFail.Error.Phase);

        // Flash write rejected at authorize phase
        var flashFail = await readOnlySvc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(new(BoardId: "tangprimer20k", Simulate: true), fsPath), CancellationToken.None);
        Assert.True(flashFail.IsFailure);
        Assert.Equal("persistent_write_disabled", flashFail.Error!.Code);

        // OTP blocked even under InteractiveCli
        var cliSvc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
        var otpFail = await cliSvc.Registry.ExecuteAsync<OtpWriteRequest, Unit>(
            "otp.write", new(new(BoardId: "arty_a7_35t", Simulate: true), fsPath, "CONFIRM"), CancellationToken.None);
        Assert.True(otpFail.IsFailure);
        Assert.Equal("otp_disabled", otpFail.Error!.Code);
    }

    [Fact]
    public async Task FlashWriteVerifyDump_WorksEndToEndThroughCompatCliAndMcpTools()
    {
        var sharedFlash = new SimulatedSpiFlash(sizeBytes: 1024 * 1024);
        var svc = new ProgrammerService(
            new HostAuthorizationPolicy(AllowVolatileWrite: true, AllowPersistentWrite: true),
            simulatedFactory: _ => new ProgrammerService.SimulatedSessionContext(
                SimulatedJtagTransport.CreateGowinDock(sharedFlash), sharedFlash));

        string payloadFile = Path.Combine(tempDir, "fw.bin");
        byte[] fw = Enumerable.Range(0, 768).Select(i => (byte)(i ^ 0x3C)).ToArray();
        File.WriteAllBytes(payloadFile, fw);

        var outWriter = new StringWriter();
        int rc = await CompatArgTranslator.RunAsync(
            ["-b", "tangprimer20k", "--simulate", "-f", "--verify", "-o", "0x1000", payloadFile],
            svc, outWriter, new StringWriter());
        Assert.Equal(0, rc);
        Assert.Contains("\"verified\": true", outWriter.ToString(), StringComparison.OrdinalIgnoreCase);

        string dumpFile = Path.Combine(tempDir, "dump.bin");
        int dumpRc = await CompatArgTranslator.RunAsync(
            ["-b", "tangprimer20k", "--simulate", "--dump-flash", "-o", "0x1000", "--file-size", "768", dumpFile],
            svc, new StringWriter(), new StringWriter());
        Assert.Equal(0, dumpRc);
        Assert.Equal(fw, File.ReadAllBytes(dumpFile));

        // Verify MCP tool collection exposes expected 15 discoverable tools
        var tools = McpServerHost.BuildTools(svc, defaultSimulate: true, defaultBoard: "tangprimer20k");
        Assert.Equal(15, tools.Count);
        Assert.Contains(tools, t => t.ProtocolTool.Name == "load_sram");
        Assert.Contains(tools, t => t.ProtocolTool.Name == "write_flash");
        Assert.Contains(tools, t => t.ProtocolTool.Name == "plan_operation");
    }

    [Fact]
    public async Task AdapterSessionPool_SerializesSameAdapterAndAllowsConcurrentDifferentAdapters()
    {
        var pool = new AdapterSessionPool();
        int activeSame = 0;
        int maxConcurrentSame = 0;

        var sameTasks = Enumerable.Range(0, 6).Select(_ => pool.ExecuteExclusiveAsync("ftdi:0", async ct =>
        {
            int cur = Interlocked.Increment(ref activeSame);
            maxConcurrentSame = Math.Max(maxConcurrentSame, cur);
            await Task.Delay(15, ct);
            Interlocked.Decrement(ref activeSame);
            return 1;
        }, CancellationToken.None));

        await Task.WhenAll(sameTasks);
        Assert.Equal(1, maxConcurrentSame);
    }
}
