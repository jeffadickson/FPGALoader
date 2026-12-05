using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Tui;

/// <summary>Interactive Truecolor ANSI terminal workbench backed by <see cref="ProgrammerService"/> and <c>LogForge</c>.</summary>
public static class FpgaTuiApp
{
    /// <summary>Runs the interactive TUI event loop on the console until the user quits or cancels. Returns <see langword="false"/> if stdin is redirected.</summary>
    public static async Task<bool> RunAsync(
        ProgrammerService service,
        HostAuthorizationPolicy authPolicy,
        FpgaTuiState? initialState = null,
        string? catalogOverlayPath = null,
        TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(authPolicy);
        stderr ??= Console.Error;

        bool ownsState = initialState is null;
        var state = initialState ?? new FpgaTuiState();

        var catalog = HardwareCatalog.Default;
        if (!string.IsNullOrWhiteSpace(catalogOverlayPath))
        {
            if (!File.Exists(catalogOverlayPath))
            {
                state.LastError = CommandError.Validation("overlay_not_found",
                    $"Catalog overlay file '{catalogOverlayPath}' does not exist.");
            }
            else
            {
                var overlaid = catalog.WithOverlayJson(await File.ReadAllTextAsync(catalogOverlayPath, cancellationToken).ConfigureAwait(false));
                if (overlaid.IsSuccess)
                    catalog = overlaid.Value!;
                else
                    state.LastError = overlaid.Error!;
            }
        }

        if (Console.IsInputRedirected)
        {
            if (ownsState)
                state.Dispose();
            await stderr.WriteLineAsync("TUI requires an interactive console input stream (stdin cannot be redirected).").ConfigureAwait(false);
            return false;
        }

        state.SyncLogSubscription();

        bool prevCursorVisible = true;
        if (OperatingSystem.IsWindows())
        {
            try { prevCursorVisible = Console.CursorVisible; } catch { /* redirected */ }
        }

        Console.Write("\x1b[?1049h\x1b[2J\x1b[H");
        try { Console.CursorVisible = false; } catch { /* redirected */ }

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<bool>? pendingKeyTask = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (pendingKeyTask is { IsCompleted: true })
                {
                    state.IsBusy = false;
                    bool keepRunning = await pendingKeyTask.ConfigureAwait(false);
                    pendingKeyTask = null;
                    if (!keepRunning)
                        return true;
                }

                int width = SafeWidth();
                int height = SafeHeight();
                var frame = FpgaTuiRenderer.RenderFrame(state, catalog, authPolicy, width, height, useAnsiColors: true);
                DrawFrame(frame.Lines);

                var waitUntil = DateTime.UtcNow.AddMilliseconds(100);
                while (DateTime.UtcNow < waitUntil && !cancellationToken.IsCancellationRequested)
                {
                    if (pendingKeyTask is { IsCompleted: true })
                        break;

                    if (pendingKeyTask is null)
                    {
                        bool hasKey;
                        try { hasKey = Console.KeyAvailable; }
                        catch (InvalidOperationException) { hasKey = false; }

                        if (hasKey)
                        {
                            var key = Console.ReadKey(intercept: true);
                            pendingKeyTask = FpgaTuiController.HandleKeyAsync(
                                key, state, service, catalog, catalogOverlayPath, opCts.Token);
                            state.IsBusy = !pendingKeyTask.IsCompleted;
                            if (pendingKeyTask.IsCompleted)
                                break;
                        }
                    }

                    await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean exit on Ctrl+C / host cancellation
        }
        finally
        {
            try { await opCts.CancelAsync().ConfigureAwait(false); } catch { /* ignored */ }
            if (pendingKeyTask is not null)
            {
                try { await pendingKeyTask.ConfigureAwait(false); }
                catch { /* ignored on shutdown */ }
            }
            state.IsBusy = false;
            if (ownsState)
                state.Dispose();
            else
                state.DetachLogSink();
            try { Console.CursorVisible = prevCursorVisible; } catch { /* ignored */ }
            Console.Write("\x1b[?1049l\x1b[0m");
        }
        return true;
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
        try { return Math.Max(20, Console.WindowWidth); }
        catch { return 100; }
    }

    private static int SafeHeight()
    {
        try { return Math.Max(12, Console.WindowHeight); }
        catch { return 30; }
    }
}
