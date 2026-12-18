using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

[assembly: InternalsVisibleTo("FpgaLoader.Core.Tests")]

namespace FpgaLoader.Catalog;

/// <summary>Optional runtime JSON overlay adding or overriding cables, parts, boards, and flash quirks (FPL-003).</summary>
public sealed class CatalogOverlayDocument
{
    /// <summary>Additional or overriding cable definitions.</summary>
    public List<CatalogCableJson>? Cables { get; init; }

    /// <summary>Additional or overriding FPGA part definitions.</summary>
    public List<CatalogPartJson>? Parts { get; init; }

    /// <summary>Additional or overriding board definitions.</summary>
    public List<CatalogBoardJson>? Boards { get; init; }

    /// <summary>Additional or overriding SPI flash quirks.</summary>
    public List<CatalogFlashQuirkJson>? FlashQuirks { get; init; }
}

/// <summary>JSON DTO for a cable catalog entry.</summary>
public sealed record CatalogCableJson(
    string Id,
    string DisplayName,
    string DriverKind,
    string? VendorId,
    string? ProductId,
    string? DefaultInterface,
    uint DefaultClockHz,
    uint MaxClockHz,
    bool SupportsJtag,
    bool SupportsSpi,
    bool SupportsDfu,
    string? DefaultPins,
    string Qualification,
    string? MpsseLowVal = null,
    string? MpsseLowDir = null,
    string? MpsseHighVal = null,
    string? MpsseHighDir = null);

/// <summary>JSON DTO for an FPGA part catalog entry.</summary>
public sealed record CatalogPartJson(
    string Id,
    string DisplayName,
    string Family,
    string IdCode,
    string IdCodeMask,
    int IrWidth,
    string[] Capabilities,
    string? DefaultBridgeName,
    string Qualification,
    string? Manufacturer = null,
    string? Model = null);

/// <summary>JSON DTO for a development board catalog entry.</summary>
public sealed record CatalogBoardJson(
    string Id,
    string DisplayName,
    string? PartId,
    string? CableId,
    string? CableInterface,
    uint? DefaultClockHz,
    string? FlashMode,
    bool HasExternalFlash,
    string Qualification,
    string? FpgaPartPackage = null,
    string? Manufacturer = null,
    string Mode = "jtag",
    string FlashType = "spi",
    ushort ResetPin = 0,
    ushort DonePin = 0,
    ushort OePin = 0,
    string? DfuVid = null,
    string? DfuPid = null,
    short? DfuAltSetting = null);

/// <summary>JSON DTO for an SPI flash quirk catalog entry.</summary>
public sealed record CatalogFlashQuirkJson(
    string ManufacturerId,
    string? MemoryTypeAndCapacity,
    string VendorName,
    string? ModelName,
    long? OverrideSizeBytes,
    int? PageSizeBytes,
    int? SectorSizeBytes,
    bool RequiresGlobalBlockUnlock,
    bool Supports4ByteAddressing,
    byte? QuadEnableMode);

