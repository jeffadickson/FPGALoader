using System.Globalization;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Tui;

/// <summary>
/// Input controller handling keystrokes in <see cref="FpgaTuiApp"/> and dispatching every hardware/catalog
/// operation through <see cref="ProgrammerService"/> (FPL-001, FPL-009).
/// </summary>
public static class FpgaTuiController
{
    /// <summary>Processes one keystroke. Returns <see langword="false"/> when the user quits.</summary>
    public static async Task<bool> HandleKeyAsync(
        ConsoleKeyInfo key,
        FpgaTuiState state,
        ProgrammerService service,
        HardwareCatalog catalog,
        string? catalogOverlayPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(catalog);

        if (state.InputMode == TuiInputMode.ConfirmWrite)
            return await HandleConfirmWriteAsync(key, state, service, catalogOverlayPath, cancellationToken).ConfigureAwait(false);

        if (state.InputMode != TuiInputMode.Normal)
            return HandleTextEntry(key, state);

        switch (key.Key)
        {
            case ConsoleKey.D1: state.ActiveTab = TuiTab.Dashboard; return true;
            case ConsoleKey.D2: state.ActiveTab = TuiTab.Catalog; return true;
            case ConsoleKey.D3: state.ActiveTab = TuiTab.Operations; return true;
            case ConsoleKey.D4: state.ActiveTab = TuiTab.Logs; return true;
            case ConsoleKey.Tab:
                state.ActiveTab = (TuiTab)(((int)state.ActiveTab + 1) % 4);
                return true;

            case ConsoleKey.UpArrow:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex = Math.Max(0, state.SelectedCatalogIndex - 1);
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = Math.Min(Math.Max(0, state.SnapshotLogs().Length - 1), state.LogScrollOffset + 1);
                return true;

            case ConsoleKey.DownArrow:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex++;
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = Math.Max(0, state.LogScrollOffset - 1);
                return true;

            case ConsoleKey.PageUp:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex = Math.Max(0, state.SelectedCatalogIndex - 10);
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = Math.Min(Math.Max(0, state.SnapshotLogs().Length - 1), state.LogScrollOffset + 10);
                return true;

            case ConsoleKey.PageDown:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex += 10;
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = Math.Max(0, state.LogScrollOffset - 10);
                return true;

            case ConsoleKey.Home:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex = 0;
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = Math.Max(0, state.SnapshotLogs().Length - 1);
                return true;

            case ConsoleKey.End:
                if (state.ActiveTab == TuiTab.Catalog)
                    state.SelectedCatalogIndex = Math.Max(0, FpgaTuiRenderer.GetFilteredCatalogRows(state, catalog).Count - 1);
                else if (state.ActiveTab == TuiTab.Logs)
                    state.LogScrollOffset = 0;
                return true;

            case ConsoleKey.Enter when state.ActiveTab == TuiTab.Catalog:
                state.LastError = null;
                ApplySelectedCatalogItem(state, catalog);
                return true;

            case ConsoleKey.Enter when state.ActiveTab == TuiTab.Logs:
                if (state.LoggingEnabled || state.SnapshotLogs().Length > 0)
                    state.ShowLogDetails = !state.ShowLogDetails;
                return true;

            case ConsoleKey.Spacebar when state.ActiveTab == TuiTab.Logs && state.LoggingEnabled:
            {
                bool paused = state.ToggleLogPause();
                state.LastError = null;
                state.StatusBanner = paused
                    ? "Log stream PAUSED (incoming records buffered)."
                    : "Log stream RESUMED.";
                return true;
            }
        }

        if ((key.Modifiers & ConsoleModifiers.Alt) != 0)
            return true;

        char ch = char.ToLowerInvariant(key.KeyChar);
        switch (ch)
        {
            case 'q':
                return false;

            case 'm':
                state.Simulate = !state.Simulate;
                state.LastError = null;
                state.StatusBanner = state.Simulate ? "Switched to SIMULATED target mode." : "Switched to LIVE HARDWARE mode.";
                return true;

            case 'b' when state.ActiveTab == TuiTab.Catalog:
                state.CatalogKind = TuiCatalogKind.Boards;
                state.SelectedCatalogIndex = 0;
                state.CatalogScrollOffset = 0;
                return true;

            case 'c' when state.ActiveTab == TuiTab.Catalog:
                state.CatalogKind = TuiCatalogKind.Cables;
                state.SelectedCatalogIndex = 0;
                state.CatalogScrollOffset = 0;
                return true;

            case 'a' when state.ActiveTab == TuiTab.Catalog:
                state.CatalogKind = TuiCatalogKind.Parts;
                state.SelectedCatalogIndex = 0;
                state.CatalogScrollOffset = 0;
                return true;

            case '/':
                if (state.ActiveTab == TuiTab.Logs)
                {
                    state.InputMode = TuiInputMode.FilterLogs;
                    state.InputBuffer = state.LogSearchFilter;
                }
                else
                {
                    state.ActiveTab = TuiTab.Catalog;
                    state.InputMode = TuiInputMode.FilterCatalog;
                    state.InputBuffer = state.CatalogFilter;
                }
                return true;

            case 'g':
            {
                bool nowEnabled = state.SetLoggingEnabled(!state.LoggingEnabled);
                state.LastError = null;
                if (nowEnabled)
                {
                    state.StatusBanner = $"LogForge live logging ENABLED (level={state.LogMinLevel}).";
                }
                else
                {
                    bool hasExternal = !string.IsNullOrWhiteSpace(state.ActiveLogOptions?.FilePath)
                                       || !string.IsNullOrWhiteSpace(state.ActiveLogOptions?.TcpEndpoint)
                                       || !string.IsNullOrWhiteSpace(state.ActiveLogOptions?.UdpEndpoint);
                    state.StatusBanner = hasExternal
                        ? "LogForge TUI logging DISABLED (external sinks remain active)."
                        : "LogForge live logging DISABLED.";
                }
                return true;
            }

            case 'e':
                state.ActiveTab = TuiTab.Operations;
                state.InputMode = TuiInputMode.EditImagePath;
                state.InputBuffer = state.ImagePath;
                return true;

            case 'x':
                state.ActiveTab = TuiTab.Operations;
                state.InputMode = TuiInputMode.EditOffset;
                state.InputBuffer = $"0x{state.FlashOffset:X}";
                return true;

            case 'v':
                state.VerifyAfterWrite = !state.VerifyAfterWrite;
                state.LastError = null;
                state.StatusBanner = $"Flash verify = {state.VerifyAfterWrite}";
                return true;

            case 'k':
                state.BulkErase = !state.BulkErase;
                state.LastError = null;
                state.StatusBanner = $"Flash bulk-erase = {state.BulkErase}";
                return true;

            case 'y':
                state.DryRun = !state.DryRun;
                state.LastError = null;
                state.StatusBanner = $"Dry-run only = {state.DryRun}";
                return true;

            case 'l' when state.ActiveTab == TuiTab.Logs:
                state.LogMinLevel = state.LogMinLevel switch
                {
                    StaticLogLevel.Trace => StaticLogLevel.Debug,
                    StaticLogLevel.Debug => StaticLogLevel.Info,
                    StaticLogLevel.Info => StaticLogLevel.Warn,
                    StaticLogLevel.Warn => StaticLogLevel.Error,
                    _ => StaticLogLevel.Trace,
                };
                if (state.LoggingEnabled)
                    Log.SetMinimumLevel(state.LogMinLevel);
                state.LastError = null;
                state.StatusBanner = $"Log minimum level set to {state.LogMinLevel}.";
                return true;

            case 'b' when state.ActiveTab == TuiTab.Logs:
                if (state.LoggingEnabled)
                {
                    int count = Log.DumpBacktrace();
                    state.LastError = null;
                    state.StatusBanner = $"Dumped {count} LogForge backtrace record(s).";
                }
                else
                {
                    state.StatusBanner = "Logging is disabled. Press [g] to enable LogForge logging.";
                }
                return true;

            case 'u' when state.ActiveTab == TuiTab.Logs:
                state.ClearLogs();
                state.LastError = null;
                state.StatusBanner = "Cleared TUI log buffer.";
                return true;

            case 'd':
                await RunDetectAsync(state, service, catalogOverlayPath, cancellationToken).ConfigureAwait(false);
                return true;

            case 'o':
                await RunDoctorAsync(state, service, catalogOverlayPath, cancellationToken).ConfigureAwait(false);
                return true;

            case 'p':
                await RunPlanAsync(state, service, catalogOverlayPath, preferFlash: key.KeyChar == 'P', cancellationToken).ConfigureAwait(false);
                return true;

            case '?':
                state.LastError = null;
                state.StatusBanner = "Keys: [1-4] tabs  [d] detect  [o] doctor  [p] sram plan  [P] flash plan  [e] image  [x] offset  [g] logs  [m] sim  [q] quit";
                return true;

            case 's':
                state.PendingAction = TuiPendingAction.LoadSram;
                state.InputMode = TuiInputMode.ConfirmWrite;
                return true;

            case 'f':
                state.PendingAction = TuiPendingAction.WriteFlash;
                state.InputMode = TuiInputMode.ConfirmWrite;
                return true;

            case 'r':
                state.PendingAction = TuiPendingAction.ResetDevice;
                state.InputMode = TuiInputMode.ConfirmWrite;
                return true;
        }

        return true;
    }

