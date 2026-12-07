using System.Globalization;

namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// The rules of block-unit maintenance with no I/O, so the screen, the Excel preview and the Excel
/// apply all go through one implementation:
/// <list type="bullet">
///   <item>A requested value equal to the book value is stored as null (no override).</item>
///   <item>A unit whose override ends up all null needs no row at all.</item>
///   <item>The effective lookup key LOS searches by must stay unique in the book — condo (either room spelling,
///     floor), land-and-building / land plot.</item>
///   <item>History and previews describe the EFFECTIVE value (override ?? book), because that is what LOS reads.</item>
/// </list>
/// </summary>
public static class BlockUnitEditPlanner
{
    private static readonly string[] CondoFields =
        [
            "projectName", "roomNumber", "condoRegistrationNumber", "floorNumber", "usableArea", "buildingNumber",
            "buildingRegisterNumber", "buildingNumberOfFloors"
        ];

    private static readonly string[] LandFields =
        ["projectName", "plotNumber", "houseNumber", "landArea", "usableArea", "numberOfFloors"];

    // Max lengths: the length of the book column each field overrides.
    private static readonly Dictionary<string, int> MaxLength = new()
    {
        ["projectName"] = 500, ["roomNumber"] = 50, ["condoRegistrationNumber"] = 100, ["floorNumber"] = 10,
        ["buildingNumber"] = 200, ["buildingRegisterNumber"] = 100, ["plotNumber"] = 100, ["houseNumber"] = 100
    };

    private const int MaxLoanBankLength = 200;

    public static IReadOnlyList<string> ApplicableFields(bool isCondo) => isCondo ? CondoFields : LandFields;

    public static UnitValues Effective(UnitValues book, UnitValues ov) => new(
        ov.ProjectName ?? book.ProjectName,
        ov.RoomNumber ?? book.RoomNumber,
        ov.CondoRegistrationNumber ?? book.CondoRegistrationNumber,
        ov.FloorNumber ?? book.FloorNumber,
        ov.UsableArea ?? book.UsableArea,
        ov.BuildingNumber ?? book.BuildingNumber,
        ov.BuildingRegisterNumber ?? book.BuildingRegisterNumber,
        ov.BuildingNumberOfFloors ?? book.BuildingNumberOfFloors,
        ov.PlotNumber ?? book.PlotNumber,
        ov.HouseNumber ?? book.HouseNumber,
        ov.LandArea ?? book.LandArea,
        ov.NumberOfFloors ?? book.NumberOfFloors);

    /// <summary>Every field as (wire key, text) in a stable order; numbers use the invariant culture.</summary>
    public static IReadOnlyList<(string Key, string? Value)> Describe(UnitValues v) =>
    [
        ("projectName", v.ProjectName),
        ("roomNumber", v.RoomNumber),
        ("condoRegistrationNumber", v.CondoRegistrationNumber),
        ("floorNumber", v.FloorNumber),
        ("usableArea", Text(v.UsableArea)),
        ("buildingNumber", v.BuildingNumber),
        ("buildingRegisterNumber", v.BuildingRegisterNumber),
        ("buildingNumberOfFloors", Text(v.BuildingNumberOfFloors)),
        ("plotNumber", v.PlotNumber),
        ("houseNumber", v.HouseNumber),
        ("landArea", Text(v.LandArea)),
        ("numberOfFloors", Text(v.NumberOfFloors))
    ];

