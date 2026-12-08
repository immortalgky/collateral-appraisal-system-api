using Dapper;

namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// Reads a block book with its book values, overrides and sale status in two queries.
/// Read side of block-unit maintenance: Dapper, no tracked entities.
/// </summary>
public class BlockUnitBookReader(ISqlConnectionFactory connectionFactory)
{
    private const string HeaderSelect = """
        SELECT a.Id AS AppraisalId, a.AppraisalNumber, a.Status,
               p.Id AS ProjectId, p.ProjectType, p.ProjectName, p.Developer
        FROM appraisal.Appraisals a
        LEFT JOIN appraisal.Projects p ON p.AppraisalId = a.Id
        """;

    // Column aliases are read by name into HeaderRow / UnitRow (never by position).
    private const string UnitSql = """
        SELECT pu.Id AS ProjectUnitId, pu.SequenceNumber, pu.TowerName, pt.TowerName AS LinkedTowerName, pu.ModelType,
               pu.CondoRegistrationNumber, pu.RoomNumber, pu.FloorNumber, pu.UsableArea,
               pt.CondoRegistrationNumber AS BuildingRegisterNumber, pt.NumberOfFloors AS BuildingNumberOfFloors,
               pu.PlotNumber, pu.HouseNumber, pu.LandArea, pu.NumberOfFloors,
               pu.IsSold, pu.PurchaseBy, pu.LoanBankName,
               ov.ProjectName AS OvProjectName, ov.RoomNumber AS OvRoomNumber,
               ov.CondoRegistrationNumber AS OvCondoRegistrationNumber, ov.FloorNumber AS OvFloorNumber,
               ov.UsableArea AS OvUsableArea, ov.BuildingNumber AS OvBuildingNumber,
               ov.BuildingRegisterNumber AS OvBuildingRegisterNumber,
               ov.BuildingNumberOfFloors AS OvBuildingNumberOfFloors, ov.PlotNumber AS OvPlotNumber,
               ov.HouseNumber AS OvHouseNumber, ov.LandArea AS OvLandArea, ov.NumberOfFloors AS OvNumberOfFloors
        FROM appraisal.ProjectUnits pu
        LEFT JOIN appraisal.ProjectTowers pt ON pt.Id = pu.ProjectTowerId
        LEFT JOIN appraisal.ProjectUnitOverrides ov ON ov.ProjectUnitId = pu.Id
        WHERE pu.ProjectId = @ProjectId
        ORDER BY pu.SequenceNumber
        """;

    public Task<BlockBookDto> GetByNumberAsync(string appraisalNumber, CancellationToken ct) =>
        LoadAsync($"{HeaderSelect} WHERE a.AppraisalNumber = @Key AND a.IsDeleted = 0",
            appraisalNumber, $"Appraisal {appraisalNumber}", ct);

    public Task<BlockBookDto> GetByIdAsync(Guid appraisalId, CancellationToken ct) =>
        LoadAsync($"{HeaderSelect} WHERE a.Id = @Key AND a.IsDeleted = 0",
            appraisalId, $"Appraisal {appraisalId}", ct);

    /// <summary>404 when the appraisal does not exist; 400 when it is not a Completed block book.</summary>
    private async Task<BlockBookDto> LoadAsync(string headerSql, object key, string label, CancellationToken ct)
    {
        using var connection = connectionFactory.GetOpenConnection();

        var header = await connection.QuerySingleOrDefaultAsync<HeaderRow>(
            new CommandDefinition(headerSql, new { Key = key }, cancellationToken: ct))
            ?? throw new NotFoundException($"{label} was not found.");

        if (header.ProjectId is null)
            throw new BadRequestException($"{label} is not a block appraisal.");
        if (header.Status != AppraisalStatus.Completed.Code)
            throw new BadRequestException($"{label} is not completed; only completed block books can be maintained.");

        var rows = (await connection.QueryAsync<UnitRow>(
            new CommandDefinition(UnitSql, new { ProjectId = header.ProjectId }, cancellationToken: ct))).ToList();

        var isCondo = header.ProjectType == ProjectType.Condo.Code;
        var units = rows.Select(r => ToDto(r, header.ProjectName, isCondo)).ToList();

        return new BlockBookDto(
            header.AppraisalId, header.AppraisalNumber, header.ProjectType!, header.ProjectName, header.Developer,
            header.Status, units.Count, units.Count(u => u.IsSold), units);
    }

    private static BlockUnitDto ToDto(UnitRow r, string? projectName, bool isCondo)
    {
        // Fields that do not belong to the project type stay null so the book and override line up.
        var book = isCondo
            ? new UnitValues(projectName, r.RoomNumber, r.CondoRegistrationNumber, r.FloorNumber, r.UsableArea,
                r.TowerName, r.BuildingRegisterNumber, r.BuildingNumberOfFloors, null, null, null, null)
            : new UnitValues(projectName, null, null, null, r.UsableArea, null, null, null,
                r.PlotNumber, r.HouseNumber, r.LandArea, r.NumberOfFloors);

        var ov = new UnitValues(
            r.OvProjectName, r.OvRoomNumber, r.OvCondoRegistrationNumber, r.OvFloorNumber, r.OvUsableArea,
            r.OvBuildingNumber, r.OvBuildingRegisterNumber, r.OvBuildingNumberOfFloors,
            r.OvPlotNumber, r.OvHouseNumber, r.OvLandArea, r.OvNumberOfFloors);

        return new BlockUnitDto(
            r.ProjectUnitId, r.SequenceNumber, r.TowerName ?? r.LinkedTowerName, r.ModelType, book, ov,
            r.IsSold, r.PurchaseBy, r.LoanBankName);
    }

    private sealed class HeaderRow
    {
        public Guid AppraisalId { get; set; }
        public string AppraisalNumber { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public Guid? ProjectId { get; set; }
        public string? ProjectType { get; set; }
        public string? ProjectName { get; set; }
        public string? Developer { get; set; }
    }

    private sealed class UnitRow
    {
        public Guid ProjectUnitId { get; set; }
        public int SequenceNumber { get; set; }
        public string? TowerName { get; set; }
        public string? LinkedTowerName { get; set; }
        public string? ModelType { get; set; }
        public string? CondoRegistrationNumber { get; set; }
        public string? RoomNumber { get; set; }
        public string? FloorNumber { get; set; }
        public decimal? UsableArea { get; set; }
        public string? BuildingRegisterNumber { get; set; }
        public int? BuildingNumberOfFloors { get; set; }
        public string? PlotNumber { get; set; }
        public string? HouseNumber { get; set; }
        public decimal? LandArea { get; set; }
        public int? NumberOfFloors { get; set; }
        public bool IsSold { get; set; }
        public string? PurchaseBy { get; set; }
        public string? LoanBankName { get; set; }
        public string? OvProjectName { get; set; }
        public string? OvRoomNumber { get; set; }
        public string? OvCondoRegistrationNumber { get; set; }
        public string? OvBuildingNumber { get; set; }
        public string? OvFloorNumber { get; set; }
        public decimal? OvUsableArea { get; set; }
        public string? OvBuildingRegisterNumber { get; set; }
        public int? OvBuildingNumberOfFloors { get; set; }
        public string? OvPlotNumber { get; set; }
        public string? OvHouseNumber { get; set; }
        public decimal? OvLandArea { get; set; }
        public int? OvNumberOfFloors { get; set; }
    }
}
