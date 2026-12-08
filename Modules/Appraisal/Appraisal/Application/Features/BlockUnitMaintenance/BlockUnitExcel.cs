using System.Globalization;
using Appraisal.Application.Features.Project.UploadProjectUnits;
using ClosedXML.Excel;

namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// The maintenance workbook. Rows are keyed by the locked "Seq No." column; the other columns depend on
/// the project type and are pre-filled with each unit's CURRENT effective value. On upload, per cell:
/// equal to the book = no override, different = override, blank = clear the override
/// (the "equal to the book" step is the planner's normalisation, shared with the screen).
/// A blank "Sold" cell leaves the sale status untouched; "Yes"/"No" replaces it.
/// </summary>
public static class BlockUnitExcel
{
    public const int MaxRows = 10_000;

    private sealed record Col(string Header, string Key);

    // Same order as the screen. Upload finds columns by header text, so a reordered file still parses.
    private static readonly Col[] CondoCols =
    [
        new("Room No", "roomNumber"), new("Condo Unit No. (registered)", "condoRegistrationNumber"),
        new("Floor", "floorNumber"), new("Building No", "buildingNumber"),
        new("Project Name", "projectName"), new("Building Register No", "buildingRegisterNumber"),
        new("Area Utilize", "usableArea"), new("No. of Floor", "buildingNumberOfFloors")
    ];

    private static readonly Col[] LandCols =
    [
        new("Plot No", "plotNumber"), new("House No", "houseNumber"), new("Land Area", "landArea"),
        new("Area Utilize", "usableArea"), new("No. of Floor", "numberOfFloors"), new("Project Name", "projectName")
    ];

    // The appraisal number sits in a hidden, protected sheet so an upload can be tied to the book it was
    // downloaded for. It guards against the wrong file, not against tampering.
    private const string InfoSheet = "Book";

    private const string KeyHeader = "Seq No.";
    private const string UnitHeader = "Unit";
    private const string SoldHeader = "Sold";
    private const string PurchaseHeader = "Purchase By";
    private const string BankHeader = "Loan Bank";

    private static readonly HashSet<string> NumericKeys =
        ["usableArea", "landArea", "buildingNumberOfFloors", "numberOfFloors"];

