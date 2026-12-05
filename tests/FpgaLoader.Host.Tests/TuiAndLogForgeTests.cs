using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using FpgaLoader.Tui;
using LogForge.StaticLogger;

namespace FpgaLoader.Host.Tests;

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
        _ => ConsoleKey.A,
    };

    [Fact]
    public async Task TuiControllerAndRenderer_BrowseCatalog_DetectSimulated_Plan_AndViewLogForgeLogs()
    {
        var svc = new ProgrammerService(HostAuthorizationPolicy.ReadOnlyOnly);
        var state = new FpgaTuiState();
        var catalog = HardwareCatalog.Default;

        LogForgeTelemetry.ConfigureHost(new LogForgeOptions(StaticLogLevel.Trace));
        int sinkId = Log.AddFilteredSink(r => state.AppendLog(r), StaticLogLevel.Trace);
        try
        {
            // Switch to Catalog tab ('2'), search '/', type "arty_a7_35t", press Enter twice (apply filter + select board)
            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('2', ConsoleKey.D2), state, svc, catalog));
            Assert.Equal(TuiTab.Catalog, state.ActiveTab);

            Assert.True(await FpgaTuiController.HandleKeyAsync(Key('/'), state, svc, catalog));
            foreach (char ch in "arty_a7_35t")
                Assert.True(await FpgaTuiController.HandleKeyAsync(Key(ch), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(new('\r', ConsoleKey.Enter, false, false, false), state, svc, catalog));
            Assert.True(await FpgaTuiController.HandleKeyAsync(new('\r', ConsoleKey.Enter, false, false, false), state, svc, catalog));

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
            Log.RemoveSink(sinkId);
            Log.ClearSinks();
        }
    }

    [Fact]
    public async Task LogForgeTelemetry_CapturesCommandsWithoutPollutingJsonStdout()
    {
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
            Log.ClearSinks();
        }
    }
}
