using Appraisal.Application.Services;
using Appraisal.Domain.Projects;
using Appraisal.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Appraisal.Tests.Application.Services;

/// <summary>
/// A block reappraisal is seeded from the previous appraisal's own book: its units, sale status and
/// unit-level overrides. The seeded unit shape must follow the new project's own type, or a Condo
/// reappraisal builds land-and-building units and ImportUnits crashes while linking towers.
/// </summary>
public class AppraisalCreationServiceSeedUnitsTests
{
    private readonly AppraisalDbContext _db = new(
        new DbContextOptionsBuilder<AppraisalDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    // The seed only touches dbContext, unitOfWork and logger; the rest are never used.
    private AppraisalCreationService CreateService() => new(
        null!, Substitute.For<IAppraisalUnitOfWork>(), _db, null!,
        NullLogger<AppraisalCreationService>.Instance, null!, null!, null!, null!);

    private static ProjectUnit CondoUnit(
        int seq = 1, string? room = "301", string? reg = "1/2567", string floor = "3", int level = 3, string tower = "A") =>
        ProjectUnit.CreateCondo(Guid.NewGuid(), Guid.NewGuid(), seq, floor, level, tower, reg, room, "TypeA", 35m, 2_000_000m);

    private static ProjectUnit PlotUnit(int seq = 1) =>
        ProjectUnit.CreateLandAndBuilding(Guid.NewGuid(), Guid.NewGuid(), seq, "P1", "9/1", "H1", 2, 50m, 120m, 3_000_000m);

    private static IReadOnlyDictionary<Guid, ProjectUnitOverride> NoOverrides =>
        new Dictionary<Guid, ProjectUnitOverride>();

    private static ProjectUnitOverride Override(
        ProjectUnit unit, string? room = null, string? floor = null, decimal? area = null,
        string? plot = null, string? house = null, decimal? landArea = null, int? floors = null,
        string? reg = null, string? building = null)
    {
        var ov = ProjectUnitOverride.Create(unit.Id);
        ov.Replace(null, room, reg, floor, area, building, null, null, plot, house, landArea, floors);
        return ov;
    }

    private static Task Seed(AppraisalCreationService service, Project project, ProjectType priorType,
        IReadOnlyList<ProjectUnit> units, params ProjectUnitOverride[] overrides) =>
        service.SeedProjectUnitsAsync(project, priorType, units,
            overrides.ToDictionary(o => o.ProjectUnitId), Guid.NewGuid(), CancellationToken.None);

    [Fact]
    public async Task CondoProject_SeedsLinkedCondoUnits()
    {
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);

        await Seed(CreateService(), project, ProjectType.Condo, [CondoUnit()]);

        var unit = Assert.Single(project.Units);
        Assert.Equal("A", unit.TowerName);
        Assert.NotNull(unit.ProjectTowerId);
        Assert.NotNull(unit.ProjectModelId);
    }

    [Fact]
    public async Task PriorTypeDiffersFromProjectType_SeedsNothingAndDoesNotThrow()
    {
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);

        await Seed(CreateService(), project, ProjectType.LandAndBuilding, [PlotUnit()]);