    public static EditPlan Plan(bool isCondo, IReadOnlyList<BlockUnitDto> units, IReadOnlyList<UnitEdit> edits)
    {
        var byId = units.ToDictionary(u => u.ProjectUnitId);
        var errors = new List<PlanError>();
        var plans = new List<UnitPlan>();
        var rowByUnit = new Dictionary<Guid, int?>();
        var seen = new HashSet<Guid>();

        foreach (var edit in edits)
        {
            if (!byId.TryGetValue(edit.ProjectUnitId, out var unit))
            {
                errors.Add(new PlanError(edit.Row,
                    $"{Prefix(edit, null)}unit {edit.ProjectUnitId} is not part of this book."));
                continue;
            }

            var prefix = Prefix(edit, unit);
            if (!seen.Add(unit.ProjectUnitId))
            {
                errors.Add(new PlanError(edit.Row, $"{prefix}the unit is listed more than once."));
                continue;
            }

            var errorsBefore = errors.Count;
            void Fail(string message) => errors.Add(new PlanError(edit.Row, prefix + message));

            var newOverride = NormalizeOverride(edit.Override, unit.Book, isCondo, Fail);
            var newSale = edit.Sale is null ? unit.Sale : NormalizeSale(edit.Sale, unit.Sale, Fail);
            if (errors.Count > errorsBefore) continue;
            // A stored sale echoed back unchanged (even a legacy one the rule would trim) is no change.
            if (newSale == CanonicalSale(unit.Sale)) newSale = unit.Sale;

            var changes = DescribeChanges(unit, newOverride, newSale);
            var overrideChanged = newOverride != unit.Override;
            var saleChanged = newSale != unit.Sale;
            if (!overrideChanged && !saleChanged) continue;

            rowByUnit[unit.ProjectUnitId] = edit.Row;
            plans.Add(new UnitPlan(unit, newOverride, newSale, overrideChanged, saleChanged, changes));
        }

        errors.AddRange(FindKeyConflicts(isCondo, units, plans, rowByUnit));
        return new EditPlan(plans, errors);
    }

    /// <summary>Short human label of a unit for previews: tower and room, or the plot.</summary>
    public static string UnitLabel(BlockUnitDto unit, bool isCondo)
    {
        var eff = Effective(unit.Book, unit.Override);
        var label = isCondo
            ? string.Join(' ', new[] { eff.BuildingNumber ?? unit.TowerName, eff.RoomNumber ?? eff.CondoRegistrationNumber }
                .Where(s => !string.IsNullOrWhiteSpace(s)))
            : eff.PlotNumber ?? eff.HouseNumber ?? string.Empty;
        return label.Length > 0 ? label : $"#{unit.SequenceNumber}";
    }

    // ----- Override normalisation -----

    private static UnitValues NormalizeOverride(UnitValues requested, UnitValues book, bool isCondo, Action<string> fail)
    {
        var r = new UnitValues(
            Clean(requested.ProjectName), Clean(requested.RoomNumber), Clean(requested.CondoRegistrationNumber),
            Clean(requested.FloorNumber), Round(requested.UsableArea), Clean(requested.BuildingNumber),
            Clean(requested.BuildingRegisterNumber), requested.BuildingNumberOfFloors,
            Clean(requested.PlotNumber), Clean(requested.HouseNumber), Round(requested.LandArea),
            requested.NumberOfFloors);

        var allowed = ApplicableFields(isCondo);
        foreach (var (key, value) in Describe(r))
        {
            if (value is null) continue;
            if (!allowed.Contains(key))
                fail($"{key} does not apply to this project type.");
            else if (MaxLength.TryGetValue(key, out var max) && value.Length > max)
                fail($"{key} must be at most {max} characters.");
        }

        if (r.UsableArea is <= 0 or >= 100_000_000m) fail("usableArea must be greater than 0 and below 100,000,000.");
        if (r.LandArea is <= 0 or >= 100_000_000m) fail("landArea must be greater than 0 and below 100,000,000.");
        if (r.BuildingNumberOfFloors is < 1 or > 9999) fail("buildingNumberOfFloors must be between 1 and 9999.");
        if (r.NumberOfFloors is < 1 or > 9999) fail("numberOfFloors must be between 1 and 9999.");

        // A value that equals the book is not an override.
        return new UnitValues(
            DifferentText(r.ProjectName, book.ProjectName),
            DifferentText(r.RoomNumber, book.RoomNumber),
            DifferentText(r.CondoRegistrationNumber, book.CondoRegistrationNumber),
            DifferentText(r.FloorNumber, book.FloorNumber),
            Different(r.UsableArea, Round(book.UsableArea)),
            DifferentText(r.BuildingNumber, book.BuildingNumber),
            DifferentText(r.BuildingRegisterNumber, book.BuildingRegisterNumber),
            Different(r.BuildingNumberOfFloors, book.BuildingNumberOfFloors),
            DifferentText(r.PlotNumber, book.PlotNumber),
            DifferentText(r.HouseNumber, book.HouseNumber),
            Different(r.LandArea, Round(book.LandArea)),
            Different(r.NumberOfFloors, book.NumberOfFloors));
    }

