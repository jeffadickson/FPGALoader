using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Commands;
using LogForge.StaticLogger;

namespace FpgaLoader.Tui;

/// <summary>Active tab in the interactive FPGALoader TUI.</summary>
public enum TuiTab
{
    /// <summary>Active target summary, JTAG/flash detection, and quick actions.</summary>
    Dashboard = 0,
    /// <summary>Searchable catalog browser across boards, cables, and parts.</summary>
    Catalog = 1,
    /// <summary>Image/offset configuration, RailwayForge dry-run plan, and write execution.</summary>
    Operations = 2,
    /// <summary>Live structured LogForge telemetry inspector.</summary>
    Logs = 3,
}

/// <summary>Active entity table inside the Catalog tab.</summary>
public enum TuiCatalogKind
{
    /// <summary>Development boards catalog.</summary>
    Boards = 0,
    /// <summary>Programmer cables catalog.</summary>
    Cables = 1,
    /// <summary>FPGA/CPLD/PROM parts catalog.</summary>
    Parts = 2,
}

/// <summary>Modal text-entry or confirmation mode in the TUI.</summary>
public enum TuiInputMode
{
    /// <summary>Normal hotkey navigation.</summary>
    Normal = 0,
    /// <summary>Filtering the catalog list via '/'.</summary>
    FilterCatalog = 1,
    /// <summary>Editing the target bitstream/image file path via 'e'.</summary>
    EditImagePath = 2,
    /// <summary>Editing the flash offset (hex or decimal) via 'x'.</summary>
    EditOffset = 3,
    /// <summary>Confirming a mutating SRAM/flash/reset operation before execution.</summary>
    ConfirmWrite = 4,
    /// <summary>Filtering the live LogForge log stream via '/'.</summary>
    FilterLogs = 5,
}

/// <summary>Pending mutating operation awaiting explicit user confirmation in the TUI.</summary>
public enum TuiPendingAction
{
    /// <summary>No pending write action.</summary>
    None = 0,
    /// <summary>Load volatile SRAM (<c>sram.load</c>).</summary>
    LoadSram = 1,
    /// <summary>Write persistent flash (<c>flash.write</c>).</summary>
    WriteFlash = 2,
    /// <summary>Reset device (<c>device.reset</c>).</summary>
    ResetDevice = 3,
}

/// <summary>Atomic immutable view snapshot of log state captured for single-frame rendering.</summary>
public sealed record TuiLogSnapshot(
    StaticLogRecord[] Logs,
    bool LoggingEnabled,
    bool LogPaused,
    StaticLogLevel LogMinLevel,
    string LogSearchFilter,
    int BufferedWhilePausedCount,
    LogForgeOptions? ActiveLogOptions);

/// <summary>Mutable UI and session state for the FPGALoader ANSI TUI.</summary>
public sealed class FpgaTuiState : IDisposable
{
    private const int MaxLogEntries = 500;
    private readonly List<StaticLogRecord> logBuffer = [];
    private readonly List<StaticLogRecord> pausedLogBuffer = [];
    private readonly Lock logLock = new();
    private readonly Lock logTransitionLock = new();
    private int? logSinkId;
    private bool disposed;
    private bool ownsLoggingState;

    /// <summary>Currently active tab.</summary>
    public TuiTab ActiveTab { get; set; } = TuiTab.Dashboard;

    /// <summary>Currently active catalog sub-table.</summary>
    public TuiCatalogKind CatalogKind { get; set; } = TuiCatalogKind.Boards;

    /// <summary>Active input/confirmation mode.</summary>
    public TuiInputMode InputMode { get; set; } = TuiInputMode.Normal;

    /// <summary>Editable text buffer for search, path, or offset prompts.</summary>
    public string InputBuffer { get; set; } = string.Empty;

    /// <summary>Pending write operation when <see cref="InputMode"/> is <see cref="TuiInputMode.ConfirmWrite"/>.</summary>
    public TuiPendingAction PendingAction { get; set; } = TuiPendingAction.None;

    /// <summary>Selected board ID (optional).</summary>
    public string? SelectedBoardId { get; set; } = "tangprimer20k";

    /// <summary>Selected cable ID override (optional).</summary>
    public string? SelectedCableId { get; set; }

    /// <summary>Selected FPGA part ID override (optional).</summary>
    public string? SelectedPartId { get; set; }

    /// <summary>True to run against the simulated behavioral target.</summary>
    public bool Simulate { get; set; } = true;

    /// <summary>Optional clock ceiling override in Hz.</summary>
    public uint? FrequencyHz { get; set; }

    /// <summary>Path to bitstream/image file for operations.</summary>
    public string ImagePath { get; set; } = string.Empty;

    /// <summary>Flash start offset in bytes.</summary>
    public long FlashOffset { get; set; }

    /// <summary>Verify after flash write.</summary>
    public bool VerifyAfterWrite { get; set; } = true;

    /// <summary>Use full-chip bulk erase on flash write.</summary>
    public bool BulkErase { get; set; }

    /// <summary>Validate and compile plan only without mutating hardware.</summary>
    public bool DryRun { get; set; }

