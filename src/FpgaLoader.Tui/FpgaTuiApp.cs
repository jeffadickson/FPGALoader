using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Tui;

/// <summary>Interactive Truecolor ANSI terminal workbench backed by <see cref="ProgrammerService"/> and <c>LogForge</c>.</summary>
public static class FpgaTuiApp
{
    /// <summary>Runs the interactive TUI event loop on the console until the user quits or cancels.</summary>
    public static async Task RunAsync(
        ProgrammerService service,
        HostAuthorizationPolicy authPolicy,
        FpgaTuiState? initialState = null,
        string? catalogOverlayPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(authPolicy);

        var catalog = HardwareCatalog.Default;
        if (!string.IsNullOrWhiteSpace(catalogOverlayPath) && File.Exists(catalogOverlayPath))
        {
            var overlaid = catalog.WithOverlayJson(await File.ReadAllTextAsync(catalogOverlayPath, cancellationToken).ConfigureAwait(false));
            if (overlaid.IsSuccess) catalog = overlaid.Value!;
        }

        var state = initialState ?? new FpgaTuiState();
        int sinkId = Log.AddFilteredSink(rec => state.AppendLog(rec), StaticLogLevel.Trace);

        bool prevCursorVisible = true;
        if (OperatingSystem.IsWindows())
        {
            try { prevCursorVisible = Console.CursorVisible; } catch { /* redirected */ }
        }

        Console.Write("\x1b[?1049h\x1b[2J\x1b[H");
        try { Console.CursorVisible = false; } catch { /* redirected */ }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int width = SafeWidth();
                int height = SafeHeight();
                var frame = FpgaTuiRenderer.RenderFrame(state, catalog, authPolicy, width, height, useAnsiColors: true);
                DrawFrame(frame.Lines);

                var waitUntil = DateTime.UtcNow.AddMilliseconds(100);
                while (DateTime.UtcNow < waitUntil && !cancellationToken.IsCancellationRequested)
                {
                    if (Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        bool keepRunning = await FpgaTuiController.HandleKeyAsync(
                            key, state, service, catalog, catalogOverlayPath, cancellationToken).ConfigureAwait(false);
                        if (!keepRunning)
                            return;
                        break;
                    }
                    await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Log.RemoveSink(sinkId);
            try { Console.CursorVisible = prevCursorVisible; } catch { /* ignored */ }
            Console.Write("\x1b[?1049l\x1b[0m");
        }
    }

    private static void DrawFrame(string[] lines)
    {
        var sb = new StringBuilder();
        sb.Append("\x1b[H");
        for (int i = 0; i < lines.Length; i++)
        {
            sb.Append(lines[i]);
            sb.Append("\x1b[K");
            if (i < lines.Length - 1)
                sb.Append('\n');
        }
        Console.Write(sb.ToString());
    }

    private static int SafeWidth()
    {
        try { return Math.Max(60, Console.WindowWidth); }
        catch { return 100; }
    }

    private static int SafeHeight()
    {
        try { return Math.Max(16, Console.WindowHeight); }
        catch { return 30; }
    }
}