    private static UnitSale NormalizeSale(UnitSale requested, UnitSale current, Action<string> fail)
    {
        if (!requested.IsSold) return new UnitSale(false, null, null);

        var by = Clean(requested.PurchaseBy);
        if (by is not null && CanonicalMethod(by) is null)
        {
            fail("purchaseBy must be Cash or Loan.");
            return current;
        }

        var sale = CanonicalSale(requested);
        by = sale.PurchaseBy;
        var bank = sale.LoanBankName;
        if (bank?.Length > MaxLoanBankLength) fail($"loanBankName must be at most {MaxLoanBankLength} characters.");

        // Unchanged is always accepted — including a legacy sold unit whose purchase method was never recorded.
        if (sale == CanonicalSale(current)) return sale;

        if (by is null) fail("purchaseBy is required when the unit is sold.");
        else if (by == "Loan" && bank is null) fail("loanBankName is required when purchaseBy is Loan.");
        return sale;
    }

    private static string? CanonicalMethod(string by) =>
        by.Equals("Cash", StringComparison.OrdinalIgnoreCase) ? "Cash"
        : by.Equals("Loan", StringComparison.OrdinalIgnoreCase) ? "Loan"
        : null;

    /// <summary>The one shape a sale is stored in: unsold has no details, a bank only goes with Loan.</summary>
    private static UnitSale CanonicalSale(UnitSale s)
    {
        if (!s.IsSold) return new UnitSale(false, null, null);
        var by = Clean(s.PurchaseBy);
        by = by is null ? null : CanonicalMethod(by) ?? by;
        return new UnitSale(true, by, by == "Loan" ? Clean(s.LoanBankName) : null);
    }

    private static List<FieldChange> DescribeChanges(BlockUnitDto unit, UnitValues newOverride, UnitSale newSale)
    {
        var before = Describe(Effective(unit.Book, unit.Override));
        var after = Describe(Effective(unit.Book, newOverride));
        var changes = before.Zip(after)
            .Where(p => p.First.Value != p.Second.Value)
            .Select(p => new FieldChange(Pascal(p.First.Key), p.First.Value, p.Second.Value))
            .ToList();

        if (newSale.IsSold != unit.IsSold)
            changes.Add(new FieldChange("IsSold", YesNo(unit.IsSold), YesNo(newSale.IsSold)));
        if (newSale.PurchaseBy != unit.PurchaseBy)
            changes.Add(new FieldChange("PurchaseBy", unit.PurchaseBy, newSale.PurchaseBy));
        if (newSale.LoanBankName != unit.LoanBankName)
            changes.Add(new FieldChange("LoanBankName", unit.LoanBankName, newSale.LoanBankName));
        return changes;
    }

    // ----- Effective-key uniqueness -----