    public static byte[] BuildTemplate(bool isCondo, IReadOnlyList<BlockUnitDto> units, string appraisalNumber)
    {
        var cols = isCondo ? CondoCols : LandCols;
        string[] headers = [KeyHeader, UnitHeader, .. cols.Select(c => c.Header), SoldHeader, PurchaseHeader, BankHeader];

        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Units");
        for (var c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];
        ws.Row(1).Style.Font.Bold = true;
        ws.SheetView.FreezeRows(1);

        // Text columns are formatted as text so a retyped "9/9", "1/12" or "0101" is not turned into a date or number.
        var lastDataRow = Math.Max(units.Count + 1, 2);
        for (var c = 0; c < cols.Length; c++)
            if (!NumericKeys.Contains(cols[c].Key))
                ws.Range(2, c + 3, lastDataRow, c + 3).Style.NumberFormat.Format = "@";
        ws.Range(2, cols.Length + 4, lastDataRow, cols.Length + 5).Style.NumberFormat.Format = "@";

        for (var i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            var row = i + 2;
            var effective = BlockUnitEditPlanner.Describe(BlockUnitEditPlanner.Effective(unit.Book, unit.Override))
                .ToDictionary(p => p.Key, p => p.Value);

            ws.Cell(row, 1).Value = unit.SequenceNumber;
            ws.Cell(row, 2).Value = BlockUnitEditPlanner.UnitLabel(unit, isCondo);

            for (var c = 0; c < cols.Length; c++)
            {
                var text = effective[cols[c].Key];
                if (text is null) continue;
                // Numbers go in as numbers; text stays text so "0101" is not turned into 101.
                if (NumericKeys.Contains(cols[c].Key))
                    ws.Cell(row, c + 3).Value = decimal.Parse(text, CultureInfo.InvariantCulture);
                else
                    ws.Cell(row, c + 3).Value = text;
            }

            var saleCol = cols.Length + 3;
            ws.Cell(row, saleCol).Value = unit.IsSold ? "Yes" : "No";
            ws.Cell(row, saleCol + 1).Value = unit.PurchaseBy;
            ws.Cell(row, saleCol + 2).Value = unit.LoanBankName;
        }

        var lastRow = Math.Max(units.Count + 1, 2);
        var firstEditable = 3;
        ws.Range(2, cols.Length + 3, lastRow, cols.Length + 3).CreateDataValidation().List("Yes,No");
        ws.Range(2, cols.Length + 4, lastRow, cols.Length + 4).CreateDataValidation().List("Cash,Loan");

        // Only the key and label columns (and the header) are locked.
        ws.Range(2, firstEditable, lastRow, headers.Length).Style.Protection.Locked = false;
        ws.Protect();
        ws.Columns().AdjustToContents();

        var info = workbook.Worksheets.Add(InfoSheet);
        info.Cell(1, 1).Value = "Appraisal No";
        info.Cell(1, 2).Value = appraisalNumber;
        info.Protect();
        info.Visibility = XLWorksheetVisibility.Hidden;

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Reads the workbook into per-unit edits. Problems come back as row-numbered errors rather than
    /// exceptions so the preview can list all of them at once.
    /// </summary>
    public static (List<UnitEdit> Edits, List<PlanError> Errors) Parse(
        Stream stream, bool isCondo, IReadOnlyList<BlockUnitDto> units, string appraisalNumber)
    {
        var edits = new List<UnitEdit>();
        var errors = new List<PlanError>();

        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(stream);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new BadRequestException("The file is not a valid .xlsx workbook.");
        }

        using (workbook)
        {
            var fileNumber = workbook.TryGetWorksheet(InfoSheet, out var info) ? CellText(info.Cell(1, 2)) : null;
            if (fileNumber is null)
            {
                errors.Add(new PlanError(null, "The file has no appraisal number. Download a new template."));
                return (edits, errors);
            }
            if (!string.Equals(fileNumber, appraisalNumber, StringComparison.Ordinal))
            {
                errors.Add(new PlanError(null, $"This file belongs to appraisal {fileNumber}, not {appraisalNumber}."));
                return (edits, errors);
            }

            var ws = workbook.Worksheets.First();
            var headers = ProjectUnitExcelParser.BuildHeaderMap(ws);
            var cols = isCondo ? CondoCols : LandCols;

            var keyCol = ProjectUnitExcelParser.TryResolve(headers, KeyHeader);
            var soldCol = ProjectUnitExcelParser.TryResolve(headers, SoldHeader);
            var purchaseCol = ProjectUnitExcelParser.TryResolve(headers, PurchaseHeader);
            var bankCol = ProjectUnitExcelParser.TryResolve(headers, BankHeader);
            var valueCols = cols.Select(c => (Col: c, Index: ProjectUnitExcelParser.TryResolve(headers, c.Header))).ToList();

            foreach (var missing in new[]
                     {
                         (KeyHeader, keyCol), (SoldHeader, soldCol), (PurchaseHeader, purchaseCol), (BankHeader, bankCol)
                     }.Concat(valueCols.Select(v => (v.Col.Header, v.Index))).Where(m => m.Item2 is null))
                errors.Add(new PlanError(1, $"Column '{missing.Item1}' is missing. Download a fresh template."));
            if (errors.Count > 0) return (edits, errors);

            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;
            if (lastRow - 1 > MaxRows)
                throw new BadRequestException($"Too many rows. Maximum allowed is {MaxRows}.");

            var unitBySeq = units.GroupBy(u => u.SequenceNumber).ToDictionary(g => g.Key, g => g.First());

            for (var row = 2; row <= lastRow; row++)
            {
                if (ws.Row(row).IsEmpty()) continue;

                var seqText = CellText(ws.Cell(row, keyCol!.Value));
                if (seqText is null)
                {
                    errors.Add(new PlanError(row, $"Row {row}: {KeyHeader} is required."));
                    continue;
                }

                if (!int.TryParse(seqText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq)
                    || !unitBySeq.TryGetValue(seq, out var unit))
                {
                    errors.Add(new PlanError(row, $"Row {row}: {KeyHeader} '{seqText}' is not a unit of this book."));
                    continue;
                }

                var rowErrorsBefore = errors.Count;
                void Fail(string message) => errors.Add(new PlanError(row, $"Row {row}: {message}"));

                var text = valueCols.ToDictionary(v => v.Col.Key, v => CellText(ws.Cell(row, v.Index!.Value), v.Col.Header, Fail));

                decimal? Dec(string key) => ParseNumber<decimal>(key, cols, text, Fail, decimal.TryParse);
                int? Int(string key) => ParseNumber<int>(key, cols, text, Fail, int.TryParse);
                string? Str(string key) => text.GetValueOrDefault(key);

                var ov = new UnitValues(
                    Str("projectName"), Str("roomNumber"), Str("condoRegistrationNumber"), Str("floorNumber"),
                    text.ContainsKey("usableArea") ? Dec("usableArea") : null,
                    Str("buildingNumber"), Str("buildingRegisterNumber"),
                    text.ContainsKey("buildingNumberOfFloors") ? Int("buildingNumberOfFloors") : null,
                    Str("plotNumber"), Str("houseNumber"),
                    text.ContainsKey("landArea") ? Dec("landArea") : null,
                    text.ContainsKey("numberOfFloors") ? Int("numberOfFloors") : null);

                UnitSale? sale = null;
                var soldText = CellText(ws.Cell(row, soldCol!.Value), SoldHeader, Fail);
                if (soldText is not null)
                {
                    var sold = ParseYesNo(soldText);
                    if (sold is null)
                        Fail($"{SoldHeader} must be Yes or No.");
                    else
                        sale = new UnitSale(sold.Value,
                            CellText(ws.Cell(row, purchaseCol!.Value), PurchaseHeader, Fail),
                            CellText(ws.Cell(row, bankCol!.Value), BankHeader, Fail));
                }

                if (errors.Count == rowErrorsBefore)
                    edits.Add(new UnitEdit(unit.ProjectUnitId, ov, sale, row));
            }
        }

        return (edits, errors);
    }

