namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// The twelve values LOS can read for a block unit. Used both for the book (what the appraisal holds)
/// and for the override (null = use the book). Fields that do not apply to the project type stay null.
/// Condo: RoomNumber (the unit's own room) and CondoRegistrationNumber (the registered condo-unit number) are
/// separate fields, each overriding only its own book column; BuildingNumber is the tower / building name
/// (book = ProjectUnits.TowerName).
/// </summary>
public record UnitValues(
    string? ProjectName,
    string? RoomNumber,
    string? CondoRegistrationNumber,
    string? FloorNumber,
    decimal? UsableArea,
    string? BuildingNumber,
    string? BuildingRegisterNumber,
    int? BuildingNumberOfFloors,
    string? PlotNumber,
    string? HouseNumber,
    decimal? LandArea,
    int? NumberOfFloors)
{
    public static readonly UnitValues Empty = new(null, null, null, null, null, null, null, null, null, null, null, null);
}

public record UnitSale(bool IsSold, string? PurchaseBy, string? LoanBankName);

public record BlockUnitDto(
    Guid ProjectUnitId,
    int SequenceNumber,
    string? TowerName,
    string? ModelType,
    UnitValues Book,
    UnitValues Override,
    bool IsSold,
    string? PurchaseBy,
    string? LoanBankName)
{
    public UnitSale Sale => new(IsSold, PurchaseBy, LoanBankName);
}

public record BlockBookDto(
    Guid AppraisalId,
    string AppraisalNumber,
    string ProjectType,
    string? ProjectName,
    string? Developer,
    string Status,
    int TotalUnits,
    int SoldUnits,
    IReadOnlyList<BlockUnitDto> Units);

// ----- PUT body -----

public record SaveBlockUnitsRequest(IReadOnlyList<SaveBlockUnitItem> Units);

public record SaveBlockUnitItem(Guid ProjectUnitId, UnitValues? Override, UnitSale? Sale);

// ----- Excel preview -----

public record ExcelChangeDto(
    Guid ProjectUnitId, int SequenceNumber, string UnitLabel, string Field, string? From, string? To);

public record ExcelErrorDto(int? Row, string Message);

public record PreviewBlockUnitsExcelResult(
    IReadOnlyList<ExcelChangeDto> Changes, IReadOnlyList<ExcelErrorDto> Errors);

public record ApplyBlockUnitsExcelResult(int ChangedUnits, int ChangedFields);

// ----- History -----

public record BlockUnitHistoryDto(
    string Field, string? OldValue, string? NewValue, string ChangedBy, DateTime ChangedOn, string Source);

// ----- Edit planning (pure, no I/O) -----

/// <summary>One unit's requested end state. Sale null = leave the sale status alone. Row is set for Excel edits.</summary>
public record UnitEdit(Guid ProjectUnitId, UnitValues Override, UnitSale? Sale, int? Row = null);

public record FieldChange(string Field, string? From, string? To);

public record PlanError(int? Row, string Message);

public record UnitPlan(
    BlockUnitDto Unit,
    UnitValues NewOverride,
    UnitSale NewSale,
    bool OverrideChanged,
    bool SaleChanged,
    IReadOnlyList<FieldChange> Changes);

public record EditPlan(IReadOnlyList<UnitPlan> Plans, IReadOnlyList<PlanError> Errors);
