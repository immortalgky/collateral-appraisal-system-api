using System.Globalization;
using ClosedXML.Excel;

namespace Appraisal.Application.Features.Project.UploadProjectUnits;

/// <summary>
/// Static parser for the project-units Excel upload format.
/// Shared between <see cref="UploadProjectUnitsCommandHandler"/> and the block-reappraisal
/// re-match handler so Excel parsing is never duplicated.
/// </summary>
public static class ProjectUnitExcelParser
{
    /// <summary>Picks the parser that matches the project type (Condo, LandAndBuilding or Land).</summary>
    public static List<ProjectUnit> Parse(Stream stream, ProjectType projectType, Guid projectId) =>
        projectType == ProjectType.Condo ? ParseCondoExcel(stream, projectId)
        : projectType.HasStructures() ? ParseLandAndBuildingExcel(stream, projectId)
        : ParseLandAndBuildingExcel(stream, projectId, landOnly: true);

    /// <summary>
    /// Parses a Condo units Excel stream. Row 1 is headers; data starts at row 2.
    /// Headers are resolved case- and whitespace-insensitively.
    /// Rows where Floor Number, Floor Level and Room Number are all blank are skipped.
    /// Floor Number is the printed name ("12A"); Floor Level (optional column) is the real storey count
    /// used for the floor-increment price. When Floor Level is blank, Floor Number must be a whole number
    /// and doubles as the level. Levels below 1 are rejected (a ground floor is Floor Number "G" + Floor Level 1). Any bad row rejects the whole file.
    /// </summary>
    public static List<ProjectUnit> ParseCondoExcel(Stream stream, Guid projectId)
    {
        using var workbook = new XLWorkbook(stream);
        var worksheet = workbook.Worksheets.First();
        var headers = BuildHeaderMap(worksheet);

        var floorCol = Resolve(headers, "Floor Number", "Floor");
        var floorLevelCol = TryResolve(headers, "Floor Level");
        var towerCol = Resolve(headers, "Tower Name", "TowerName", "Tower");
        var condoRegCol = Resolve(headers,
            "Registration Number", "Reg. Number", "Reg Number", "Condo Reg Number", "CondoRegNumber");
        var roomCol = Resolve(headers, "Room Number", "Room No", "RoomNumber");
        var modelCol = Resolve(headers, "Model Type", "ModelType");
        var usableAreaCol = Resolve(headers, "Usable Area", "Usable Area (sq.m.)", "UsableArea");
        var sellingPriceCol = Resolve(headers, "Selling Price", "Selling Price (Baht)", "SellingPrice");

        var units = new List<ProjectUnit>();
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 1;

        for (var row = 2; row <= lastRow; row++)
        {
            var floorText = worksheet.Cell(row, floorCol).GetString().Trim();
            var floorLevelText = Text(worksheet, row, floorLevelCol);
            var towerName = worksheet.Cell(row, towerCol).GetString().Trim();
            var condoRegNumber = worksheet.Cell(row, condoRegCol).GetString().Trim();
            var roomNumber = worksheet.Cell(row, roomCol).GetString().Trim();
            var modelType = worksheet.Cell(row, modelCol).GetString().Trim();
            var usableAreaText = worksheet.Cell(row, usableAreaCol).GetString().Trim();
            var sellingPriceText = worksheet.Cell(row, sellingPriceCol).GetString().Trim();

            if (floorText.Length == 0 && floorLevelText.Length == 0 && roomNumber.Length == 0)
                continue;

            var (floorNumber, floorLevel) = ParseFloor(row, floorText, floorLevelText);
            decimal.TryParse(usableAreaText, out var usableArea);
            decimal.TryParse(sellingPriceText, out var sellingPrice);

            units.Add(ProjectUnit.CreateCondo(
                projectId: projectId,
                uploadBatchId: Guid.Empty, // aggregate ImportUnits sets the real value
                sequenceNumber: units.Count + 1,
                floorNumber: floorNumber,
                floorLevel: floorLevel,
                towerName: string.IsNullOrEmpty(towerName) ? null : towerName,
                condoRegistrationNumber: string.IsNullOrEmpty(condoRegNumber) ? null : condoRegNumber,
                roomNumber: string.IsNullOrEmpty(roomNumber) ? null : roomNumber,
                modelType: string.IsNullOrEmpty(modelType) ? null : modelType,
                usableArea: usableArea != 0 ? usableArea : null,
                sellingPrice: sellingPrice != 0 ? sellingPrice : null));
        }

        return units;
    }

