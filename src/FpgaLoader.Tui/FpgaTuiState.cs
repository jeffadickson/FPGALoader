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

/// <summary>Atomic immutable snapshot of UI state and command results for a single render frame.</summary>
public sealed record TuiRenderSnapshot(
    TuiTab ActiveTab,
    TuiCatalogKind CatalogKind,
    string CatalogFilter,
    int SelectedCatalogIndex,
    int CatalogScrollOffset,
    bool ShowLogDetails,
    TuiInputMode InputMode,
    string InputBuffer,
    TuiPendingAction PendingAction,
    string? SelectedBoardId,
    string? SelectedCableId,
    string? SelectedPartId,
    bool Simulate,
    uint? FrequencyHz,
    string ImagePath,
    long FlashOffset,
    bool VerifyAfterWrite,
    bool BulkErase,
    bool DryRun,
    bool IsBusy,
    DetectResponse? LastDetect,
    DoctorReport? LastDoctor,
    ProgrammingPlan? LastPlan,
    SramLoadReceipt? LastSramReceipt,
    FlashWriteReceipt? LastFlashReceipt,
    CommandError? LastError,
    string StatusBanner);

/// <summary>Mutable UI and session state for the FPGALoader ANSI TUI.</summary>
public sealed class FpgaTuiState : IDisposable
{
    internal const int MaxLogEntries = 500;
    private readonly List<StaticLogRecord> logBuffer = [];
    private readonly List<StaticLogRecord> pausedLogBuffer = [];
    private readonly Lock logLock = new();
    private readonly Lock logTransitionLock = new();
    private readonly Lock stateLock = new();
    private int? logSinkId;
    private bool disposed;
    private bool ownsLoggingState;

    /// <summary>Currently active tab.</summary>
    public TuiTab ActiveTab
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = TuiTab.Dashboard;

    /// <summary>Currently active catalog sub-table.</summary>
    public TuiCatalogKind CatalogKind
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = TuiCatalogKind.Boards;

    /// <summary>Active input/confirmation mode.</summary>
    public TuiInputMode InputMode
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = TuiInputMode.Normal;

