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

/// <summary>Mutable UI and session state for the FPGALoader ANSI TUI.</summary>
public sealed class FpgaTuiState
{
    private const int MaxLogEntries = 500;
    private readonly List<StaticLogRecord> logBuffer = [];
    private readonly Lock logLock = new();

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
    public int SelectedCatalogIndex { get; set; }

    /// <summary>Scroll offset inside the catalog table.</summary>
    public int CatalogScrollOffset { get; set; }

    /// <summary>Minimum level displayed in the Logs tab.</summary>
    public StaticLogLevel LogMinLevel { get; set; } = StaticLogLevel.Trace;

    /// <summary>Scroll offset from bottom of filtered log records.</summary>
    public int LogScrollOffset { get; set; }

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

    /// <summary>Appends a <see cref="StaticLogRecord"/> to the bounded thread-safe TUI ring buffer.</summary>
    public void AppendLog(StaticLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (logLock)
        {
            logBuffer.Add(record);
            if (logBuffer.Count > MaxLogEntries)
                logBuffer.RemoveAt(0);
        }
    }

    /// <summary>Clears captured log records in the TUI viewer.</summary>
    public void ClearLogs()
    {
        lock (logLock)
            logBuffer.Clear();
        LogScrollOffset = 0;
    }

    /// <summary>Returns a thread-safe snapshot of log records filtered by <see cref="LogMinLevel"/>.</summary>
    public StaticLogRecord[] SnapshotLogs()
    {
        lock (logLock)
            return logBuffer.Where(r => r.Level >= LogMinLevel).ToArray();
    }

    /// <summary>Builds an <see cref="AdapterConnectionOptions"/> from the current TUI session settings.</summary>
    public AdapterConnectionOptions BuildConnectionOptions(string? catalogOverlayPath = null) => new(
        BoardId: SelectedBoardId,
        CableId: SelectedCableId,
        PartId: SelectedPartId,
        FrequencyHz: FrequencyHz,
        Simulate: Simulate,
        CatalogOverlayPath: catalogOverlayPath);
}