/// <summary>
/// Immutable declarative hardware catalog built from embedded JSON definitions and optional runtime overlays (FPL-003).
/// </summary>
public sealed class HardwareCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Lazy<HardwareCatalog> DefaultInstance = new(LoadDefaultInternal);

    private readonly FrozenDictionary<string, CableDescriptor> cables;
    private readonly FrozenDictionary<string, PartDescriptor> parts;
    private readonly FrozenDictionary<string, BoardDescriptor> boards;
    private readonly CableDescriptor[] sortedCables;
    private readonly PartDescriptor[] sortedParts;
    private readonly BoardDescriptor[] sortedBoards;
    private readonly FrozenDictionary<(ushort Vid, ushort Pid), CableDescriptor[]> usbIdMap;
    private readonly IReadOnlyList<FlashQuirkDescriptor> flashQuirks;

    internal HardwareCatalog(
        IEnumerable<CableDescriptor> cables,
        IEnumerable<PartDescriptor> parts,
        IEnumerable<BoardDescriptor> boards,
        IEnumerable<FlashQuirkDescriptor> flashQuirks)
    {
        this.cables = cables.ToFrozenDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        this.parts = parts.ToFrozenDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        this.boards = boards.ToFrozenDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        sortedCables = this.cables.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        sortedParts = this.parts.Values.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        sortedBoards = this.boards.Values.OrderBy(b => b.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        usbIdMap = sortedCables
            .Where(c => c.VendorId.HasValue && c.ProductId.HasValue)
            .GroupBy(c => (c.VendorId!.Value, c.ProductId!.Value))
            .ToFrozenDictionary(g => g.Key, g => g.ToArray());
        this.flashQuirks = flashQuirks.ToArray();
    }

    private HardwareCatalog(
        FrozenDictionary<string, CableDescriptor> cables,
        CableDescriptor[] sortedCables,
        FrozenDictionary<(ushort Vid, ushort Pid), CableDescriptor[]> usbIdMap,
        FrozenDictionary<string, PartDescriptor> parts,
        PartDescriptor[] sortedParts,
        FrozenDictionary<string, BoardDescriptor> boards,
        BoardDescriptor[] sortedBoards,
        IReadOnlyList<FlashQuirkDescriptor> flashQuirks)
    {
        this.cables = cables;
        this.sortedCables = sortedCables;
        this.usbIdMap = usbIdMap;
        this.parts = parts;
        this.sortedParts = sortedParts;
        this.boards = boards;
        this.sortedBoards = sortedBoards;
        this.flashQuirks = flashQuirks;
    }

    /// <summary>Gets the shared default immutable catalog loaded from embedded JSON resources.</summary>
    public static HardwareCatalog Default => DefaultInstance.Value;

    /// <summary>Returns all cables sorted deterministically by ID.</summary>
    public IReadOnlyList<CableDescriptor> ListCables() => sortedCables;

    /// <summary>Returns all FPGA parts sorted deterministically by ID.</summary>
    public IReadOnlyList<PartDescriptor> ListParts() => sortedParts;

    /// <summary>Returns all development boards sorted deterministically by ID.</summary>
    public IReadOnlyList<BoardDescriptor> ListBoards() => sortedBoards;

    /// <summary>Returns all flash quirk descriptors.</summary>
    public IReadOnlyList<FlashQuirkDescriptor> ListFlashQuirks() => flashQuirks;

    /// <summary>Finds a cable by ID (case-insensitive).</summary>
    public CableDescriptor? FindCable(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : cables.GetValueOrDefault(id.Trim());

    /// <summary>Finds an FPGA part by ID (case-insensitive).</summary>
    public PartDescriptor? FindPart(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : parts.GetValueOrDefault(id.Trim());

    /// <summary>Finds a development board by ID (case-insensitive).</summary>
    public BoardDescriptor? FindBoard(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : boards.GetValueOrDefault(id.Trim());

    /// <summary>Matches the most specific catalog part whose exact or masked IDCODE matches <paramref name="idCode"/>.</summary>
    public PartDescriptor? MatchPartByIdCode(uint idCode)
    {
        PartDescriptor? exactBest = null;
        PartDescriptor? maskedBest = null;
        int bestMaskBits = -1;

        foreach (var part in sortedParts)
        {
            if (part.IdCodeMask == 0)
                continue;
            if (part.IdCode == idCode)
            {
                if (exactBest is null || string.CompareOrdinal(part.Id, exactBest.Id) < 0)
                    exactBest = part;
                continue;
            }

            if ((idCode & part.IdCodeMask) == (part.IdCode & part.IdCodeMask))
            {
                int maskBits = BitOperations.PopCount(part.IdCodeMask);
                if (maskBits > bestMaskBits ||
                    (maskBits == bestMaskBits && maskedBest is not null && string.CompareOrdinal(part.Id, maskedBest.Id) < 0))
                {
                    maskedBest = part;
                    bestMaskBits = maskBits;
                }
            }
        }

        return exactBest ?? maskedBest;
    }

    /// <summary>Finds the best-matching part for a full package identifier (e.g. <c>xc7a35tcsg324</c>).</summary>
    public PartDescriptor? FindPartByPackageOrModel(string? partOrPackage)
    {
        if (string.IsNullOrWhiteSpace(partOrPackage))
            return null;
        string trimmed = partOrPackage.Trim();
        if (parts.TryGetValue(trimmed, out var direct))
            return direct;

        PartDescriptor? best = null;
        int bestLen = 0;
        foreach (var part in sortedParts)
        {
            string key = part.Model ?? part.Id;
            if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase) &&
                (key.Length > bestLen || (key.Length == bestLen && best is not null && string.CompareOrdinal(part.Id, best.Id) < 0)))
            {
                best = part;
                bestLen = key.Length;
            }
        }
        return best;
    }

    /// <summary>Matches all cables matching a USB VID/PID pair.</summary>
    public IReadOnlyList<CableDescriptor> FindCablesByUsbId(ushort vid, ushort pid) =>
        usbIdMap.GetValueOrDefault((vid, pid)) ?? [];

    /// <summary>Finds the most specific SPI flash quirk matching JEDEC manufacturer and type/capacity bytes.</summary>
    public FlashQuirkDescriptor? FindFlashQuirk(byte manufacturerId, ushort memoryTypeAndCapacity)
    {
        FlashQuirkDescriptor? wildcard = null;
        foreach (var quirk in flashQuirks)
        {
            if (quirk.ManufacturerId != manufacturerId)
                continue;
            if (quirk.MemoryTypeAndCapacity == memoryTypeAndCapacity)
                return quirk;
            if (quirk.MemoryTypeAndCapacity is null)
                wildcard ??= quirk;
        }
        return wildcard;
    }

    /// <summary>
    /// Accumulates all referential-integrity violations across cables, parts, and boards using
    /// <see cref="ValidationBag{TError}"/> (FPL-003).
    /// </summary>
    public Result<IReadOnlyList<CommandError>> ValidateAllIntegrity()
    {
        var bag = new ValidationBag<CommandError>();

        foreach (var cable in cables.Values)
        {
            bag.Check(!string.IsNullOrWhiteSpace(cable.Id) && !string.IsNullOrWhiteSpace(cable.DriverKind),
                cable.Id, static id => CommandError.Validation("invalid_cable", $"Cable '{id}' is missing required fields."));
            bag.Check(cable.DefaultClockHz <= cable.MaxClockHz && cable.MaxClockHz > 0,
                cable.Id, static id => CommandError.Validation("invalid_cable_clock", $"Cable '{id}' has invalid clock bounds."));
        }

        foreach (var part in parts.Values)
        {
            bag.Check(!string.IsNullOrWhiteSpace(part.Id) && part.IrWidth is >= 2 and <= 64,
                part, static p => CommandError.Validation("invalid_part", $"Part '{p.Id}' has invalid IR width {p.IrWidth}."));
        }

        foreach (var board in boards.Values)
        {
            if (!string.IsNullOrWhiteSpace(board.PartId))
            {
                bag.Check(parts.ContainsKey(board.PartId),
                    board, static b => CommandError.Validation("missing_board_part",
                        $"Board '{b.Id}' references unknown part '{b.PartId}'."));
            }
            if (!string.IsNullOrWhiteSpace(board.CableId))
            {
                bag.Check(cables.ContainsKey(board.CableId),
                    board, static b => CommandError.Validation("missing_board_cable",
                        $"Board '{b.Id}' references unknown cable '{b.CableId}'."));
            }
        }

        foreach (var quirk in flashQuirks)
        {
            bag.Check(quirk.OverrideSizeBytes is null or > 0,
                quirk.VendorName, static v => CommandError.Validation("invalid_flash_quirk", $"Flash quirk '{v}' has non-positive OverrideSizeBytes."));
            bag.Check(quirk.PageSizeBytes is null or (>= 16 and <= 65536),
                quirk.VendorName, static v => CommandError.Validation("invalid_flash_quirk", $"Flash quirk '{v}' PageSizeBytes must be between 16 and 65536."));
            bag.Check(quirk.SectorSizeBytes is null or >= 256,
                quirk.VendorName, static v => CommandError.Validation("invalid_flash_quirk", $"Flash quirk '{v}' SectorSizeBytes must be >= 256."));
            bag.Check(quirk.OverrideSizeBytes is null || quirk.SectorSizeBytes is null || quirk.OverrideSizeBytes.Value >= quirk.SectorSizeBytes.Value,
                quirk.VendorName, static v => CommandError.Validation("invalid_flash_quirk", $"Flash quirk '{v}' OverrideSizeBytes must be >= SectorSizeBytes."));
        }

        return bag.Build();
    }

    /// <summary>Validates referential integrity across boards, parts, and cables (FPL-003).</summary>
    public CommandResult<Unit> ValidateReferentialIntegrity() =>
        ValidateAllIntegrity().Match(
            () => CommandResult<Unit>.Ok(Unit.Value),
            errors => CommandResult<Unit>.Fail(errors[0]));

    /// <summary>Applies a runtime JSON overlay document and validates referential integrity.</summary>
    public CommandResult<HardwareCatalog> WithOverlayJson(string overlayJson)
    {
        if (string.IsNullOrWhiteSpace(overlayJson))
            return CommandResult<HardwareCatalog>.Fail(CommandError.Validation("empty_overlay", "Catalog overlay JSON must not be empty."));

        CatalogOverlayDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<CatalogOverlayDocument>(overlayJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            return CommandResult<HardwareCatalog>.Fail(CommandError.Validation("invalid_overlay_json", $"Malformed catalog overlay JSON: {ex.Message}"));
        }

        if (doc is null)
            return CommandResult<HardwareCatalog>.Fail(CommandError.Validation("invalid_overlay_json", "Catalog overlay deserialized to null."));

        try
        {
            FrozenDictionary<string, CableDescriptor> nextCables = cables;
            CableDescriptor[] nextSortedCables = sortedCables;
            FrozenDictionary<(ushort Vid, ushort Pid), CableDescriptor[]> nextUsbIdMap = usbIdMap;
            if (doc.Cables is { Count: > 0 })
            {
                var cableMap = cables.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var seenCables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in doc.Cables)
                {
                    if (c is null)
                        throw new FormatException("Catalog overlay contains a null cable entry.");
                    var mapped = MapCable(c);
                    if (!seenCables.Add(mapped.Id))
                        throw new FormatException($"Duplicate cable ID '{mapped.Id}' inside overlay.");
                    cableMap[mapped.Id] = mapped;
                }
                nextCables = cableMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
                nextSortedCables = nextCables.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToArray();
                nextUsbIdMap = nextSortedCables
                    .Where(c => c.VendorId.HasValue && c.ProductId.HasValue)
                    .GroupBy(c => (c.VendorId!.Value, c.ProductId!.Value))
                    .ToFrozenDictionary(g => g.Key, g => g.ToArray());
            }

            FrozenDictionary<string, PartDescriptor> nextParts = parts;
            PartDescriptor[] nextSortedParts = sortedParts;
            if (doc.Parts is { Count: > 0 })
            {
                var partMap = parts.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var seenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in doc.Parts)
                {
                    if (p is null)
                        throw new FormatException("Catalog overlay contains a null part entry.");
                    var mapped = MapPart(p);
                    if (!seenParts.Add(mapped.Id))
                        throw new FormatException($"Duplicate part ID '{mapped.Id}' inside overlay.");
                    partMap[mapped.Id] = mapped;
                }
                nextParts = partMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
                nextSortedParts = nextParts.Values.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            }

            FrozenDictionary<string, BoardDescriptor> nextBoards = boards;
            BoardDescriptor[] nextSortedBoards = sortedBoards;
            if (doc.Boards is { Count: > 0 })
            {
                var boardMap = boards.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var seenBoards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var b in doc.Boards)
                {
                    if (b is null)
                        throw new FormatException("Catalog overlay contains a null board entry.");
                    var mapped = MapBoard(b);
                    if (!seenBoards.Add(mapped.Id))
                        throw new FormatException($"Duplicate board ID '{mapped.Id}' inside overlay.");
                    boardMap[mapped.Id] = mapped;
                }
                nextBoards = boardMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
                nextSortedBoards = nextBoards.Values.OrderBy(b => b.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            }

            IReadOnlyList<FlashQuirkDescriptor> nextQuirks = flashQuirks;
            if (doc.FlashQuirks is { Count: > 0 })
            {
                var quirks = new List<FlashQuirkDescriptor>(doc.FlashQuirks.Count + flashQuirks.Count);
                foreach (var q in doc.FlashQuirks)
                {
                    if (q is null)
                        throw new FormatException("Catalog overlay contains a null flashQuirk entry.");
                    quirks.Add(MapQuirk(q));
                }
                quirks.AddRange(flashQuirks);
                nextQuirks = quirks;
            }

            var merged = new HardwareCatalog(
                nextCables, nextSortedCables, nextUsbIdMap,
                nextParts, nextSortedParts,
                nextBoards, nextSortedBoards,
                nextQuirks);
            return merged.ValidateReferentialIntegrity().Map(_ => merged);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return CommandResult<HardwareCatalog>.Fail(CommandError.Validation("invalid_overlay_entry", ex.Message));
        }
    }

    private static HardwareCatalog LoadDefaultInternal()
    {
        var assembly = typeof(HardwareCatalog).Assembly;
        var cablesJson = ReadEmbeddedJson<List<CatalogCableJson>>(assembly, "cables.json");
        var partsJson = ReadEmbeddedJson<List<CatalogPartJson>>(assembly, "parts.json");
        var boardsJson = ReadEmbeddedJson<List<CatalogBoardJson>>(assembly, "boards.json");
        var quirksJson = ReadEmbeddedJson<List<CatalogFlashQuirkJson>>(assembly, "flash-quirks.json");

        var catalog = new HardwareCatalog(
            cablesJson.Select(MapCable),
            partsJson.Select(MapPart),
            boardsJson.Select(MapBoard),
            quirksJson.Select(MapQuirk));

        var validation = catalog.ValidateReferentialIntegrity();
        if (validation.IsFailure)
            throw new InvalidOperationException($"Embedded hardware catalog failed integrity check: {validation.Error!.Message}");
        return catalog;
    }

    private static T ReadEmbeddedJson<T>(Assembly assembly, string fileName)
    {
        string? resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
            throw new InvalidOperationException($"Missing embedded catalog resource '{fileName}'.");

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        return JsonSerializer.Deserialize<T>(stream, JsonOptions)
            ?? throw new InvalidOperationException($"Catalog resource '{fileName}' deserialized to null.");
    }

    private static CableDescriptor MapCable(CatalogCableJson dto) => new(
        Id: RequireNonEmpty(dto.Id, "cable.id"),
        DisplayName: RequireNonEmpty(dto.DisplayName, "cable.displayName"),
        DriverKind: RequireNonEmpty(dto.DriverKind, "cable.driverKind"),
        VendorId: ParseOptionalHexU16(dto.VendorId),
        ProductId: ParseOptionalHexU16(dto.ProductId),
        DefaultInterface: dto.DefaultInterface,
        DefaultClockHz: dto.DefaultClockHz,
        MaxClockHz: dto.MaxClockHz,
        SupportsJtag: dto.SupportsJtag,
        SupportsSpi: dto.SupportsSpi,
        SupportsDfu: dto.SupportsDfu,
        DefaultPins: dto.DefaultPins,
        Qualification: ParseQualification(dto.Qualification, "cable.qualification"),
        MpsseLowVal: ParseOptionalHexU8(dto.MpsseLowVal),
        MpsseLowDir: ParseOptionalHexU8(dto.MpsseLowDir),
        MpsseHighVal: ParseOptionalHexU8(dto.MpsseHighVal),
        MpsseHighDir: ParseOptionalHexU8(dto.MpsseHighDir));

    private static PartDescriptor MapPart(CatalogPartJson dto)
    {
        var caps = DeviceCapabilities.None;
        foreach (string cap in dto.Capabilities ?? [])
            caps |= ParseCapability(cap);

        return new PartDescriptor(
            Id: RequireNonEmpty(dto.Id, "part.id"),
            DisplayName: RequireNonEmpty(dto.DisplayName, "part.displayName"),
            Family: RequireNonEmpty(dto.Family, "part.family"),
            IdCode: ParseHexU32(dto.IdCode),
            IdCodeMask: ParseHexU32(dto.IdCodeMask),
            IrWidth: dto.IrWidth,
            Capabilities: caps,
            DefaultBridgeName: dto.DefaultBridgeName,
            Qualification: ParseQualification(dto.Qualification, "part.qualification"),
            Manufacturer: dto.Manufacturer,
            Model: dto.Model);
    }

    private static BoardDescriptor MapBoard(CatalogBoardJson dto) => new(
        Id: RequireNonEmpty(dto.Id, "board.id"),
        DisplayName: RequireNonEmpty(dto.DisplayName, "board.displayName"),
        PartId: string.IsNullOrWhiteSpace(dto.PartId) ? null : dto.PartId.Trim(),
        CableId: string.IsNullOrWhiteSpace(dto.CableId) ? null : dto.CableId.Trim(),
        CableInterface: dto.CableInterface,
        DefaultClockHz: dto.DefaultClockHz,
        FlashMode: dto.FlashMode,
        HasExternalFlash: dto.HasExternalFlash,
        Qualification: ParseQualification(dto.Qualification, "board.qualification"),
        FpgaPartPackage: dto.FpgaPartPackage,
        Manufacturer: dto.Manufacturer,
        Mode: string.IsNullOrWhiteSpace(dto.Mode) ? "jtag" : dto.Mode,
        FlashType: string.IsNullOrWhiteSpace(dto.FlashType) ? "spi" : dto.FlashType,
        ResetPin: dto.ResetPin,
        DonePin: dto.DonePin,
        OePin: dto.OePin,
        DfuVid: ParseOptionalHexU16(dto.DfuVid),
        DfuPid: ParseOptionalHexU16(dto.DfuPid),
        DfuAltSetting: dto.DfuAltSetting);

    private static FlashQuirkDescriptor MapQuirk(CatalogFlashQuirkJson dto) => new(
        ManufacturerId: ParseHexU8(dto.ManufacturerId),
        MemoryTypeAndCapacity: ParseOptionalHexU16(dto.MemoryTypeAndCapacity),
        VendorName: RequireNonEmpty(dto.VendorName, "flashQuirk.vendorName"),
        ModelName: dto.ModelName,
        OverrideSizeBytes: dto.OverrideSizeBytes,
        PageSizeBytes: dto.PageSizeBytes,
        SectorSizeBytes: dto.SectorSizeBytes,
        RequiresGlobalBlockUnlock: dto.RequiresGlobalBlockUnlock,
        Supports4ByteAddressing: dto.Supports4ByteAddressing,
        QuadEnableMode: dto.QuadEnableMode);

    private static QualificationLevel ParseQualification(string? text, string field)
    {
        string value = RequireNonEmpty(text, field);
        if (!Enum.TryParse<QualificationLevel>(value, ignoreCase: true, out var level) || !Enum.IsDefined(level))
            throw new FormatException($"Catalog field '{field}' has unknown qualification '{value}'.");
        return level;
    }

    private static DeviceCapabilities ParseCapability(string? text)
    {
        string value = RequireNonEmpty(text, "part.capabilities");
        if (!Enum.TryParse<DeviceCapabilities>(value, ignoreCase: true, out var cap) ||
            ((int)cap & ~(((int)DeviceCapabilities.Reset << 1) - 1)) != 0 ||
            long.TryParse(value, out _))
        {
            throw new FormatException($"Catalog field 'part.capabilities' has unknown capability '{value}'.");
        }
        return cap;
    }

    private static string RequireNonEmpty(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? throw new FormatException($"Catalog field '{field}' must be non-empty.") : value.Trim();

    private static byte ParseHexU8(string? text)
    {
        string trimmed = RequireNonEmpty(text, "hexU8");
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return byte.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return byte.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static byte? ParseOptionalHexU8(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : ParseHexU8(text);

    private static ushort? ParseOptionalHexU16(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ushort.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static uint ParseHexU32(string? text)
    {
        string trimmed = RequireNonEmpty(text, "hexU32");
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return uint.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }
}