    /// <summary>Catalog search filter string.</summary>
    public string CatalogFilter { get; set; } = string.Empty;

    /// <summary>Highlighted row index inside the filtered catalog view.</summary>
    public int SelectedCatalogIndex { get => field; set => field = Math.Max(0, value); }

    /// <summary>Scroll offset inside the catalog table.</summary>
    public int CatalogScrollOffset { get => field; set => field = Math.Max(0, value); }

    /// <summary>True when LogForge telemetry streaming into the TUI is enabled.</summary>
    public bool LoggingEnabled { get; set; }

    /// <summary>Active LogForge host configuration options, if logging was configured.</summary>
    public LogForgeOptions? ActiveLogOptions { get; set; }

    /// <summary>True when live LogForge delivery to the TUI view is paused and buffered.</summary>
    public bool LogPaused { get; set; }

    /// <summary>Live substring filter applied across LogForge messages, stages, loggers, and properties.</summary>
    public string LogSearchFilter { get; set; } = string.Empty;

    /// <summary>True when the inline structured-properties inspector is shown on the Logs tab.</summary>
    public bool ShowLogDetails { get; set; }

    /// <summary>Minimum level displayed in the Logs tab.</summary>
    public StaticLogLevel LogMinLevel { get; set; } = StaticLogLevel.Info;

    /// <summary>Scroll offset from bottom of filtered log records.</summary>
    public int LogScrollOffset { get => field; set => field = Math.Max(0, value); }

    /// <summary>Number of log records buffered while <see cref="LogPaused"/> is true.</summary>
    public int BufferedWhilePausedCount
    {
        get
        {
            lock (logLock)
                return pausedLogBuffer.Count;
        }
    }

    /// <summary>True when an in-process LogForge sink is currently attached to this TUI state.</summary>
    public bool HasAttachedLogSink
    {
        get
        {
            lock (logLock)
                return logSinkId.HasValue;
        }
    }

    /// <summary>Latest JTAG/flash detection result.</summary>
    public DetectResponse? LastDetect { get; set; }

    /// <summary>Latest doctor report.</summary>
    public DoctorReport? LastDoctor { get; set; }

    /// <summary>Latest compiled dry-run programming plan.</summary>
    public ProgrammingPlan? LastPlan { get; set; }

    /// <summary>Latest SRAM receipt.</summary>
    public SramLoadReceipt? LastSramReceipt { get; set; }

    /// <summary>Latest flash write receipt.</summary>
    public FlashWriteReceipt? LastFlashReceipt { get; set; }

    /// <summary>Latest structured command error (including <c>OutcomeUnknown</c>).</summary>
    public CommandError? LastError { get; set; }

    /// <summary>Status message rendered in the bottom bar.</summary>
    public string StatusBanner { get; set; } = "Ready. Press [1-4] tabs, [d] detect, [p] plan, [?] help, [q] quit.";

    /// <summary>Appends a <see cref="StaticLogRecord"/> to the bounded thread-safe TUI ring buffer (or pause buffer).</summary>
    public void AppendLog(StaticLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (logLock)
        {
            var target = LogPaused ? pausedLogBuffer : logBuffer;
            target.Add(record);
            if (target.Count > MaxLogEntries)
                target.RemoveAt(0);
        }
    }

    /// <summary>Clears captured and paused log records in the TUI viewer.</summary>
    public void ClearLogs()
    {
        lock (logLock)
        {
            logBuffer.Clear();
            pausedLogBuffer.Clear();
        }
        LogScrollOffset = 0;
    }

    /// <summary>Returns a thread-safe snapshot of log records filtered by <see cref="LogMinLevel"/> and <see cref="LogSearchFilter"/>.</summary>
    public StaticLogRecord[] SnapshotLogs() => SnapshotViewState().Logs;

    /// <summary>Returns an atomic immutable view snapshot of log buffer and display flags.</summary>
    public TuiLogSnapshot SnapshotViewState()
    {
        lock (logLock)
        {
            string filter = LogSearchFilter.Trim();
            bool hasFilter = !string.IsNullOrEmpty(filter);

            StaticLogRecord[] logs;
            if (logBuffer.Count == 0)
            {
                logs = [];
            }
            else
            {
                var result = new List<StaticLogRecord>(logBuffer.Count);
                foreach (var r in logBuffer)
                {
                    if (r.Level < LogMinLevel)
                        continue;
                    if (hasFilter && !MatchesLogFilter(r, filter))
                        continue;
                    result.Add(r);
                }
                logs = [.. result];
            }

            return new TuiLogSnapshot(
                logs,
                LoggingEnabled,
                LogPaused,
                LogMinLevel,
                LogSearchFilter,
                pausedLogBuffer.Count,
                ActiveLogOptions);
        }
    }