        Assert.Empty(project.Units);
    }

    [Fact]
    public async Task LandPriorIntoLandAndBuildingProject_StillSeeds()
    {
        var project = Project.Create(Guid.NewGuid(), ProjectType.LandAndBuilding);

        await Seed(CreateService(), project, ProjectType.Land, [PlotUnit()]);

        Assert.Single(project.Units);
    }

    private List<ProjectUnitOverride> SeededOverrides() => _db.ProjectUnitOverrides.Local.ToList();

    [Fact]
    public async Task CondoBookValues_AreCopiedUnchanged_EvenWhenOverridesExist()
    {
        var unit = CondoUnit(1, room: "301", reg: "1/2567", floor: "3", level: 3);
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);

        await Seed(CreateService(), project, ProjectType.Condo, [unit],
            Override(unit, room: "R-1", reg: "CR-9", floor: "7", area: 99m, building: "Building 9"));

        var seeded = Assert.Single(project.Units);
        Assert.Equal(("301", "1/2567", "3", 3, "A", 35m),
            (seeded.RoomNumber, seeded.CondoRegistrationNumber, seeded.FloorNumber, seeded.FloorLevel, seeded.TowerName, seeded.UsableArea));
    }

    [Fact]
    public async Task LandBookValues_AreCopiedUnchanged_EvenWhenOverridesExist()
    {
        var unit = PlotUnit();
        var project = Project.Create(Guid.NewGuid(), ProjectType.LandAndBuilding);

        await Seed(CreateService(), project, ProjectType.LandAndBuilding, [unit],
            Override(unit, area: 99m, plot: "P-9", house: "7/7", landArea: 61m, floors: 9));

        var seeded = Assert.Single(project.Units);
        Assert.Equal(("P1", "9/1", 50m, 120m, 2), (seeded.PlotNumber, seeded.HouseNumber, seeded.LandArea, seeded.UsableArea, seeded.NumberOfFloors));
    }

    [Fact]
    public async Task OverrideRows_AreCopiedOneToOne_ToTheNewUnits_AndAUnitWithoutOneGetsNone()
    {
        var withOverride = CondoUnit(1, room: "301", reg: "1/2567");
        var without = CondoUnit(2, room: "302", reg: "2/2567");
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);
        var source = ProjectUnitOverride.Create(withOverride.Id);
        source.Replace("Proj", "R-1", "CR-9", "7", 40m, "Building 9", "REG-1", 12, "P-9", "7/7", 61m, 3);

        await Seed(CreateService(), project, ProjectType.Condo, [withOverride, without], source);

        var newUnits = project.Units.OrderBy(u => u.SequenceNumber).ToList();
        var copy = Assert.Single(SeededOverrides());
        Assert.Equal(newUnits[0].Id, copy.ProjectUnitId);
        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal(
            ("Proj", "R-1", "CR-9", "7", 40m, "Building 9", "REG-1", 12, "P-9", "7/7", 61m, 3),
            (copy.ProjectName, copy.RoomNumber, copy.CondoRegistrationNumber, copy.FloorNumber, copy.UsableArea,
                copy.BuildingNumber, copy.BuildingRegisterNumber, copy.BuildingNumberOfFloors, copy.PlotNumber,
                copy.HouseNumber, copy.LandArea, copy.NumberOfFloors));
        Assert.DoesNotContain(SeededOverrides(), o => o.ProjectUnitId == newUnits[1].Id);
        Assert.Empty(_db.ProjectUnitChangeHistories.Local);
    }

    [Fact]
    public async Task SaleStatus_IsCarried_AndAUnrecordedLoanBankOrMethodStaysSoldWithoutThrowing()
    {
        var cash = CondoUnit(1, room: "1");
        cash.SetSaleInfo(true, UnitPurchaseMethod.Cash, null);
        var loan = CondoUnit(2, room: "2");
        loan.SetSaleInfo(true, UnitPurchaseMethod.Loan, "KBank");
        var noMethod = CondoUnit(3, room: "3");
        noMethod.MarkSoldByReappraisal();
        var unsold = CondoUnit(4, room: "4");
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);

        await Seed(CreateService(), project, ProjectType.Condo, [cash, loan, noMethod, unsold]);

        var seeded = project.Units.OrderBy(u => u.SequenceNumber).ToList();
        Assert.Equal((true, UnitPurchaseMethod.Cash, (string?)null), (seeded[0].IsSold, seeded[0].PurchaseBy, seeded[0].LoanBankName));
        Assert.Equal((true, UnitPurchaseMethod.Loan, "KBank"), (seeded[1].IsSold, seeded[1].PurchaseBy, seeded[1].LoanBankName));
        Assert.Equal((true, (UnitPurchaseMethod?)null), (seeded[2].IsSold, seeded[2].PurchaseBy));
        Assert.False(seeded[3].IsSold);
    }

    [Fact]
    public async Task SeedFromPrior_ReadsThePriorProjectAndCopiesItsOverrideRowFromTheDatabase()
    {
        var prevAppraisalId = Guid.NewGuid();
        var prior = Project.Create(prevAppraisalId, ProjectType.Condo);
        _db.Projects.Add(prior);
        var priorUnit = ProjectUnit.CreateCondo(prior.Id, Guid.NewGuid(), 1, "3", 3, "A", null, "301", "TypeA", 35m, 1m);
        _db.ProjectUnits.Add(priorUnit);
        _db.ProjectUnitOverrides.Add(Override(priorUnit, room: "R-1"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);
        await CreateService().SeedProjectUnitsFromPriorAsync(project, prevAppraisalId, CancellationToken.None);

        var seeded = Assert.Single(project.Units);
        Assert.Equal("301", seeded.RoomNumber);
        var copy = Assert.Single(SeededOverrides().Where(o => o.ProjectUnitId == seeded.Id));
        Assert.Equal("R-1", copy.RoomNumber);
    }

    [Fact]
    public async Task SeedFromPrior_PriorWithoutAProject_SeedsNothing()
    {
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);

        await CreateService().SeedProjectUnitsFromPriorAsync(project, Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(project.Units);
    }
}
