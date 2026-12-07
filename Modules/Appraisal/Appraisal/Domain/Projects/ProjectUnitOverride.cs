namespace Appraisal.Domain.Projects;

/// <summary>
/// What the bank's loan system (LOS) should read for one block unit instead of the book value.
/// A small standalone row keyed by ProjectUnitId — deliberately NOT part of the Project aggregate's
/// loading graph, so the appraisal's own data is never touched. A null column means "use the book".
/// Tower- and project-level values (BuildingNumber, BuildingRegisterNumber, BuildingNumberOfFloors,
/// ProjectName) are stored per unit so everything resolves from this one row.
/// RoomNumber and CondoRegistrationNumber override their own book columns independently.
/// </summary>
public class ProjectUnitOverride : Entity<Guid>
{
    public Guid ProjectUnitId { get; private set; }

    public string? ProjectName { get; private set; }
    public string? RoomNumber { get; private set; }
    public string? CondoRegistrationNumber { get; private set; }
    public string? FloorNumber { get; private set; }
    public decimal? UsableArea { get; private set; }
    public string? BuildingNumber { get; private set; }
    public string? BuildingRegisterNumber { get; private set; }
    public int? BuildingNumberOfFloors { get; private set; }
    public string? PlotNumber { get; private set; }
    public string? HouseNumber { get; private set; }
    public decimal? LandArea { get; private set; }
    public int? NumberOfFloors { get; private set; }

    private ProjectUnitOverride()
    {
    }

    public static ProjectUnitOverride Create(Guid projectUnitId) => new()
    {
        Id = Guid.CreateVersion7(),
        ProjectUnitId = projectUnitId
    };

    /// <summary>Replaces every override column with the given (already normalised) values.</summary>
    public void Replace(
        string? projectName, string? roomNumber, string? condoRegistrationNumber, string? floorNumber,
        decimal? usableArea, string? buildingNumber, string? buildingRegisterNumber, int? buildingNumberOfFloors,
        string? plotNumber, string? houseNumber, decimal? landArea, int? numberOfFloors)
    {
        ProjectName = projectName;
        RoomNumber = roomNumber;
        CondoRegistrationNumber = condoRegistrationNumber;
        FloorNumber = floorNumber;
        UsableArea = usableArea;
        BuildingNumber = buildingNumber;
        BuildingRegisterNumber = buildingRegisterNumber;
        BuildingNumberOfFloors = buildingNumberOfFloors;
        PlotNumber = plotNumber;
        HouseNumber = houseNumber;
        LandArea = landArea;
        NumberOfFloors = numberOfFloors;
    }
}
