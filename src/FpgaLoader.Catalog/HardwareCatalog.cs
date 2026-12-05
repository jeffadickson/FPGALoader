using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Devices;
using RailwayForge;
using Unit = FpgaLoader.Abstractions.Commands.Unit;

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
    private readonly IReadOnlyList<FlashQuirkDescriptor> flashQuirks;

    private HardwareCatalog(
        IEnumerable<CableDescriptor> cables,
        IEnumerable<PartDescriptor> parts,
        IEnumerable<BoardDescriptor> boards,
        IEnumerable<FlashQuirkDescriptor> flashQuirks)
    {
        this.cables = cables.ToFrozenDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        this.parts = parts.ToFrozenDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        this.boards = boards.ToFrozenDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        this.flashQuirks = flashQuirks.ToArray();
    }

    /// <summary>Gets the shared default immutable catalog loaded from embedded JSON resources.</summary>
    public static HardwareCatalog Default => DefaultInstance.Value;

    /// <summary>Returns all cables sorted deterministically by ID.</summary>
    public IReadOnlyList<CableDescriptor> ListCables() =>
        cables.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Returns all FPGA parts sorted deterministically by ID.</summary>
    public IReadOnlyList<PartDescriptor> ListParts() =>
        parts.Values.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Returns all development boards sorted deterministically by ID.</summary>
    public IReadOnlyList<BoardDescriptor> ListBoards() =>
        boards.Values.OrderBy(b => b.Id, StringComparer.OrdinalIgnoreCase).ToArray();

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

    /// <summary>Matches the first catalog part whose exact or masked IDCODE matches <paramref name="idCode"/>.</summary>
    public PartDescriptor? MatchPartByIdCode(uint idCode)
    {
        foreach (var part in parts.Values)
        {
            if (part.IdCodeMask != 0 && part.IdCode == idCode)
                return part;
        }
        foreach (var part in parts.Values)
        {
            if (part.IdCodeMask != 0 && (idCode & part.IdCodeMask) == (part.IdCode & part.IdCodeMask))
                return part;
        }
        return null;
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
        foreach (var part in parts.Values)
        {
            string key = part.Model ?? part.Id;
            if (key.Length > bestLen && trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                best = part;
                bestLen = key.Length;
            }
        }
        return best;
    }

    /// <summary>Matches all cables matching a USB VID/PID pair.</summary>
    public IReadOnlyList<CableDescriptor> FindCablesByUsbId(ushort vid, ushort pid) =>
        cables.Values
            .Where(c => c.VendorId == vid && c.ProductId == pid)
            .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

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
                () => CommandError.Validation("invalid_cable", $"Cable '{cable.Id}' is missing required fields."));
            bag.Check(cable.DefaultClockHz <= cable.MaxClockHz && cable.MaxClockHz > 0,
                () => CommandError.Validation("invalid_cable_clock", $"Cable '{cable.Id}' has invalid clock bounds."));
        }

        foreach (var part in parts.Values)
        {
            bag.Check(!string.IsNullOrWhiteSpace(part.Id) && part.IrWidth is >= 2 and <= 64,
                () => CommandError.Validation("invalid_part", $"Part '{part.Id}' has invalid IR width {part.IrWidth}."));
        }

        foreach (var board in boards.Values)
        {
            if (!string.IsNullOrWhiteSpace(board.PartId))
            {
                bag.Check(parts.ContainsKey(board.PartId),
                    () => CommandError.Validation("missing_board_part",
                        $"Board '{board.Id}' references unknown part '{board.PartId}'."));
            }
            if (!string.IsNullOrWhiteSpace(board.CableId))
            {
                bag.Check(cables.ContainsKey(board.CableId),
                    () => CommandError.Validation("missing_board_cable",
                        $"Board '{board.Id}' references unknown cable '{board.CableId}'."));
            }
        }

        return bag.Build();
    }

    /// <summary>Validates referential integrity across boards, parts, and cables (FPL-003).</summary>
    public CommandResult<Unit> ValidateReferentialIntegrity()
    {
        var all = ValidateAllIntegrity();
        return all.TryGetError(out var errors)
            ? CommandResult<Unit>.Fail(errors[0])
            : CommandResult<Unit>.Ok(Unit.Value);
    }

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
            var cableMap = cables.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            if (doc.Cables is not null)
            {
                foreach (var c in doc.Cables)
                {
                    var mapped = MapCable(c);
                    cableMap[mapped.Id] = mapped;
                }
            }

            var partMap = parts.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            if (doc.Parts is not null)
            {
                foreach (var p in doc.Parts)
                {
                    var mapped = MapPart(p);
                    partMap[mapped.Id] = mapped;
                }
            }

            var boardMap = boards.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            if (doc.Boards is not null)
            {
                foreach (var b in doc.Boards)
                {
                    var mapped = MapBoard(b);
                    boardMap[mapped.Id] = mapped;
                }
            }

            var quirks = flashQuirks.ToList();
            if (doc.FlashQuirks is not null)
                quirks.AddRange(doc.FlashQuirks.Select(MapQuirk));

            var merged = new HardwareCatalog(cableMap.Values, partMap.Values, boardMap.Values, quirks);
            var check = merged.ValidateReferentialIntegrity();
            return check.IsFailure ? CommandResult<HardwareCatalog>.Fail(check.Error!) : CommandResult<HardwareCatalog>.Ok(merged);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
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
        Qualification: Enum.Parse<QualificationLevel>(dto.Qualification, ignoreCase: true),
        MpsseLowVal: ParseOptionalHexU8(dto.MpsseLowVal),
        MpsseLowDir: ParseOptionalHexU8(dto.MpsseLowDir),
        MpsseHighVal: ParseOptionalHexU8(dto.MpsseHighVal),
        MpsseHighDir: ParseOptionalHexU8(dto.MpsseHighDir));

    private static PartDescriptor MapPart(CatalogPartJson dto)
    {
        var caps = DeviceCapabilities.None;
        foreach (string cap in dto.Capabilities)
            caps |= Enum.Parse<DeviceCapabilities>(cap, ignoreCase: true);

        return new PartDescriptor(
            Id: RequireNonEmpty(dto.Id, "part.id"),
            DisplayName: RequireNonEmpty(dto.DisplayName, "part.displayName"),
            Family: RequireNonEmpty(dto.Family, "part.family"),
            IdCode: ParseHexU32(dto.IdCode),
            IdCodeMask: ParseHexU32(dto.IdCodeMask),
            IrWidth: dto.IrWidth,
            Capabilities: caps,
            DefaultBridgeName: dto.DefaultBridgeName,
            Qualification: Enum.Parse<QualificationLevel>(dto.Qualification, ignoreCase: true),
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
        Qualification: Enum.Parse<QualificationLevel>(dto.Qualification, ignoreCase: true),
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

    private static string RequireNonEmpty(string value, string field) =>
        string.IsNullOrWhiteSpace(value) ? throw new FormatException($"Catalog field '{field}' must be non-empty.") : value.Trim();

    private static byte ParseHexU8(string text)
    {
        string trimmed = text.Trim();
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

    private static uint ParseHexU32(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.Parse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return uint.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }
}