    private static bool HandleTextEntry(ConsoleKeyInfo key, FpgaTuiState state)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            state.InputMode = TuiInputMode.Normal;
            state.InputBuffer = string.Empty;
            return true;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (state.InputBuffer.Length > 0)
                state.InputBuffer = state.InputBuffer[..^1];
            if (state.InputMode == TuiInputMode.FilterCatalog)
            {
                state.CatalogFilter = state.InputBuffer;
                state.SelectedCatalogIndex = 0;
            }
            else if (state.InputMode == TuiInputMode.FilterLogs)
            {
                state.LogSearchFilter = state.InputBuffer;
                state.LogScrollOffset = 0;
            }
            return true;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            if (state.InputMode == TuiInputMode.FilterCatalog)
            {
                state.CatalogFilter = state.InputBuffer.Trim();
                state.SelectedCatalogIndex = 0;
                state.LastError = null;
                state.StatusBanner = $"Catalog filter: '{state.CatalogFilter}'";
            }
            else if (state.InputMode == TuiInputMode.FilterLogs)
            {
                state.LogSearchFilter = state.InputBuffer.Trim();
                state.LogScrollOffset = 0;
                state.LastError = null;
                state.StatusBanner = $"Log filter: '{state.LogSearchFilter}'";
            }
            else if (state.InputMode == TuiInputMode.EditImagePath)
            {
                state.ImagePath = state.InputBuffer.Trim();
                state.LastError = null;
                state.StatusBanner = $"Image path set to '{state.ImagePath}'";
            }
            else if (state.InputMode == TuiInputMode.EditOffset)
            {
                string raw = state.InputBuffer.Trim();
                bool ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? long.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long val)
                    : long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
                if (ok && val >= 0)
                {
                    state.FlashOffset = val;
                    state.LastError = null;
                    state.StatusBanner = $"Flash offset set to 0x{val:X}";
                }
                else
                {
                    state.LastError = CommandError.Validation("invalid_offset", $"Invalid offset '{raw}'.");
                }
            }
            state.InputMode = TuiInputMode.Normal;
            state.InputBuffer = string.Empty;
            return true;
        }

        if ((key.Modifiers & ConsoleModifiers.Alt) == 0 && !char.IsControl(key.KeyChar))
        {
            state.InputBuffer += key.KeyChar;
            if (state.InputMode == TuiInputMode.FilterCatalog)
            {
                state.CatalogFilter = state.InputBuffer;
                state.SelectedCatalogIndex = 0;
            }
            else if (state.InputMode == TuiInputMode.FilterLogs)
            {
                state.LogSearchFilter = state.InputBuffer;
                state.LogScrollOffset = 0;
            }
        }
        return true;
    }

    private static async Task<bool> HandleConfirmWriteAsync(
        ConsoleKeyInfo key,
        FpgaTuiState state,
        ProgrammerService service,
        string? catalogOverlayPath,
        CancellationToken ct)
    {
        char ch = char.ToLowerInvariant(key.KeyChar);
        if (key.Key == ConsoleKey.Escape || ch == 'n')
        {
            state.PendingAction = TuiPendingAction.None;
            state.InputMode = TuiInputMode.Normal;
            state.LastError = null;
            state.StatusBanner = "Write operation cancelled.";
            return true;
        }
        if (key.Key != ConsoleKey.Enter && ch != 'y')
            return true;

        var action = state.PendingAction;
        state.PendingAction = TuiPendingAction.None;
        state.InputMode = TuiInputMode.Normal;
        var conn = state.BuildConnectionOptions(catalogOverlayPath);

        switch (action)
        {
            case TuiPendingAction.LoadSram:
                var sram = await service.Registry.ExecuteAsync<SramLoadRequest, SramLoadReceipt>(
                    "sram.load", new(conn, state.ImagePath, DryRun: state.DryRun), ct).ConfigureAwait(false);
                if (sram.IsSuccess)
                {
                    state.LastError = null;
                    state.LastSramReceipt = sram.Value;
                    state.StatusBanner = $"SRAM loaded: {sram.Value!.PartId} (IDCODE=0x{sram.Value.IdCode:X8}, verified={sram.Value.Verified})";
                }
                else
                {
                    state.LastError = sram.Error;
                }
                break;

            case TuiPendingAction.WriteFlash:
                var flash = await service.Registry.ExecuteAsync<FlashWriteRequest, FlashWriteReceipt>(
                    "flash.write", new(conn, state.ImagePath, Offset: state.FlashOffset, Verify: state.VerifyAfterWrite,
                        BulkErase: state.BulkErase, DryRun: state.DryRun), ct).ConfigureAwait(false);
                if (flash.IsSuccess)
                {
                    state.LastError = null;
                    state.LastFlashReceipt = flash.Value;
                    state.StatusBanner = $"Flash wrote {flash.Value!.BytesWritten} bytes @ 0x{flash.Value.Offset:X} (verified={flash.Value.Verified})";
                }
                else
                {
                    state.LastError = flash.Error;
                }
                break;

            case TuiPendingAction.ResetDevice:
                var rst = await service.Registry.ExecuteAsync<AdapterConnectionOptions, Unit>(
                    "device.reset", conn, ct).ConfigureAwait(false);
                if (rst.IsSuccess)
                {
                    state.LastError = null;
                    state.StatusBanner = "Device reset pulse completed.";
                }
                else
                {
                    state.LastError = rst.Error;
                }
                break;
        }

        return true;
    }

    private static void ApplySelectedCatalogItem(FpgaTuiState state, HardwareCatalog catalog)
    {
        var items = FpgaTuiRenderer.GetFilteredCatalogRows(state, catalog);
        if (items.Count == 0) return;
        int idx = Math.Clamp(state.SelectedCatalogIndex, 0, items.Count - 1);
        string id = items[idx].Id;
        switch (state.CatalogKind)
        {
            case TuiCatalogKind.Boards:
                state.SelectedBoardId = id;
                state.SelectedPartId = null;
                state.SelectedCableId = null;
                state.StatusBanner = $"Selected board '{id}'.";
                break;
            case TuiCatalogKind.Cables:
                state.SelectedCableId = id;
                state.StatusBanner = $"Selected cable '{id}'.";
                break;
            case TuiCatalogKind.Parts:
                state.SelectedPartId = id;
                state.StatusBanner = $"Selected part '{id}'.";
                break;
        }
        state.ActiveTab = TuiTab.Dashboard;
    }

    private static async Task RunDetectAsync(FpgaTuiState state, ProgrammerService service, string? overlay, CancellationToken ct)
    {
        var res = await service.Registry.ExecuteAsync<DetectRequest, DetectResponse>(
            "chain.detect", new(state.BuildConnectionOptions(overlay), IncludeFlash: true), ct).ConfigureAwait(false);
        if (res.IsSuccess)
        {
            state.LastError = null;
            state.LastDetect = res.Value;
            state.StatusBanner = $"Detected {res.Value!.Taps.Count} TAP(s); Flash={(res.Value.Flash is not null ? res.Value.Flash.ModelName : "none")}";
        }
        else
        {
            state.LastError = res.Error;
        }
    }

    private static async Task RunDoctorAsync(FpgaTuiState state, ProgrammerService service, string? overlay, CancellationToken ct)
    {
        var res = await service.Registry.ExecuteAsync<AdapterConnectionOptions, DoctorReport>(
            "doctor.check", state.BuildConnectionOptions(overlay), ct).ConfigureAwait(false);
        if (res.IsSuccess)
        {
            state.LastError = null;
            state.LastDoctor = res.Value;
            state.StatusBanner = res.Value!.Summary;
        }
        else
        {
            state.LastError = res.Error;
        }
    }

    private static async Task RunPlanAsync(FpgaTuiState state, ProgrammerService service, string? overlay, bool preferFlash, CancellationToken ct)
    {
        string op = string.IsNullOrWhiteSpace(state.ImagePath)
            ? "chain.detect"
            : (preferFlash || state.FlashOffset > 0 || state.BulkErase ? "flash.write" : "sram.load");
        var res = await service.Registry.ExecuteAsync<PlanCompileRequest, ProgrammingPlan>(
            "plan.compile", new(op, state.BuildConnectionOptions(overlay), string.IsNullOrWhiteSpace(state.ImagePath) ? null : state.ImagePath,
                FlashOffset: state.FlashOffset, BulkErase: state.BulkErase, Verify: state.VerifyAfterWrite), ct).ConfigureAwait(false);
        if (res.IsSuccess)
        {
            state.LastError = null;
            state.LastPlan = res.Value;
            state.StatusBanner = res.Value!.Summary;
        }
        else
        {
            state.LastError = res.Error;
        }
    }
}
