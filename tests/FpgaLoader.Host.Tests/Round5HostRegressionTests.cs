using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using FpgaLoader.Tui;
using LogForge.StaticLogger;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class Round5HostRegressionTests : IDisposable
{
    private readonly string tempDir;

    public Round5HostRegressionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-r5-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        Log.Flush(TimeSpan.FromMilliseconds(100));
        Log.SetEnabled(false);
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ProgrammerService_RejectsSvfScripts_InSramFlashAndOtpCommands()
    {
        string svfPath = Path.Combine(tempDir, "script.svf");
        await File.WriteAllTextAsync(svfPath, "STATE RESET IDLE;");
        var policy = new HostAuthorizationPolicy(
            AllowVolatileWrite: true,
            AllowPersistentWrite: true,
            AllowIrreversibleFuse: true,
            IrreversibleConfirmationToken: "BURN");
        var svc = new ProgrammerService(policy, workspaceRoot: tempDir);
        var conn = new AdapterConnectionOptions(BoardId: "tangprimer20k", Simulate: true);

        var sram = await svc.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
            "sram.load", new(conn, svfPath), CancellationToken.None);
        Assert.Equal("svf_not_valid_for_sram", sram.Error!.Code);

        var flash = await svc.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
            "flash.write", new(conn, svfPath), CancellationToken.None);
        Assert.Equal("svf_not_valid_for_flash", flash.Error!.Code);

        var otp = await svc.Registry.ExecuteAsync<OtpWriteRequest, Unit>(
            "otp.write", new(conn, svfPath, "BURN"), CancellationToken.None);
        Assert.Equal("svf_not_valid_for_otp", otp.Error!.Code);
    }

    [Fact]
    public async Task Tui_IgnoresAltHotkeys_SupportsPageNavigation_AndSafelyHandlesDispose()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli, workspaceRoot: tempDir);
        using var state = new FpgaTuiState
        {
            ActiveTab = TuiTab.Catalog,
            CatalogKind = TuiCatalogKind.Parts,
            ImagePath = "demo.fs",
            FlashOffset = 0x2000,
            Simulate = true,
        };

        // Alt+f / Alt+s / Alt+r must NOT open write confirmation modal
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('f', ConsoleKey.F, shift: false, alt: true, control: false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(TuiInputMode.Normal, state.InputMode);

        // PageDown / PageUp / Home navigation on Catalog
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('\0', ConsoleKey.PageDown, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(10, state.SelectedCatalogIndex);

        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('\0', ConsoleKey.Home, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        Assert.Equal(0, state.SelectedCatalogIndex);

        // ConfirmWrite includes image filename and flash offset
        await FpgaTuiController.HandleKeyAsync(
            new ConsoleKeyInfo('f', ConsoleKey.F, false, false, false),
            state, svc, HardwareCatalog.Default, null, CancellationToken.None);
        var frame = FpgaTuiRenderer.RenderFrame(state, HardwareCatalog.Default, HostAuthorizationPolicy.InteractiveCli, 120, 28, useAnsiColors: false);
        string bottomLine = frame.Lines[^1];
        Assert.Contains("demo.fs", bottomLine);
        Assert.Contains("0x2000", bottomLine);

        // AppendLog after Dispose is a safe no-op
        state.Dispose();
        state.AppendLog(new StaticLogRecord { TimestampUtc = DateTimeOffset.UtcNow, Level = StaticLogLevel.Info, Stage = "test", Message = "ignored" });
        Assert.Empty(state.SnapshotLogs());
    }
}
