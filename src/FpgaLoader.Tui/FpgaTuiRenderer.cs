using System.Text;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Catalog;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Tui;

/// <summary>Rendered fixed-size frame produced by <see cref="FpgaTuiRenderer"/>.</summary>
public sealed record TuiRenderFrame(string[] Lines);

/// <summary>
/// Pure deterministic Truecolor ANSI TUI frame renderer (zero direct Console I/O for full headless testability).
/// </summary>
public static class FpgaTuiRenderer
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Dim = "\x1b[2m";
    private const string Cyan = "\x1b[38;2;56;189;248m";
    private const string Green = "\x1b[38;2;74;222;128m";
    private const string Yellow = "\x1b[38;2;250;204;21m";
    private const string Red = "\x1b[38;2;248;113;113m";
    private const string Magenta = "\x1b[38;2;192;132;252m";
    private const string Gray = "\x1b[38;2;148;163;184m";
    private const string HeaderBg = "\x1b[48;2;15;23;42m\x1b[38;2;248;250;252m";

    /// <summary>Renders one complete terminal frame of dimensions <paramref name="width"/> x <paramref name="height"/>.</summary>
    public static TuiRenderFrame RenderFrame(
        FpgaTuiState state,
        HardwareCatalog catalog,
        HostAuthorizationPolicy authPolicy,
        int width,
        int height,
        bool useAnsiColors = true,
        string title = "FPGALoader")
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(authPolicy);

        int w = Math.Max(20, width);
        int h = Math.Max(12, height);
        var lines = new List<string>(h);

        string C(string code, string text) => useAnsiColors ? $"{code}{text}{Reset}" : text;

        // Line 0: Header bar
        var logView = state.SnapshotViewState();
        var logSnapshot = logView.Logs;
        int pausedCount = logView.BufferedWhilePausedCount;
        string modeBadgePlain = state.Simulate ? "[SIM]" : "[HW]";
        string modeBadge = state.Simulate ? C(Cyan, "[SIM]") : C(Yellow, "[HW]");
        string logBadgePlain = logView.LoggingEnabled
            ? $"[LOG:{logView.LogMinLevel}]{(logView.LogPaused ? $" [PAUSED +{pausedCount}]" : string.Empty)}"
            : "[LOG:off]";
        string logBadge = logView.LoggingEnabled
            ? $"{C(Cyan, $"[LOG:{logView.LogMinLevel}]")}{(logView.LogPaused ? " " + C(Bold + Yellow, $"[PAUSED +{pausedCount}]") : string.Empty)}"
            : C(Gray, "[LOG:off]");
        string authBadges = $"{(authPolicy.AllowVolatileWrite ? C(Green, "[SRAM]") : C(Gray, "[sram-ro]"))} " +
                            $"{(authPolicy.AllowPersistentWrite ? C(Green, "[FLASH]") : C(Gray, "[flash-ro]"))} " +
                            $"{(authPolicy.AllowRawJtag ? C(Green, "[RAW]") : C(Gray, "[raw-ro]"))}";
        string authBadgesPlain = $"{(authPolicy.AllowVolatileWrite ? "[SRAM]" : "[sram-ro]")} " +
                                 $"{(authPolicy.AllowPersistentWrite ? "[FLASH]" : "[flash-ro]")} " +
                                 $"{(authPolicy.AllowRawJtag ? "[RAW]" : "[raw-ro]")}";
        string headerPlain = $" {title} | Board:{state.SelectedBoardId ?? "-"} | Cable:{state.SelectedCableId ?? "auto"} | Part:{state.SelectedPartId ?? "auto"} ";
        string headerRight = $"{modeBadge} {logBadge} {authBadges}";
        string headerRightPlain = $"{modeBadgePlain} {logBadgePlain} {authBadgesPlain}";
        int leftMax = Math.Max(8, w - headerRightPlain.Length - 1);
        string headerLine = useAnsiColors
            ? (w >= headerRightPlain.Length + 10
                ? $"{HeaderBg}{Bold}{PadTruncate(headerPlain, leftMax)}{Reset} {headerRight}"
                : C(HeaderBg + Bold, PadTruncate($"{headerPlain}{headerRightPlain}", w)))
            : PadTruncate($"{headerPlain} {headerRightPlain}", w);
        lines.Add(headerLine);

        // Line 1: Tab bar
        string TabLabel(TuiTab tab, string num, string name)
        {
            string label = $" {num}:{name} ";
            return state.ActiveTab == tab ? C(Bold + Cyan, $"[{label.Trim()}]") : C(Gray, label);
        }
        string logsTabSuffix = !logView.LoggingEnabled
            ? (logSnapshot.Length > 0 ? $"off:{logSnapshot.Length}" : "off")
            : (logView.LogPaused && pausedCount > 0 ? $"{logSnapshot.Length}+{pausedCount}" : $"{logSnapshot.Length}");
        string tabLinePlain = $"1:Dashboard  2:Catalog({catalog.ListBoards().Count}/{catalog.ListCables().Count}/{catalog.ListParts().Count})  3:Operations  4:Logs({logsTabSuffix})";
        lines.Add(w < tabLinePlain.Length + 8
            ? C(Cyan, PadTruncate(tabLinePlain, w))
            : $"{TabLabel(TuiTab.Dashboard, "1", "Dashboard")}  {TabLabel(TuiTab.Catalog, "2", $"Catalog({catalog.ListBoards().Count}/{catalog.ListCables().Count}/{catalog.ListParts().Count})")}  {TabLabel(TuiTab.Operations, "3", "Operations")}  {TabLabel(TuiTab.Logs, "4", $"Logs({logsTabSuffix})")}");
        lines.Add(C(Dim, new string('-', w)));

        // Reserve 3 header/divider + 3 footer/divider lines = 6 chrome lines so total rendered lines == h
        int bodyHeight = Math.Max(4, h - 6);
        var body = state.ActiveTab switch
        {
            TuiTab.Dashboard => RenderDashboard(state, catalog, bodyHeight, w, C),
            TuiTab.Catalog => RenderCatalog(state, catalog, bodyHeight, w, C),
            TuiTab.Operations => RenderOperations(state, bodyHeight, w, C),
            TuiTab.Logs => RenderLogs(state, logView, bodyHeight, w, C),
            _ => []
        };

        for (int i = 0; i < bodyHeight; i++)
            lines.Add(i < body.Count ? body[i] : string.Empty);

        // Bottom 2 lines
        lines.Add(C(Dim, new string('-', w)));
        string statusPlain = state.LastError is { OutcomeUnknown: true } unk
            ? $"OUTCOME UNKNOWN [{unk.Code}]: {unk.Recovery?.Guidance ?? unk.Message}"
            : state.LastError is not null
                ? $"ERROR [{state.LastError.Code}] ({state.LastError.Phase}): {state.LastError.Message}"
                : state.StatusBanner;
        string statusColor = state.LastError is { OutcomeUnknown: true }
            ? Red + Bold
            : state.LastError is not null ? Red : Green;
        lines.Add(C(statusColor, PadTruncate(statusPlain, w)));

        string promptPlain = state.InputMode switch
        {
            TuiInputMode.FilterCatalog => $"Filter > {state.InputBuffer}_   (Enter apply, Esc cancel)",
            TuiInputMode.FilterLogs => $"Log Filter > {state.InputBuffer}_   (Enter apply, Esc cancel)",
            TuiInputMode.EditImagePath => $"Image Path > {state.InputBuffer}_   (Enter apply, Esc cancel)",
            TuiInputMode.EditOffset => $"Flash Offset (dec or 0xHEX) > {state.InputBuffer}_   (Enter apply, Esc cancel)",
            TuiInputMode.ConfirmWrite => $"Confirm {state.PendingAction} on {(state.Simulate ? "SIMULATED" : "HARDWARE")} target? Press [y/Enter] to execute, [n/Esc] to cancel",
            _ => "[1-4/Tab] Tabs  [d] Detect  [o] Doctor  [p/P] Plan  [g] Log  [m] Sim/HW  [s] SRAM  [f] Flash  [r] Reset  [?] Help  [q] Quit"
        };
        string promptColor = state.InputMode == TuiInputMode.ConfirmWrite
            ? Red + Bold
            : state.InputMode != TuiInputMode.Normal ? Yellow : Gray;
        lines.Add(C(promptColor, PadTruncate(promptPlain, w)));

        return new TuiRenderFrame(lines.ToArray());
    }

    private static List<string> RenderDashboard(FpgaTuiState state, HardwareCatalog catalog, int maxRows, int w, Func<string, string, string> c)
    {
        var rows = new List<string>(maxRows);
        var board = state.SelectedBoardId is not null ? catalog.FindBoard(state.SelectedBoardId) : null;
        var partId = state.SelectedPartId ?? board?.PartId;
        var part = partId is not null ? catalog.FindPart(partId) : null;
        var cableId = state.SelectedCableId ?? board?.CableId ?? (state.Simulate ? "simulated" : "ft2232");
        var cable = catalog.FindCable(cableId);

        rows.Add(c(Bold + Cyan, PadTruncate("Active Target Configuration", w)));
        rows.Add(PadTruncate($"  Board   : {board?.Id ?? "(none)"} — {board?.DisplayName ?? "manual cable/part"} [{board?.Qualification.ToString() ?? "-"}]", w));
        rows.Add(PadTruncate($"  Part    : {part?.Id ?? board?.FpgaPartPackage ?? "(auto-detect)"} | Family: {part?.Family ?? "-"} | IDCODE: {(part is not null ? $"0x{part.IdCode:X8}" : "-")}", w));
        rows.Add(PadTruncate($"  Cable   : {cable?.Id ?? cableId} ({cable?.DriverKind ?? "-"}) | Clock: {state.FrequencyHz ?? board?.DefaultClockHz ?? cable?.DefaultClockHz ?? 6000000} Hz", w));
        rows.Add(PadTruncate($"  Image   : {(string.IsNullOrWhiteSpace(state.ImagePath) ? "(none set — press [3] then [e])" : state.ImagePath)}", w));
        rows.Add(string.Empty);

        rows.Add(c(Bold + Cyan, PadTruncate("Last Detection / Hardware Probe", w)));
        if (state.LastDetect is not null)
        {
            for (int i = 0; i < state.LastDetect.Taps.Count; i++)
            {
                var tap = state.LastDetect.Taps[i];
                string match = i < state.LastDetect.MatchedParts.Count ? state.LastDetect.MatchedParts[i] : "unknown";
                string tapLine = $"  TAP[{tap.Index}] : {(tap.IdCode.HasValue ? $"0x{tap.IdCode.Value:X8}" : "BYPASS")} -> {match}";
                rows.Add(c(Green, PadTruncate(tapLine, w)));
            }
            if (state.LastDetect.Flash is { } fl)
                rows.Add(PadTruncate($"  Flash  : {fl.VendorName} {fl.ModelName} ({fl.SizeBytes / 1024} KiB, SFDP={fl.SfdpDiscovered}, SR=0x{fl.StatusRegister:X2})", w));
        }
        else if (state.LastDoctor is not null)
        {
            rows.Add(PadTruncate($"  Doctor : {state.LastDoctor.Summary}", w));
        }
        else
        {
            rows.Add(c(Gray, PadTruncate("  No probe run yet. Press [d] to detect JTAG chain & flash or [o] for doctor.", w)));
        }

        if (state.LastPlan is not null && rows.Count < maxRows - 1)
        {
            rows.Add(string.Empty);
            rows.Add(c(Bold + Magenta, PadTruncate("Last Compiled RailwayForge Plan", w)));
            rows.Add(PadTruncate($"  {state.LastPlan.Summary}", w));
        }

        return rows.Take(maxRows).ToList();
    }

    private static List<string> RenderCatalog(FpgaTuiState state, HardwareCatalog catalog, int maxRows, int w, Func<string, string, string> c)
    {
        var rows = new List<string>(maxRows);
        string subBarPlain = $"View: [b]Boards  [c]Cables  [a]Parts  | Filter: '{(string.IsNullOrEmpty(state.CatalogFilter) ? "*" : state.CatalogFilter)}'  ([/] filter, [Enter] select, [Up/Down] move)";
        string subBar = w < subBarPlain.Length
            ? c(Cyan, PadTruncate(subBarPlain, w))
            : $"View: {(state.CatalogKind == TuiCatalogKind.Boards ? c(Bold + Cyan, "[b]Boards") : "[b]Boards")}  " +
              $"{(state.CatalogKind == TuiCatalogKind.Cables ? c(Bold + Cyan, "[c]Cables") : "[c]Cables")}  " +
              $"{(state.CatalogKind == TuiCatalogKind.Parts ? c(Bold + Cyan, "[a]Parts") : "[a]Parts")}  " +
              $"| Filter: '{(string.IsNullOrEmpty(state.CatalogFilter) ? "*" : state.CatalogFilter)}'  ([/] filter, [Enter] select, [Up/Down] move)";
        rows.Add(subBar);

        var items = GetFilteredCatalogRows(state, catalog);
        int listHeight = Math.Max(1, maxRows - 1);
        if (items.Count == 0)
        {
            rows.Add(c(Yellow, PadTruncate("  No catalog items match the current filter.", w)));
            return rows;
        }

        state.SelectedCatalogIndex = Math.Clamp(state.SelectedCatalogIndex, 0, items.Count - 1);
        if (state.SelectedCatalogIndex < state.CatalogScrollOffset)
            state.CatalogScrollOffset = state.SelectedCatalogIndex;
        if (state.SelectedCatalogIndex >= state.CatalogScrollOffset + listHeight)
            state.CatalogScrollOffset = state.SelectedCatalogIndex - listHeight + 1;

        for (int i = 0; i < listHeight && state.CatalogScrollOffset + i < items.Count; i++)
        {
            int idx = state.CatalogScrollOffset + i;
            string line = PadTruncate(items[idx].Line, w - 3);
            rows.Add(idx == state.SelectedCatalogIndex ? c(Bold + Cyan, $"> {line}") : $"  {line}");
        }
        return rows;
    }

    /// <summary>Returns filtered catalog display rows for selection and rendering.</summary>
    public static IReadOnlyList<(string Id, string Line)> GetFilteredCatalogRows(FpgaTuiState state, HardwareCatalog catalog)
    {
        string f = state.CatalogFilter.Trim();
        bool Match(string? text) => string.IsNullOrEmpty(f) || (text?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false);

        return state.CatalogKind switch
        {
            TuiCatalogKind.Boards => catalog.ListBoards()
                .Where(b => Match(b.Id) || Match(b.DisplayName) || Match(b.PartId) || Match(b.CableId) || Match(b.FpgaPartPackage))
                .Select(b => (b.Id, $"{b.Id,-24} | Part:{b.PartId ?? b.FpgaPartPackage ?? "auto",-18} | Cable:{b.CableId ?? "-",-18} | {b.FlashMode,-10} | {b.Qualification}"))
                .ToArray(),
            TuiCatalogKind.Cables => catalog.ListCables()
                .Where(cb => Match(cb.Id) || Match(cb.DriverKind) || Match(cb.DisplayName))
                .Select(cb => (cb.Id, $"{cb.Id,-24} | Driver:{cb.DriverKind,-14} | VID:PID={(cb.VendorId.HasValue ? $"{cb.VendorId:X4}:{cb.ProductId:X4}" : "-"),-9} | {cb.Qualification}"))
                .ToArray(),
            TuiCatalogKind.Parts => catalog.ListParts()
                .Where(p => Match(p.Id) || Match(p.Family) || Match(p.Model) || Match($"0x{p.IdCode:X8}"))
                .Select(p => (p.Id, $"{p.Id,-24} | {p.Family,-15} | ID=0x{p.IdCode:X8} | IR={p.IrWidth,-2} | {p.Qualification}"))
                .ToArray(),
            _ => []
        };
    }

    private static List<string> RenderOperations(FpgaTuiState state, int maxRows, int w, Func<string, string, string> c)
    {
        var rows = new List<string>(maxRows)
        {
            c(Bold + Cyan, PadTruncate("Operation Parameters & RailwayForge Preflight", w)),
            PadTruncate($"  [e] Image Path : {(string.IsNullOrWhiteSpace(state.ImagePath) ? "(not set)" : state.ImagePath)}", w),
            PadTruncate($"  [x] Flash Offs : 0x{state.FlashOffset:X} ({state.FlashOffset} bytes)", w),
            PadTruncate($"  [v] Verify     : {state.VerifyAfterWrite}   [k] Bulk Erase: {state.BulkErase}   [y] Dry-Run Only: {state.DryRun}", w),
            PadTruncate("  [p] Compile Plan   [P] Flash Plan   [s] Load SRAM   [f] Write Flash   [r] Reset", w),
            string.Empty,
        };

        if (state.LastPlan is not null)
        {
            rows.Add(c(Bold + Magenta, PadTruncate("Compiled Plan:", w)));
            rows.Add(PadTruncate($"  Operation : {state.LastPlan.Operation} (Tier: {state.LastPlan.RequiredTier})", w));
            rows.Add(PadTruncate($"  Adapter   : {state.LastPlan.AdapterKey}", w));
            rows.Add(PadTruncate($"  Target    : {state.LastPlan.Part?.Id ?? state.LastPlan.Board?.FpgaPartPackage ?? "auto"} @ {state.LastPlan.EffectiveClockHz} Hz ({state.LastPlan.Qualification})", w));
            if (state.LastPlan.PayloadBytes.HasValue)
                rows.Add(PadTruncate($"  Payload   : {state.LastPlan.ImageFormatName}, {state.LastPlan.PayloadBytes} bytes, SHA-256 {state.LastPlan.PayloadSha256?[..Math.Min(16, state.LastPlan.PayloadSha256.Length)]}...", w));
        }

        if (state.LastSramReceipt is not null && rows.Count < maxRows - 2)
        {
            rows.Add(c(Green, PadTruncate($"Last SRAM Load: part={state.LastSramReceipt.PartId}, IDCODE=0x{state.LastSramReceipt.IdCode:X8}, verified={state.LastSramReceipt.Verified}", w)));
        }
        if (state.LastFlashReceipt is not null && rows.Count < maxRows - 1)
        {
            rows.Add(c(Green, PadTruncate($"Last Flash Write: {state.LastFlashReceipt.BytesWritten} bytes @ 0x{state.LastFlashReceipt.Offset:X}, verified={state.LastFlashReceipt.Verified}", w)));
        }

        return rows.Take(maxRows).ToList();
    }

    private static List<string> RenderLogs(FpgaTuiState state, TuiLogSnapshot logView, int maxRows, int w, Func<string, string, string> c)
    {
        var logs = logView.Logs;
        var rows = new List<string>(maxRows);
        if (!logView.LoggingEnabled)
        {
            rows.Add(c(Yellow + Bold, PadTruncate("LogForge Logging: DISABLED (zero-overhead fast path active)", w)));
            rows.Add(PadTruncate($"  Press [g] to enable live TUI logging (minimum level: {logView.LogMinLevel})", w));
            rows.Add(c(Gray, PadTruncate("  CLI flags: --enable-logging | --log-level <trace|debug|info|warn|error>", w)));
            rows.Add(c(Gray, PadTruncate("             --log-file <path> | --log-tcp <host:port> | --log-udp <host:port> | --log-filter <spec>", w)));
            if (logs.Length > 0 && rows.Count < maxRows)
            {
                rows.Add(string.Empty);
                if (rows.Count < maxRows)
                    rows.Add(c(Dim, PadTruncate($"  Buffered historical records: {logs.Length} ([u] clear)", w)));
                _ = AppendLogLines(rows, state, logs, maxRows - rows.Count, w, c, showFocusMarker: false);
            }
            return rows.Take(maxRows).ToList();
        }

        string filterLabel = string.IsNullOrEmpty(logView.LogSearchFilter) ? "*" : logView.LogSearchFilter;
        string pausedText = logView.LogPaused ? $" | PAUSED (+{logView.BufferedWhilePausedCount} buffered)" : string.Empty;
        string headerText = $"LogForge Live Stream | Level: {logView.LogMinLevel} | Filter: '{filterLabel}' | Total: {logs.Length}{pausedText}";
        rows.Add(c(Cyan, PadTruncate(headerText, w)));

        string sinksSummary = FormatExternalSinksSummary(logView.ActiveLogOptions);
        string hotkeyRow = "[g] Off  [Space] Pause  [/] Search  [l] Level  [b] Backtrace  [Enter] Details  [u] Clear";
        if (!string.IsNullOrEmpty(sinksSummary))
            hotkeyRow += $" | Sinks: {sinksSummary}";
        rows.Add(c(Gray, PadTruncate(hotkeyRow, w)));

        bool showDetails = state.ShowLogDetails && logs.Length > 0 && maxRows >= 6;
        int listHeight = Math.Max(1, maxRows - 2 - (showDetails ? 3 : 0));
        int focusedIdx = AppendLogLines(rows, state, logs, listHeight, w, c, showFocusMarker: showDetails);

        if (showDetails && focusedIdx >= 0 && focusedIdx < logs.Length)
        {
            var rec = logs[focusedIdx];
            rows.Add(c(Dim, new string('-', w)));
            string elapsed = rec.ElapsedMs.HasValue ? $"{rec.ElapsedMs.Value:F2}ms" : "-";
            rows.Add(c(Bold + Cyan, PadTruncate($"Details | Logger={rec.Logger} | Stage={rec.Stage ?? "-"} | Elapsed={elapsed}", w)));

            var detailParts = new List<string>();
            foreach (var kv in rec.Properties)
                detailParts.Add($"{kv.Key}={kv.Value ?? "null"}");
            if (!string.IsNullOrWhiteSpace(rec.Exception))
                detailParts.Add($"Exception={rec.Exception}");
            string detailText = detailParts.Count > 0 ? string.Join(", ", detailParts) : "(no structured properties)";
            rows.Add(c(Gray, PadTruncate($"  {detailText}", w)));
        }

        return rows.Take(maxRows).ToList();
    }

    private static int AppendLogLines(
        List<string> rows,
        FpgaTuiState state,
        StaticLogRecord[] logs,
        int listHeight,
        int w,
        Func<string, string, string> c,
        bool showFocusMarker)
    {
        if (listHeight <= 0 || logs.Length == 0)
            return -1;

        int maxScroll = Math.Max(0, logs.Length - listHeight);
        state.LogScrollOffset = Math.Clamp(state.LogScrollOffset, 0, maxScroll);
        int start = Math.Max(0, logs.Length - listHeight - state.LogScrollOffset);
        int focusedIdx = Math.Clamp(logs.Length - 1 - state.LogScrollOffset, 0, logs.Length - 1);

        for (int i = start; i < Math.Min(logs.Length, start + listHeight); i++)
        {
            var rec = logs[i];
            string color = rec.Level switch
            {
                StaticLogLevel.Trace => Gray,
                StaticLogLevel.Debug => Cyan,
                StaticLogLevel.Info => Green,
                StaticLogLevel.Warn => Yellow,
                StaticLogLevel.Error or StaticLogLevel.Fatal => Red,
                _ => Reset
            };
            string prefix = showFocusMarker ? (i == focusedIdx ? "> " : "  ") : string.Empty;
            string stage = rec.Stage is not null ? $"[{rec.Stage}] " : string.Empty;
            string elapsed = rec.ElapsedMs.HasValue ? $" ({rec.ElapsedMs.Value:F1}ms)" : string.Empty;
            string msg = $"{prefix}{rec.TimestampUtc:HH:mm:ss.fff} {rec.Level,-5} {stage}{rec.Message}{elapsed}";
            rows.Add(c(i == focusedIdx && showFocusMarker ? Bold + color : color, PadTruncate(msg, w)));
        }
        return focusedIdx;
    }

    private static string FormatExternalSinksSummary(LogForgeOptions? options)
    {
        if (options is null) return string.Empty;
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(options.FilePath)) parts.Add($"file:{Path.GetFileName(options.FilePath)}");
        if (!string.IsNullOrWhiteSpace(options.TcpEndpoint)) parts.Add($"tcp:{options.TcpEndpoint}");
        if (!string.IsNullOrWhiteSpace(options.UdpEndpoint)) parts.Add($"udp:{options.UdpEndpoint}");
        if (!string.IsNullOrWhiteSpace(options.FilterSpec)) parts.Add($"filter:{options.FilterSpec}");
        return string.Join(" ", parts);
    }

    private static string PadTruncate(string text, int maxLen)
    {
        if (maxLen <= 0) return string.Empty;
        if (text.Length > maxLen) return text[..maxLen];
        return text;
    }
}
