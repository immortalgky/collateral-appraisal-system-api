using FluentAssertions;
using Integration.Application.Features.AppraisalResults.GetAppraisalResult;

namespace Integration.Tests;

/// <summary>
/// Overrides (appraisal.ProjectUnitOverrides) reach LOS through BlockUnitSelect: the SQL returns
/// EFFECTIVE values, so the key match and both result mappers see the override, never the book value.
/// </summary>
public class BlockUnitOverrideTests
{
    private static readonly ProjectRow Condo = new(Guid.NewGuid(), "U", ProjectName: "Book Project");
    private static readonly ProjectRow LandBuilding = new(Guid.NewGuid(), "LB", ProjectName: "Book Project");

    private static BlockUnitRow Unit(
        string? roomNumber = null, string? unitRoomNo = null, string? plotNumber = null,
        string? projectName = null, int? towerFloors = null, int? numberOfFloors = null,
        string towerName = "Tower A") =>
        new(Guid.NewGuid(), roomNumber, "12A", 12, towerName, plotNumber, "99/1", numberOfFloors,
            400m, 35m, 1_000_000m, unitRoomNo, "CR-NEW", towerFloors, 3, "01", null,
            null, null, null, projectName);

    [Fact]
    public void LookupSql_JoinsOverrides_AndFiltersOnEffectiveValuesOnly()
    {
        var room = GetAppraisalResultSql.BlockUnitByRoomFloor;
        room.Should().Contain("LEFT JOIN appraisal.ProjectUnitOverrides o ON o.ProjectUnitId = pu.Id");
        // Each room spelling is overridden by its own column only.
        room.Should().Contain("COALESCE(o.CondoRegistrationNumber, pu.CondoRegistrationNumber) IN @RoomNumbers");
        room.Should().Contain("COALESCE(o.RoomNumber, pu.RoomNumber) IN @RoomNumbers");
        room.Should().Contain("COALESCE(o.FloorNumber, pu.FloorNumber) = @Floor");
        room.Should().Contain("COALESCE(o.CondoRegistrationNumber, pu.CondoRegistrationNumber) AS UnitRoomNo");
        room.Should().Contain("COALESCE(o.RoomNumber, pu.RoomNumber) AS RoomNumber");
        room.Should().Contain("COALESCE(o.BuildingNumber, pu.TowerName) AS TowerName");
        room.Should().NotContain("AND pu.FloorNumber = @Floor");

        var plot = GetAppraisalResultSql.BlockUnitByPlot;
        plot.Should().Contain("COALESCE(o.PlotNumber, pu.PlotNumber) IN @PlotNumbers");
        plot.Should().NotContain("AND pu.PlotNumber IN");
    }

    [Fact]
    public void MatchesKey_RoomOverride_LeavesTheOtherSpellingsBookValueAnswering()
    {
        // RoomNumber overridden to 9/9; the registered condo-unit number is still the book's CR-002.
        var roomOverridden = Unit(roomNumber: "9/9", unitRoomNo: "CR-002");

        AppraisalResultBuilder.MatchesKey(roomOverridden, "9/9", Condo).Should().BeTrue();
        AppraisalResultBuilder.MatchesKey(roomOverridden, "CR-002", Condo).Should().BeTrue();
        AppraisalResultBuilder.MatchesKey(roomOverridden, "A-502", Condo).Should().BeFalse(); // the replaced book room

        // And the other way round: CondoRegistrationNumber overridden, the book room still answers.
        var regOverridden = Unit(roomNumber: "A-502", unitRoomNo: "CR-NEW");
        AppraisalResultBuilder.MatchesKey(regOverridden, "CR-NEW", Condo).Should().BeTrue();
        AppraisalResultBuilder.MatchesKey(regOverridden, "A-502", Condo).Should().BeTrue();
        AppraisalResultBuilder.MatchesKey(regOverridden, "CR-002", Condo).Should().BeFalse();
    }

    [Fact]
    public void MatchesKey_OverriddenPlot_IsFoundByTheOverrideOnly()
    {
        var unit = Unit(plotNumber: "P-77");

        AppraisalResultBuilder.MatchesKey(unit, " p-77 ", LandBuilding).Should().BeTrue();
        AppraisalResultBuilder.MatchesKey(unit, "P-1", LandBuilding).Should().BeFalse();
    }

    [Fact]
    public void V2Collateral_BuildingNo_IsTheEffectiveBuildingNumber_AndRoomNoPrefersTheCondoRegistration()
    {
        // The SQL returns COALESCE(o.BuildingNumber, pu.TowerName) as TowerName.
        var unit = Unit(roomNumber: "A-502", unitRoomNo: "CR-002", towerName: "Building 7");

        var c = AppraisalResultBuilder.BuildBlockCollateral(Condo, unit, isCompleted: true);

        c.BuildingNo.Should().Be("Building 7");
        c.RoomNo.Should().Be("CR-002"); // today's rule on effective values: CondoReg ?? Room
        AppraisalResultBuilder.BuildBlockCollateral(Condo, Unit(roomNumber: "A-502"), true)
            .RoomNo.Should().Be("A-502");
    }

    [Fact]
    public void V2Collateral_ReportsEffectiveValues_AndPerUnitProjectName()
    {
        var withOverride = Unit(unitRoomNo: "9/9", projectName: "LOS Project", towerFloors: 30);
        var withoutOverride = Unit(unitRoomNo: "9/9");

        var c = AppraisalResultBuilder.BuildBlockCollateral(Condo, withOverride, isCompleted: true);

        c.RoomNo.Should().Be("9/9");
        c.CondoRegistrationNumber.Should().Be("CR-NEW");
        c.TotalFloor.Should().Be(30);
        c.BuildingNo.Should().Be("Tower A");
        c.ProjectName.Should().Be("LOS Project");
        AppraisalResultBuilder.BuildBlockCollateral(Condo, withoutOverride, true)
            .ProjectName.Should().Be("Book Project");
    }
}