    /// <summary>Editable text buffer for search, path, or offset prompts.</summary>
    public string InputBuffer
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value ?? string.Empty; }
    } = string.Empty;

    /// <summary>Pending write operation when <see cref="InputMode"/> is <see cref="TuiInputMode.ConfirmWrite"/>.</summary>
    public TuiPendingAction PendingAction
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = TuiPendingAction.None;

    /// <summary>Selected board ID (optional).</summary>
    public string? SelectedBoardId
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = "tangprimer20k";

    /// <summary>Selected cable ID override (optional).</summary>
    public string? SelectedCableId
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Selected FPGA part ID override (optional).</summary>
    public string? SelectedPartId
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>True to run against the simulated behavioral target.</summary>
    public bool Simulate
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = true;

    /// <summary>Optional clock ceiling override in Hz.</summary>
    public uint? FrequencyHz
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional USB vendor ID override.</summary>
    public ushort? VendorId
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional USB product ID override.</summary>
    public ushort? ProductId
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional USB bus number filter.</summary>
    public byte? BusNumber
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional USB device address filter.</summary>
    public byte? DeviceAddress
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional USB serial selector.</summary>
    public string? Serial
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional FTDI interface channel (A/B/C/D).</summary>
    public string? InterfaceChannel
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional legacy libftdi shared library override path.</summary>
    public string? LegacyLibFtdiPath
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional zero-based chain TAP index counted from TDO.</summary>
    public int? IndexChain
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional neighbor TAP declarations (&lt;idcode,irlen[,name]&gt;).</summary>
    public IReadOnlyList<string>? MiscDevices
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional JSONL logical JTAG trace file path.</summary>
    public string? TracePath
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>True when connecting via Xilinx Virtual Cable TCP.</summary>
    public bool UseXvc
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional remote XVC/RBB host IP.</summary>
    public string? RemoteIp
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Optional remote XVC/RBB TCP port.</summary>
    public int? RemotePort
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>True while an asynchronous controller operation is in flight.</summary>
    public bool IsBusy
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Path to bitstream/image file for operations.</summary>
    public string ImagePath
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value ?? string.Empty; }
    } = string.Empty;

    /// <summary>Flash start offset in bytes.</summary>
    public long FlashOffset
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Verify after flash write.</summary>
    public bool VerifyAfterWrite
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    } = true;

    /// <summary>Use full-chip bulk erase on flash write.</summary>
    public bool BulkErase
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Validate and compile plan only without mutating hardware.</summary>
    public bool DryRun
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Catalog search filter string.</summary>
    public string CatalogFilter
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value ?? string.Empty; }
    } = string.Empty;

    /// <summary>Highlighted row index inside the filtered catalog view.</summary>
    public int SelectedCatalogIndex
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = Math.Max(0, value); }
    }

    /// <summary>Scroll offset inside the catalog table.</summary>
    public int CatalogScrollOffset
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = Math.Max(0, value); }
    }

    /// <summary>True when LogForge telemetry streaming into the TUI is enabled.</summary>
    public bool LoggingEnabled
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value; }
    }

    /// <summary>Active LogForge host configuration options, if logging was configured.</summary>
    public LogForgeOptions? ActiveLogOptions
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value; }
    }

    /// <summary>True when live LogForge delivery to the TUI view is paused and buffered.</summary>
    public bool LogPaused
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value; }
    }

    /// <summary>Live substring filter applied across LogForge messages, stages, loggers, and properties.</summary>
    public string LogSearchFilter
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value ?? string.Empty; }
    } = string.Empty;

    /// <summary>True when the inline structured-properties inspector is shown on the Logs tab.</summary>
    public bool ShowLogDetails
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value; }
    }

    /// <summary>Minimum level displayed in the Logs tab.</summary>
    public StaticLogLevel LogMinLevel
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = value; }
    } = StaticLogLevel.Info;

    /// <summary>Scroll offset from bottom of filtered log records.</summary>
    public int LogScrollOffset
    {
        get { lock (logLock) return field; }
        set { lock (logLock) field = Math.Max(0, value); }
    }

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
    public DetectResponse? LastDetect
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Latest doctor report.</summary>
    public DoctorReport? LastDoctor
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Latest compiled dry-run programming plan.</summary>
    public ProgrammingPlan? LastPlan
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Latest SRAM receipt.</summary>
    public SramLoadReceipt? LastSramReceipt
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Latest flash write receipt.</summary>
    public FlashWriteReceipt? LastFlashReceipt
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Latest structured command error (including <c>OutcomeUnknown</c>).</summary>
    public CommandError? LastError
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value; }
    }

    /// <summary>Status message rendered in the bottom bar.</summary>
    public string StatusBanner
    {
        get { lock (stateLock) return field; }
        set { lock (stateLock) field = value ?? string.Empty; }
    } = "Ready. Press [1-4] tabs, [d] detect, [p] plan, [?] help, [q] quit.";

    /// <summary>Returns an atomic immutable snapshot of UI fields and command results for a single render frame.</summary>
    public TuiRenderSnapshot SnapshotRenderState()
    {
        bool showDetails = ShowLogDetails;
        lock (stateLock)
        {
            return new TuiRenderSnapshot(
                ActiveTab,
                CatalogKind,
                CatalogFilter,
                SelectedCatalogIndex,
                CatalogScrollOffset,
                showDetails,
                InputMode,
                InputBuffer,
                PendingAction,
                SelectedBoardId,
                SelectedCableId,
                SelectedPartId,
                Simulate,
                FrequencyHz,
                ImagePath,
                FlashOffset,
                VerifyAfterWrite,
                BulkErase,
                DryRun,
                IsBusy,
                LastDetect,
                LastDoctor,
                LastPlan,
                LastSramReceipt,
                LastFlashReceipt,
                LastError,
                StatusBanner);
        }
    }

    /// <summary>Appends a <see cref="StaticLogRecord"/> to the bounded thread-safe TUI ring buffer (or pause buffer).</summary>
    public void AppendLog(StaticLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (logLock)
        {
            if (disposed)
                return;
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
        lock (logTransitionLock)
        {
            bool shouldAttach;
            bool enabled;
            lock (logLock)
            {
                enabled = !disposed && LoggingEnabled;
                shouldAttach = enabled && !logSinkId.HasValue;
            }

            if (!enabled)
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
    public AdapterConnectionOptions BuildConnectionOptions(string? catalogOverlayPath = null)
    {
        lock (stateLock)
        {
            return new AdapterConnectionOptions(
                BoardId: SelectedBoardId,
                CableId: SelectedCableId,
                PartId: SelectedPartId,
                FrequencyHz: FrequencyHz,
                VendorId: VendorId,
                ProductId: ProductId,
                Serial: Serial,
                InterfaceChannel: InterfaceChannel,
                BusNumber: BusNumber,
                DeviceAddress: DeviceAddress,
                IndexChain: IndexChain,
                MiscDevices: MiscDevices,
                LegacyLibFtdiPath: LegacyLibFtdiPath,
                RemoteIp: RemoteIp,
                RemotePort: RemotePort,
                UseXvc: UseXvc,
                Simulate: Simulate,
                TracePath: TracePath,
                CatalogOverlayPath: catalogOverlayPath);
        }
    }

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