    /// <summary>Parses the workbook and plans the edits it describes; the errors cover both steps, ordered by row.</summary>
    public static (EditPlan Plan, IReadOnlyList<PlanError> Errors) ReadAndPlan(Stream stream, BlockBookDto book)
    {
        var isCondo = book.ProjectType == ProjectType.Condo.Code;
        var (edits, parseErrors) = Parse(stream, isCondo, book.Units, book.AppraisalNumber);
        var plan = BlockUnitEditPlanner.Plan(isCondo, book.Units, edits);
        return (plan, [.. parseErrors.Concat(plan.Errors).OrderBy(e => e.Row ?? int.MaxValue)]);
    }

    private delegate bool TryParse<T>(string s, NumberStyles style, IFormatProvider provider, out T value);

    private static T? ParseNumber<T>(
        string key, Col[] cols, Dictionary<string, string?> text, Action<string> fail, TryParse<T> tryParse)
        where T : struct
    {
        var value = text.GetValueOrDefault(key);
        if (value is null) return null;
        if (tryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        fail($"{cols.First(c => c.Key == key).Header} must be a number.");
        return null;
    }

    private static bool? ParseYesNo(string text) => text.ToLowerInvariant() switch
    {
        "yes" or "y" or "true" or "1" => true,
        "no" or "n" or "false" or "0" => false,
        _ => null
    };

    // A date or time cell is Excel having reinterpreted typed text ("1/12" became 1 December, "9:30" a time):
    // a row error, not a value.
    private static string? CellText(IXLCell cell, string header, Action<string> fail)
    {
        if (!cell.IsEmpty() && cell.DataType is XLDataType.DateTime or XLDataType.TimeSpan)
        {
            fail($"{header} was read as a {(cell.DataType == XLDataType.TimeSpan ? "time" : "date")}. Enter it as text.");
            return null;
        }
        return CellText(cell);
    }

    private static string? CellText(IXLCell cell)
    {
        if (cell.IsEmpty()) return null;
        var text = cell.DataType == XLDataType.Number
            ? cell.GetDouble().ToString(CultureInfo.InvariantCulture)
            : cell.GetString().Trim();
        return text.Length == 0 ? null : text;
    }
}
