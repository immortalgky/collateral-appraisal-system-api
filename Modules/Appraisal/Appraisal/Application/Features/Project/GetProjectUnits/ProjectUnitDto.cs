namespace Appraisal.Application.Features.Project.GetProjectUnits;

/// <summary>
/// DTO for a project unit.
/// Condo-side fields (FloorNumber, FloorLevel, TowerName, CondoRegistrationNumber, RoomNumber) will be null for LB units.
/// LB-side fields (PlotNumber, HouseNumber, NumberOfFloors, LandArea) will be null for Condo units.
/// </summary>
public record ProjectUnitDto(
    Guid Id,
    Guid ProjectId,
    Guid UploadBatchId,
    int SequenceNumber,
    // Common
    string? ModelType,
    decimal? UsableArea,
    decimal? SellingPrice,
    // Condo-side
    string? FloorNumber,
    int? FloorLevel,
    string? TowerName,
    string? CondoRegistrationNumber,
    string? RoomNumber,
    // LB-side
    string? PlotNumber,
    string? HouseNumber,
    int? NumberOfFloors,
    decimal? LandArea,
    // Sold units are listed alongside the rest, so the caller needs this to tell them apart.
    bool IsSold,
    // Master rows, so callers can group units by tower/model without matching on names (which can be renamed or repeat).
    Guid? ProjectTowerId,
    Guid? ProjectModelId
);
