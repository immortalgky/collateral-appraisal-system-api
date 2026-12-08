using Appraisal.Application.Features.Project.UploadBlockReappraisalUnits;
using Appraisal.Application.Features.Project.UploadProjectUnits;
using Appraisal.Domain.Projects;
using Appraisal.Tests.Application.Features.ImportProjectUnitPrices;
using Shared.Exceptions;

namespace Appraisal.Tests.Application.Features.BlockCondo;

/// <summary>
/// Condo unit floor: FloorNumber is the printed name ("12A"), FloorLevel is the int that only drives the
/// floor-increment price. Covers the Excel rules, the increment and the re-match diff.
/// </summary>
public class CondoUnitFloorTests
{
    private static readonly string[] Rest = ["Tower Name", "Registration Number", "Room Number", "Model Type", "Usable Area", "Selling Price"];

    private static MemoryStream Sheet(string[] floorHeaders, params object?[][] floorCells) =>
        PriceSheet.Build(
            [.. floorHeaders, .. Rest],
            floorCells.Select(f => (object?[])[.. f, "A", "1/2567", "R" + f[0], "T1", 30m, 1_000_000m]).ToArray());

    private static ProjectUnit ParseOne(MemoryStream file) =>
        Assert.Single(ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

    [Fact]
    public void Parse_WholeFloorNumberAndBlankLevel_LevelIsTheNumber()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], ["12", null]);

        var unit = ParseOne(file);

        Assert.Equal("12", unit.FloorNumber);
        Assert.Equal(12, unit.FloorLevel);
    }

    [Theory]
    [InlineData("12A", 13)]   // the name skips or adds a letter: the appraiser says the real level
    [InlineData("14", 13)]    // a numbered floor that is not the 14th storey (13 is skipped)
    public void Parse_FloorNumberAndLevel_KeepsBoth(string number, int level)
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [number, level]);

        var unit = ParseOne(file);

        Assert.Equal(number, unit.FloorNumber);
        Assert.Equal(level, unit.FloorLevel);
    }

    [Fact]
    public void Parse_TextFloorNumberWithoutLevel_RejectsTheRowByNumber()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], ["3", null], ["12A", null]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 3: Floor Number \"12A\" is not a whole number, so Floor Level is required.", ex.Message);
    }

    [Fact]
    public void Parse_LevelWithoutFloorNumber_Rejects()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [null, 13]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 2: Floor Number is required when Floor Level is given.", ex.Message);
    }

    [Fact]
    public void Parse_LevelNotAWholeNumber_Rejects()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], ["12A", "thirteen"]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 2: Floor Level must be a whole number.", ex.Message);
    }

    [Fact]
    public void Parse_FloorNumberLongerThan10Characters_Rejects()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [new string('9', 11), 5]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 2: Floor Number must be at most 10 characters.", ex.Message);
    }

    [Theory]
    [InlineData("G", 0)]
    [InlineData("G", -1)]
    public void Parse_LevelBelowOne_Rejects(string number, int level)
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [number, level]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 2: Floor Level must be 1 or higher.", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Parse_FloorNumberBelowOneWithBlankLevel_Rejects(string number)
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [number, null]);

        var ex = Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));

        Assert.Contains("Row 2: Floor Number must be 1 or higher when Floor Level is blank.", ex.Message);
    }

    [Fact]
    public void Parse_GroundFloorAsGWithLevelOne_Loads()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], ["G", 1]);

        var unit = ParseOne(file);

        Assert.Equal("G", unit.FloorNumber);
        Assert.Equal(1, unit.FloorLevel);
    }

    [Fact]
    public void Parse_BothBlank_NoFloor_ButTheRoomStillLoads()
    {
        using var file = Sheet(["Floor Number", "Floor Level"], new object?[] { null, null });

        var unit = ParseOne(file);

        Assert.Null(unit.FloorNumber);
        Assert.Null(unit.FloorLevel);
    }

    [Theory]
    [InlineData("05", "5")]
    [InlineData("+5", "5")]
    public void Parse_WholeFloorNumberWithoutLevel_IsStoredCanonically(string typed, string stored)
    {
        using var file = Sheet(["Floor Number", "Floor Level"], [typed, null]);

        var unit = ParseOne(file);

        Assert.Equal(stored, unit.FloorNumber);
        Assert.Equal(5, unit.FloorLevel);
    }

    [Theory]
    [InlineData("12A", 13, "12A (13)")]
    [InlineData("14", 13, "14 (13)")]
    [InlineData("12", 12, "12")]
    [InlineData("12A", null, "12A")]
    [InlineData(null, null, null)]
    public void FormatFloor_ShowsTheLevelOnlyWhenItDiffersFromTheName(string? number, int? level, string? expected) =>
        Assert.Equal(expected, ProjectUnit.FormatFloor(number, level));

    [Fact]
    public void AttributesDiffer_Condo_IgnoresCaseAndSurroundingSpacesInFloorNumber()
    {
        var existing = ProjectUnit.CreateCondo(Guid.NewGuid(), Guid.Empty, 1, "12a", 13, "A", roomNumber: "101", modelType: "T1");
        var incoming = ProjectUnit.CreateCondo(Guid.NewGuid(), Guid.Empty, 1, " 12A ", 13, "A", roomNumber: "101", modelType: "T1");

        Assert.False(BlockReappraisalMatcher.AttributesDiffer(existing, incoming, ProjectType.Condo, out _));
    }

    [Fact]
    public void Parse_OldFloorHeaderAndNoLevelColumn_StillWorks()
    {
        using var file = Sheet(["Floor"], ["7"]);

        var unit = ParseOne(file);

        Assert.Equal("7", unit.FloorNumber);
        Assert.Equal(7, unit.FloorLevel);
    }

    [Fact]
    public void Parse_OldFloorHeaderWithTextFloor_NoLongerBecomesZeroSilently()
    {
        using var file = Sheet(["Floor"], ["12A"]);

        Assert.Throws<BadRequestException>(() => ProjectUnitExcelParser.ParseCondoExcel(file, Guid.NewGuid()));
    }

    [Fact]
    public void CalculateUnitPrices_FloorIncrementReadsFloorLevel_NotTheName()
    {
        var project = Project.Create(Guid.NewGuid(), ProjectType.Condo);
        // +15,000 for every storey above the first.
        project.SetCondoPricingAssumption(null, null, null, null, null, null, 1, 15_000m, forceSalePercentage: null);
        project.ImportUnits("units.xlsx", null,
            [ProjectUnit.CreateCondo(project.Id, Guid.Empty, 1, floorNumber: "12A", floorLevel: 13, towerName: "A",
                roomNumber: "101", modelType: "T1", usableArea: 10m)]);
        var modelId = project.Models.Single().Id;

        var price = Assert.Single(project.CalculateUnitPrices(
            new Dictionary<Guid, ProjectUnitPrice>(),
            new Dictionary<Guid, decimal?> { [modelId] = 40_000m },
            new Dictionary<string, decimal>(),
            forceSalePercentage: 70m));

        Assert.Equal(180_000m, price.PriceIncrementPerFloor);   // (13 - 1) x 15,000
        Assert.Equal(580_000m, price.TotalAppraisalValueRounded);
    }

    [Theory]
    [InlineData("12A", 13, "12A", 13, false)]
    [InlineData("12A", 13, "12B", 13, true)]    // only the printed name changed
    [InlineData("12A", 13, "12A", 14, true)]    // only the level changed
    [InlineData(null, null, "5", 5, true)]
    public void AttributesDiffer_Condo_ReportsFloorWhenEitherFieldChanges(
        string? oldNumber, int? oldLevel, string? newNumber, int? newLevel, bool differs)
    {
        var existing = ProjectUnit.CreateCondo(Guid.NewGuid(), Guid.Empty, 1, oldNumber, oldLevel, "A", roomNumber: "101",
            modelType: "T1", usableArea: 30m, sellingPrice: 1m);
        var incoming = ProjectUnit.CreateCondo(Guid.NewGuid(), Guid.Empty, 1, newNumber, newLevel, "A", roomNumber: "101",
            modelType: "T1", usableArea: 30m, sellingPrice: 1m);

        Assert.Equal(differs, BlockReappraisalMatcher.AttributesDiffer(existing, incoming, ProjectType.Condo, out var diff));
        Assert.Equal(differs ? ["floor"] : [], diff);
    }
}