    /// <summary>Attaches or detaches the in-process LogForge sink to match <see cref="LoggingEnabled"/>.</summary>
    public void SyncLogSubscription()
    {
        bool shouldAttach;
        lock (logLock)
            shouldAttach = !disposed && LoggingEnabled && !logSinkId.HasValue;

        if (!LoggingEnabled)
        {
            DetachLogSink();
            return;
        }
        if (!shouldAttach)
            return;

        int id = Log.AddFilteredSink(AppendLog, StaticLogLevel.Trace);
        bool keep = false;
        lock (logLock)
        {
            if (!disposed && LoggingEnabled && !logSinkId.HasValue)
            {
                logSinkId = id;
                keep = true;
            }
        }
        if (!keep)
            Log.RemoveSink(id);
    }

    /// <summary>Detaches the in-process LogForge sink if currently attached.</summary>
    public void DetachLogSink()
    {
        int? idToRemove;
        lock (logLock)
        {
            idToRemove = logSinkId;
            logSinkId = null;
        }
        if (idToRemove is int id)
            Log.RemoveSink(id);
    }

    /// <summary>
    /// Enables or disables live TUI logging, configuring <c>LogForge</c> when turning on and preserving
    /// LogForge's zero-overhead disabled fast path when turning off without external sinks.
    /// </summary>
    public bool SetLoggingEnabled(bool enabled)
    {
        bool result;
        lock (logTransitionLock)
        {
            if (enabled)
            {
                bool configureHost = false;
                LogForgeOptions? activeOpts;
                StaticLogLevel targetLevel;
                lock (logLock)
                {
                    if (disposed)
                        return false;
                    targetLevel = LogMinLevel == StaticLogLevel.Off ? StaticLogLevel.Info : LogMinLevel;
                    LogMinLevel = targetLevel;
                    ownsLoggingState = true;
                    if (ActiveLogOptions is null)
                    {
                        ActiveLogOptions = new LogForgeOptions(MinimumLevel: targetLevel, EnableBacktrace: true);
                        configureHost = true;
                    }
                    activeOpts = ActiveLogOptions;
                    LoggingEnabled = true;
                }

                if (configureHost)
                {
                    LogForgeTelemetry.ConfigureHost(activeOpts!);
                }
                else
                {
                    Log.SetEnabled(true);
                    Log.SetMinimumLevel(targetLevel);
                    if (activeOpts is { EnableBacktrace: true })
                        Log.EnableBacktrace(Math.Max(1, activeOpts.BacktraceCapacity), StaticLogLevel.Debug, autoDumpOnError: true);
                }
                SyncLogSubscription();
                result = true;
            }
            else
            {
                bool hasExternalSinks;
                lock (logLock)
                {
                    LoggingEnabled = false;
                    hasExternalSinks = HasExternalSinks(ActiveLogOptions);
                }
                DetachLogSink();
                if (!hasExternalSinks)
                {
                    Log.DisableBacktrace();
                    Log.SetEnabled(false);
                }
                result = false;
            }
        }
        return result;
    }

    /// <summary>Toggles pause state for the live TUI log buffer, flushing buffered records on resume.</summary>
    public bool ToggleLogPause()
    {
        lock (logLock)
        {
            LogPaused = !LogPaused;
            if (!LogPaused)
            {
                if (pausedLogBuffer.Count > 0)
                {
                    logBuffer.AddRange(pausedLogBuffer);
                    pausedLogBuffer.Clear();
                    if (logBuffer.Count > MaxLogEntries)
                        logBuffer.RemoveRange(0, logBuffer.Count - MaxLogEntries);
                }
                LogScrollOffset = 0;
            }
            return LogPaused;
        }
    }

    /// <summary>Builds an <see cref="AdapterConnectionOptions"/> from the current TUI session settings.</summary>
    public AdapterConnectionOptions BuildConnectionOptions(string? catalogOverlayPath = null) => new(
        BoardId: SelectedBoardId,
        CableId: SelectedCableId,
        PartId: SelectedPartId,
        FrequencyHz: FrequencyHz,
        Simulate: Simulate,
        CatalogOverlayPath: catalogOverlayPath);

    /// <summary>Detaches any attached LogForge sink and restores zero-overhead LogForge state when owned.</summary>
    public void Dispose()
    {
        lock (logTransitionLock)
        {
            bool restoreZeroOverhead;
            lock (logLock)
            {
                if (disposed)
                    return;
                disposed = true;
                restoreZeroOverhead = ownsLoggingState && !HasExternalSinks(ActiveLogOptions);
                LoggingEnabled = false;
            }

            DetachLogSink();
            if (restoreZeroOverhead)
            {
                Log.DisableBacktrace();
                Log.SetEnabled(false);
            }
        }
    }

    private static bool HasExternalSinks(LogForgeOptions? options) =>
        !string.IsNullOrWhiteSpace(options?.FilePath)
        || !string.IsNullOrWhiteSpace(options?.TcpEndpoint)
        || !string.IsNullOrWhiteSpace(options?.UdpEndpoint);

    private static bool MatchesLogFilter(StaticLogRecord r, string filter)
    {
        if (r.Message.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (r.Stage?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || r.Logger.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (r.Exception?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return true;
        }

        foreach (var kv in r.Properties)
        {
            if (kv.Key.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
            if (kv.Value?.ToString()?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
                return true;
        }
        return false;
    }
}