    private static IEnumerable<PlanError> FindKeyConflicts(
        bool isCondo, IReadOnlyList<BlockUnitDto> units, List<UnitPlan> plans, Dictionary<Guid, int?> rowByUnit)
    {
        var newOverrideById = plans.ToDictionary(p => p.Unit.ProjectUnitId, p => p.NewOverride);

        // The keys vw_ProjectUnitKeys serves, split on commas the way the view does ("101,102" is two keys).
        // Condo: the effective CondoRegistrationNumber and RoomNumber, each on the effective floor.
        // Land: the effective HouseNumber (view rank 2) and PlotNumber (rank 3) in ONE key space, because the
        // export views join the ticket token to the keys on text alone and keep the lowest rank: house "12" on
        // one unit and plot "12" on another would send AS400 the wrong unit.
        List<string> KeysOf(BlockUnitDto unit, UnitValues ov)
        {
            var eff = Effective(unit.Book, ov);
            if (!isCondo)
                return [.. Parts(eff.HouseNumber).Concat(Parts(eff.PlotNumber)).Distinct()];

            return [.. Parts(eff.CondoRegistrationNumber).Concat(Parts(eff.RoomNumber))
                .Select(k => $"{k}|{Norm(eff.FloorNumber)}").Distinct()];
        }

        var keysByUnit = units.ToDictionary(
            u => u.ProjectUnitId,
            u => KeysOf(u, newOverrideById.GetValueOrDefault(u.ProjectUnitId, u.Override)));

        var unitsByKey = units
            .SelectMany(u => keysByUnit[u.ProjectUnitId].Select(k => (Key: k, Unit: u)))
            .ToLookup(x => x.Key, x => x.Unit);

        foreach (var plan in plans.Where(p => p.OverrideChanged))
        {
            // Only keys this edit introduced are its problem; a duplicate that was already there is not.
            var oldKeys = KeysOf(plan.Unit, plan.Unit.Override);
            var introduced = keysByUnit[plan.Unit.ProjectUnitId].Where(k => !oldKeys.Contains(k)).ToList();

            var others = introduced
                .SelectMany(k => unitsByKey[k])
                .Where(u => u.ProjectUnitId != plan.Unit.ProjectUnitId)
                .Select(u => u.SequenceNumber).Distinct().Order().ToList();
            if (others.Count == 0) continue;

            var row = rowByUnit.GetValueOrDefault(plan.Unit.ProjectUnitId);
            var edit = new UnitEdit(plan.Unit.ProjectUnitId, UnitValues.Empty, null, row);
            var what = isCondo ? "room and floor" : "plot or house number";
            yield return new PlanError(row,
                $"{Prefix(edit, plan.Unit)}the {what} would duplicate unit {string.Join(", ", others)}.");
        }
    }

    // ----- Helpers -----

    private static string Prefix(UnitEdit edit, BlockUnitDto? unit) =>
        edit.Row is { } row ? $"Row {row}: "
        : unit is null ? $"Unit {edit.ProjectUnitId}: "
        : $"Unit {unit.SequenceNumber}: ";

    private static string? Clean(string? s)
    {
        s = s?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    // History and preview name a field by its property name (RoomNumber, BuildingNumber, ...).
    private static string Pascal(string key) => char.ToUpperInvariant(key[0]) + key[1..];

    private static IEnumerable<string> Parts(string? s) =>
        (s ?? string.Empty).Split(',').Select(Norm).Where(p => p.Length > 0);

    private static string Norm(string? s) => (s ?? string.Empty).Trim().ToUpperInvariant();

    // Both areas are decimal(10,2) in the book, so compare at that scale.
    public static decimal? Round(decimal? v) => v is null ? null : Math.Round(v.Value, 2, MidpointRounding.AwayFromZero);

    private static string? DifferentText(string? requested, string? book) =>
        requested is not null && requested != Clean(book) ? requested : null;

    private static T? Different<T>(T? requested, T? book) where T : struct, IEquatable<T> =>
        requested.HasValue && !(book.HasValue && requested.Value.Equals(book.Value)) ? requested : null;

    private static string? Text(decimal? v) => v?.ToString("0.##", CultureInfo.InvariantCulture);
    private static string? Text(int? v) => v?.ToString(CultureInfo.InvariantCulture);
    private static string YesNo(bool v) => v ? "Yes" : "No";
}
