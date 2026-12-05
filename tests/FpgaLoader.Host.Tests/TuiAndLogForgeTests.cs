using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using FpgaLoader.Tui;
using LogForge.StaticLogger;

namespace FpgaLoader.Host.Tests;

[Collection("GlobalLogForge")]
public sealed class TuiAndLogForgeTests
{
    private static ConsoleKeyInfo Key(char ch, ConsoleKey key = ConsoleKey.NoName) =>
        new(ch, key == ConsoleKey.NoName ? ToKey(ch) : key, false, false, false);

    private static ConsoleKey ToKey(char ch) => ch switch
    {
        '1' => ConsoleKey.D1,
        '2' => ConsoleKey.D2,
        '3' => ConsoleKey.D3,
        '4' => ConsoleKey.D4,
        ' ' => ConsoleKey.Spacebar,
        '\r' => ConsoleKey.Enter,
        _ => ConsoleKey.A,
    };

    private static void ResetStaticLogger()
    {
        Log.ClearSinks();
        Log.DisableBacktrace();
        Log.SetEnabled(false);
    }

    [Fact]
    public async Task TuiControllerAndRenderer_BrowseCatalog_DetectSimulated_Plan_AndViewLogForgeLogs()
    {
        ResetStaticLogger();
        var svc = new ProgrammerService(HostAuthorizationPolicy.ReadOnlyOnly);
        using var state = new FpgaTuiState();
        var catalog = HardwareCatalog.Default;

        state.SetLoggingEnabled(true);
        state.LogMinLevel = StaticLogLevel.Trace;
        Log.SetMinimumLevel(StaticLogLevel.Trace);
        try
        {
            // Switch to Catalog tab ('2'), search '/', type "arty_a7_35t", press Enter twice (apply filter + select board)
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('2', ConsoleKey.D2), state, svc, catalog));
            Assert.Equal(TuiTab.Catalog, state.ActiveTab);

            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('/'), state, svc, catalog));
            foreach (char ch in "arty_a7_35t")
                Assert.True(await FpgaTuiController.HandleKeyAsync(Key(ch), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('\r', ConsoleKey.Enter), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('\r', ConsoleKey.Enter), state, svc, catalog));

            Assert.Equal("arty_a7_35t", state.SelectedBoardId);
            Assert.Equal(TuiTab.Dashboard, state.ActiveTab);

            // Run simulated detect ('d') and dry-run plan ('p')
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('d'), state, svc, catalog));
            Assert.NotNull(state.LastDetect);
            Assert.Equal("xc7a35t", state.LastDetect!.MatchedParts[0]);

            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('p'), state, svc, catalog));
            Assert.NotNull(state.LastPlan);

            // Attempt reset write ('r') -> confirm ('y') -> rejected by ReadOnlyOnly policy
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('r'), state, svc, catalog));
            Assert.Equal(TuiInputMode.ConfirmWrite, state.InputMode);
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('y'), state, svc, catalog));
            Assert.NotNull(state.LastError);
            Assert.Equal("volatile_write_disabled", state.LastError!.Code);

            // Switch to Logs tab ('4') and verify LogForge captured structured stages and warning
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('4', ConsoleKey.D4), state, svc, catalog));
            var frame = FpgaTuiRenderer.RenderFrame(state, catalog, HostAuthorizationPolicy.ReadOnlyOnly, 110, 28, useAnsiColors: false);
            string rendered = string.Join('\n', frame.Lines);
            Assert.Contains("LogForge Live Stream", rendered);
            Assert.Contains("chain.detect", rendered);
            Assert.Contains("device.reset", rendered);

            // Quit ('q')
            Assert.False(await FpgaTuiController.HandleKeyAsync(Key('q'), state, svc, catalog));
        }
        finally
        {
            state.Dispose();
            ResetStaticLogger();
        }
    }

    [Fact]
    public async Task Tui_LoggingDisabledByDefault_DoesNotAttachSink_AndRendersGuidance()
    {
        ResetStaticLogger();
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
        using var state = new FpgaTuiState();
        var catalog = HardwareCatalog.Default;

        try
        {
            state.SyncLogSubscription();
            Assert.False(state.LoggingEnabled);
            Assert.False(state.HasAttachedLogSink);
            Assert.False(Log.IsAnyEnabled);

            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('d'), state, svc, catalog));
            Assert.Empty(state.SnapshotLogs());

            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('4', ConsoleKey.D4), state, svc, catalog));
            var frame = FpgaTuiRenderer.RenderFrame(state, catalog, HostAuthorizationPolicy.InteractiveCli, 110, 24, useAnsiColors: false);
            string rendered = string.Join('\n', frame.Lines);

            Assert.Contains("[LOG:off]", rendered);
            Assert.Contains("Logs(off)", rendered);
            Assert.Contains("DISABLED", rendered);
            Assert.Contains("[g]", rendered);
        }
        finally
        {
            state.Dispose();
            ResetStaticLogger();
        }
    }

    [Fact]
    public async Task Tui_ToggleLoggingLive_PauseBuffer_SearchFilter_AndDetailsInspector()
    {
        ResetStaticLogger();
        var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
        using var state = new FpgaTuiState();
        var catalog = HardwareCatalog.Default;

        try
        {
            Assert.False(state.LoggingEnabled);
            Assert.False(Log.IsAnyEnabled);

            // Live enable logging ('g')
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('g'), state, svc, catalog));
            Assert.True(state.LoggingEnabled);
            Assert.True(state.HasAttachedLogSink);
            Assert.True(Log.IsAnyEnabled);

            // Run detect ('d') -> captures logs; switch to Logs tab ('4')
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('d'), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('4', ConsoleKey.D4), state, svc, catalog));
            string initialRendered = string.Join('\n', FpgaTuiRenderer.RenderFrame(
                state, catalog, HostAuthorizationPolicy.InteractiveCli, 120, 26, useAnsiColors: false).Lines);
            Assert.Contains("[LOG:Info]", initialRendered);
            Assert.Contains("chain.detect", initialRendered);

            // Pause logs ('Space'), run doctor ('o') -> buffered while paused
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key(' ', ConsoleKey.Spacebar), state, svc, catalog));
            Assert.True(state.LogPaused);
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('o'), state, svc, catalog));
            Assert.True(state.BufferedWhilePausedCount > 0);

            string pausedRendered = string.Join('\n', FpgaTuiRenderer.RenderFrame(
                state, catalog, HostAuthorizationPolicy.InteractiveCli, 120, 26, useAnsiColors: false).Lines);
            Assert.Contains("PAUSED", pausedRendered);

            // Resume logs ('Space') -> flushes buffered doctor logs
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key(' ', ConsoleKey.Spacebar), state, svc, catalog));
            Assert.False(state.LogPaused);
            Assert.Equal(0, state.BufferedWhilePausedCount);

            string resumedRendered = string.Join('\n', FpgaTuiRenderer.RenderFrame(
                state, catalog, HostAuthorizationPolicy.InteractiveCli, 120, 26, useAnsiColors: false).Lines);
            Assert.Contains("doctor.check", resumedRendered);

            // Search filter ('/') on Logs tab
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('/'), state, svc, catalog));
            Assert.Equal(TuiInputMode.FilterLogs, state.InputMode);
            foreach (char ch in "doctor")
                Assert.True(await FpgaTuiController.HandleKeyAsync(Key(ch), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('\r', ConsoleKey.Enter), state, svc, catalog));
            Assert.Equal(TuiInputMode.Normal, state.InputMode);

            var filteredLogs = state.SnapshotLogs();
            Assert.NotEmpty(filteredLogs);
            Assert.All(filteredLogs, rec => Assert.DoesNotContain("chain.detect", rec.Stage ?? string.Empty));
            string filteredRendered = string.Join('\n', FpgaTuiRenderer.RenderFrame(
                state, catalog, HostAuthorizationPolicy.InteractiveCli, 120, 26, useAnsiColors: false).Lines);
            Assert.Contains("doctor.check", filteredRendered);
            Assert.DoesNotContain("chain.detect", filteredRendered);

            // Toggle inline structured-properties details inspector ('Enter')
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('\r', ConsoleKey.Enter), state, svc, catalog));
            Assert.True(state.ShowLogDetails);
            string detailsRendered = string.Join('\n', FpgaTuiRenderer.RenderFrame(
                state, catalog, HostAuthorizationPolicy.InteractiveCli, 120, 26, useAnsiColors: false).Lines);
            Assert.Contains("Details |", detailsRendered);

            // Live disable logging ('g') -> detaches sink and restores zero-overhead fast path
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('g'), state, svc, catalog));
            Assert.False(state.LoggingEnabled);
            Assert.False(state.HasAttachedLogSink);
            Assert.False(Log.IsAnyEnabled);
        }
        finally
        {
            state.Dispose();
            ResetStaticLogger();
        }
    }

    [Fact]
    public async Task ModernCli_TuiHelp_AdvertisesEnableLoggingAndLogForgeFlags()
    {
        var prevOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int rc = await FpgaLoader.Cli.ModernCli.RunAsync(["tui", "--help"]);
            Assert.Equal(0, rc);
            string help = sw.ToString();
            Assert.Contains("--enable-logging", help);
            Assert.Contains("--log-level", help);
            Assert.Contains("--log-file", help);
            Assert.Contains("--log-tcp", help);
            Assert.Contains("--log-udp", help);
            Assert.Contains("--log-filter", help);
        }
        finally
        {
            Console.SetOut(prevOut);
        }
    }

    [Fact]
    public async Task LogForgeTelemetry_CapturesCommandsWithoutPollutingJsonStdout()
    {
        ResetStaticLogger();
        var captured = new List<StaticLogRecord>();
        LogForgeTelemetry.ConfigureHost(new LogForgeOptions(StaticLogLevel.Debug));
        int sinkId = Log.AddFilteredSink(rec => captured.Add(rec), StaticLogLevel.Trace);
        try
        {
            var svc = new ProgrammerService(HostAuthorizationPolicy.InteractiveCli);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int rc = await FpgaLoader.Cli.ModernCli.RunAsync(
                ["detect", "--simulate", "--json"], svc, stdout, stderr);

            Assert.Equal(0, rc);
            Assert.StartsWith("{", stdout.ToString().TrimStart());
            Assert.Contains(captured, r => r.Stage == "command.chain.detect");
            Assert.Contains(captured, r => r.Properties.TryGetValue("LogSubLevel", out var sub) && Equals(sub, "Success"));
        }
        finally
        {
            Log.RemoveSink(sinkId);
            ResetStaticLogger();
        }
    }
}