    private const int MaxFloorNumberLength = 10;

    /// <summary>Applies the Floor Number / Floor Level rules to one row; throws a row-numbered BadRequest on a bad pair.</summary>
    private static (string? Number, int? Level) ParseFloor(int row, string floorText, string levelText)
    {
        if (floorText.Length == 0)
        {
            if (levelText.Length > 0)
                throw new BadRequestException($"Row {row}: Floor Number is required when Floor Level is given.");
            return (null, null);
        }

        if (floorText.Length > MaxFloorNumberLength)
            throw new BadRequestException($"Row {row}: Floor Number must be at most {MaxFloorNumberLength} characters.");

        if (levelText.Length > 0)
        {
            if (!int.TryParse(levelText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level))
                throw new BadRequestException($"Row {row}: Floor Level must be a whole number.");
            if (level < 1)
                throw new BadRequestException($"Row {row}: Floor Level must be 1 or higher.");
            return (floorText, level);
        }

        if (!int.TryParse(floorText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            throw new BadRequestException(
                $"Row {row}: Floor Number \"{floorText}\" is not a whole number, so Floor Level is required.");
        if (number < 1)
            throw new BadRequestException($"Row {row}: Floor Number must be 1 or higher when Floor Level is blank.");
        return (number.ToString(CultureInfo.InvariantCulture), number);
    }

    /// <summary>
    /// Parses a LandAndBuilding units Excel stream. Row 1 is headers; data starts at row 2.
    /// Rows where both PlotNumber and HouseNumber are blank are skipped (this also drops a sheet's totals row).
    /// <paramref name="landOnly"/> parses a bare-plot (Land) file: Plot Number, Land Area and Selling Price
    /// are required, House Number is optional, and Model, Floors and Usable Area are never read. Every kept
    /// row needs a plot and a land area and selling price above 0, else the whole file is rejected with the row number.
    /// </summary>
    public static List<ProjectUnit> ParseLandAndBuildingExcel(Stream stream, Guid projectId, bool landOnly = false)
    {
        using var workbook = new XLWorkbook(stream);
        var worksheet = workbook.Worksheets.First();
        var headers = BuildHeaderMap(worksheet);

        var plotCol = Resolve(headers, "Plot Number", "Plot No", "PlotNumber");
        var houseCol = landOnly
            ? TryResolve(headers, "House Number") ?? TryResolve(headers, "House No")
            : Resolve(headers, "House Number", "House No", "HouseNumber");
        var modelCol = landOnly ? (int?)null : Resolve(headers, "Model Name", "ModelName", "Model");
        var floorsCol = landOnly ? (int?)null : Resolve(headers,
            "Number of Floors", "No. of Floors", "No of Floors", "NumberOfFloors");
        var landAreaCol = Resolve(headers, "Land Area", "Land Area (sq.wa)", "LandArea");
        var usableAreaCol = landOnly ? (int?)null : Resolve(headers, "Usable Area", "Usable Area (sq.m.)", "UsableArea");
        var sellingPriceCol = Resolve(headers, "Selling Price", "Selling Price (Baht)", "SellingPrice");

        var units = new List<ProjectUnit>();
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 1;

        for (var row = 2; row <= lastRow; row++)
        {
            var plotNumber = worksheet.Cell(row, plotCol).GetString().Trim();
            var houseNumber = Text(worksheet, row, houseCol);
            var modelName = Text(worksheet, row, modelCol);
            var floorsText = Text(worksheet, row, floorsCol);
            var landAreaText = worksheet.Cell(row, landAreaCol).GetString().Trim();
            var usableAreaText = Text(worksheet, row, usableAreaCol);
            var sellingPriceText = worksheet.Cell(row, sellingPriceCol).GetString().Trim();

            if (string.IsNullOrWhiteSpace(plotNumber) && string.IsNullOrWhiteSpace(houseNumber))
                continue;

            int.TryParse(floorsText, out var floors);
            var landAreaOk = decimal.TryParse(landAreaText, out var landArea);
            decimal.TryParse(usableAreaText, out var usableArea);
            var sellingPriceOk = decimal.TryParse(sellingPriceText, out var sellingPrice);

            // A bare plot is nothing without its plot, land area and price, so a Land row missing any is rejected.
            if (landOnly)
            {
                var bad = new List<string>();
                if (plotNumber.Length == 0) bad.Add("Plot Number is required");
                if (!landAreaOk || landArea <= 0) bad.Add("Land Area must be a number greater than 0");
                if (!sellingPriceOk || sellingPrice <= 0) bad.Add("Selling Price must be a number greater than 0");
                if (bad.Count > 0)
                    throw new BadRequestException($"Row {row}: {string.Join("; ", bad)}.");
            }

            units.Add(ProjectUnit.CreateLandAndBuilding(
                projectId: projectId,
                uploadBatchId: Guid.Empty, // aggregate ImportUnits sets the real value
                sequenceNumber: units.Count + 1,
                plotNumber: string.IsNullOrEmpty(plotNumber) ? null : plotNumber,
                houseNumber: string.IsNullOrEmpty(houseNumber) ? null : houseNumber,
                modelType: string.IsNullOrEmpty(modelName) ? null : modelName,
                numberOfFloors: floors != 0 ? floors : null,
                landArea: landArea != 0 ? landArea : null,
                usableArea: usableArea != 0 ? usableArea : null,
                sellingPrice: sellingPrice != 0 ? sellingPrice : null));
        }

        return units;
    }

    // ── Header resolution helpers ─────────────────────────────────────────────

    /// <summary>Trimmed cell text, or empty when the column is not read.</summary>
    private static string Text(IXLWorksheet ws, int row, int? col) =>
        col is { } c ? ws.Cell(row, c).GetString().Trim() : string.Empty;

    /// <summary>
    /// Normalize a header cell for case- and whitespace-insensitive matching.
    /// Lowercase + strip all whitespace; punctuation/parens are preserved.
    /// "Usable Area" → "usablearea";  "USABLE AREA" → "usablearea";  " Tower  Name " → "towername".
    /// </summary>
    public static string NormalizeHeader(string raw) =>
        new string((raw ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    /// <summary>
    /// Reads row 1 as headers and returns a normalized-name → 1-based column-index map.
    /// First occurrence wins on duplicate headers; empty header cells are skipped.
    /// </summary>
    internal static Dictionary<string, int> BuildHeaderMap(IXLWorksheet ws)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        for (var c = 1; c <= lastCol; c++)
        {
            var key = NormalizeHeader(ws.Cell(1, c).GetString());
            if (!string.IsNullOrEmpty(key) && !map.ContainsKey(key)) map[key] = c;
        }
        return map;
    }

    /// <summary>Like <see cref="Resolve"/> but returns null instead of throwing when the header is absent.</summary>
    internal static int? TryResolve(Dictionary<string, int> headers, string header) =>
        headers.TryGetValue(NormalizeHeader(header), out var idx) ? idx : null;

    /// <summary>
    /// Returns the column index for the first matching alias (compared after normalization).
    /// Throws <see cref="BadRequestException"/> with the canonical (first) alias name if none match.
    /// </summary>
    public static int Resolve(Dictionary<string, int> headers, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            if (headers.TryGetValue(NormalizeHeader(alias), out var idx))
                return idx;
        }

        throw new BadRequestException(
            $"Required column '{aliases[0]}' is missing from the upload. " +
            $"Found columns: {string.Join(", ", headers.Keys)}");
    }
}
