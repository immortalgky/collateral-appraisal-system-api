using System.Data;
using FluentAssertions;
using Reporting.Application.Providers.Sections;
using Reporting.Tests.Infrastructure;

namespace Reporting.Tests;

/// <summary>The block book prints what the block screens store: the project's own fields and a condo model's details, parameter codes decoded to Thai.</summary>
public class BlockBookDetailTests
{
    private static DataTable T(params (string Name, Type Type)[] columns)
    {
        var t = new DataTable();
        foreach (var (name, type) in columns) t.Columns.Add(name, type);
        return t;
    }

    private static object V(object? o) => o ?? DBNull.Value;

    private static async Task<Reporting.Application.Models.Sections.BlockBookSection> LoadAsync(string projectType, bool twoModels = false, string?[]? remarkTexts = null)
    {
        var p = T(("Group", typeof(string)), ("Code", typeof(string)), ("Description", typeof(string)));
        void P(string g, string c, string d) => p.Rows.Add(g, c, d);
        P("LandOffice", "001", "กรุงเทพมหานคร สาขาบางเขน");
        P("BuildingCondition", "02", "ปานกลาง");
        P("BuildingForm", "03", "Very Good");
        P("ConstructionMaterials", "02", "Good");
        P("Decoration", "01", "ที่อยู่อาศัยตกแต่งพร้อมอยู่");
        P("Roof", "01", "คอนกรีตเสริมเหล็ก"); P("Roof", "99", "อื่นๆ");
        P("RoadSurface", "05", "ลาดยาง");
        P("DocumentValidation", "01", "ถูกต้องตรงกัน");
        P("RoomLayout", "02", "1 Bedroom");
        P("FloorType", "01", "ปกติ"); P("FloorStructure", "01", "คอนกรีตเสริมเหล็ก"); P("FloorStructure", "99", "อื่นๆ"); P("FloorSurface", "08", "ลามิเนต"); P("FloorSurface", "03", "กระเบื้อง");
        P("Landfill", "02", "ถมแล้ว"); P("LandEntranceExit", "02", "ทางสาธารณะ"); P("PlotLocation", "18", "แปลงกลาง"); P("LandUse", "01", "ที่อยู่อาศัย");
        P("BuildingStyle", "02", "ดี"); P("BuildingCondition", "02", "ปานกลาง"); P("BuildingForm", "03", "Very Good");
        P("GroundFlooringMaterials", "01", "หินอ่อน"); P("UpperFlooringMaterials", "02", "ไม้");

        var project = T(("Id", typeof(Guid)), ("ProjectType", typeof(string)), ("ProjectName", typeof(string)), ("ProjectDescription", typeof(string)), ("NumberOfPhase", typeof(int)),
            ("LandOffice", typeof(string)), ("BuiltOnTitleDeedNumber", typeof(string)), ("Remark", typeof(string)), ("IsUnderConstruction", typeof(bool)));
        project.Rows.Add(Guid.NewGuid(), projectType, "วันเวลา", "คอนโดริมน้ำ", 2, "001", "24159, 24160", "หมายเหตุโครงการ", true);

        var models = T(("Id", typeof(Guid)), ("ModelName", typeof(string)), ("StartingPriceMin", typeof(decimal)), ("StartingPriceMax", typeof(decimal)), ("UsableAreaMin", typeof(decimal)),
            ("UsableAreaMax", typeof(decimal)), ("StandardUsableArea", typeof(decimal)), ("HasMezzanine", typeof(bool)), ("Remark", typeof(string)), ("TowerName", typeof(string)),
            ("RoomLayoutType", typeof(string)), ("GroundFloorMaterialType", typeof(string)), ("UpperFloorMaterialType", typeof(string)), ("UnitCount", typeof(int)),
            ("BuildingStyleType", typeof(string)), ("TowerConditionType", typeof(string)), ("TowerBuildingAge", typeof(int)),
            ("TowerBuildingFormType", typeof(string)), ("TowerRoadSurfaceType", typeof(string)));
        models.Rows.Add(Guid.NewGuid(), "1 Br.", 6390000m, 8940000m, 46.8m, 50.3m, 46.8m, false, "หมายเหตุแบบ", "A", "02", "01", "02", 3, "02", "02", 5, "03", "05");

        var surfaces = T(("ProjectModelId", typeof(Guid)), ("FromFloorNumber", typeof(int)), ("ToFloorNumber", typeof(int)), ("FloorType", typeof(string)),
            ("FloorStructureType", typeof(string)), ("FloorStructureTypeOther", typeof(string)), ("FloorSurfaceType", typeof(string)), ("FloorSurfaceTypeOther", typeof(string)));
        var modelId = (Guid)models.Rows[0]["Id"];
        surfaces.Rows.Add(modelId, 1, 1, "01", "01", DBNull.Value, "03", DBNull.Value);
        surfaces.Rows.Add(modelId, 2, 3, "01", "[\"99\"]", "ไม้เทียม", "08", DBNull.Value);

        var remarks = T(("ModelId", typeof(Guid)), ("Remark", typeof(string)));
        if (twoModels)
        {
            // a second, blank-named model with a description; both models carry an analysis remark
            models.Columns.Add("ModelDescription", typeof(string));
            models.Rows.Add(Guid.NewGuid(), " ", 1m, 1m, 1m, 1m, 1m, false, "r", "A", "02", "01", "02", 1, "02", "02", 5, "03", "05", "บ้านเดี่ยว");
            remarkTexts ??= ["เหตุผลแรก", "เหตุผลสอง"];
        }
        // the remark rows come back in the DB's order, not the book's: added here in REVERSE model order
        for (var i = (remarkTexts?.Length ?? 0) - 1; i >= 0; i--)
            if (remarkTexts![i] is { } text)
                remarks.Rows.Add(models.Rows[i]["Id"], text);

        var land = T(("Id", typeof(Guid)), ("RoadSurfaceType", typeof(string)), ("LandFillType", typeof(string)), ("RoadFrontage", typeof(decimal)), ("LandEntranceExitType", typeof(string)),
            ("PlotLocationType", typeof(string)), ("LandUseType", typeof(string)));
        land.Rows.Add(Guid.NewGuid(), "05", "02", 45m, "[\"02\"]", "[\"18\"]", "[\"01\"]");

        var ds = new DataSet();
        foreach (var t in new[] { p, project, land, T(("X", typeof(int))), models, T(("X", typeof(int))), T(("X", typeof(int))), T(("X", typeof(int))), remarks, surfaces })
            ds.Tables.Add(t);
        var f = new FakeSqlConnectionFactory();
        f.SetMultiResult(ds);
        return (await BlockBookSectionLoader.LoadAsync(f.GetOpenConnection(), Guid.NewGuid(), d => d, CancellationToken.None))!;
    }

    [Fact]
    public async Task The_project_prints_its_own_fields_decoded()
    {
        var pj = (await LoadAsync("U")).Project;

        pj.Description.Should().Be("คอนโดริมน้ำ");
        pj.ConstructionStatus.Should().Be("อยู่ระหว่างก่อสร้าง");
        pj.NumberOfPhase.Should().Be(2);
        pj.LandOffice.Should().Be("กรุงเทพมหานคร สาขาบางเขน");
        pj.BuiltOnTitleDeedNumber.Should().Be("24159, 24160");
        pj.Remark.Should().Be("หมายเหตุโครงการ");
    }

    [Fact]
    public async Task A_condo_model_carries_its_tower_name_range_and_floor_parts()
    {
        var m = (await LoadAsync("U")).Models.Single();
        m.TowerName.Should().Be("A");
        (m.StartingPriceMin, m.StartingPriceMax).Should().Be((6390000m, 8940000m));
        (m.UsableAreaMin, m.UsableAreaMax, m.StandardUsableArea).Should().Be((46.8m, 50.3m, 46.8m));
        m.HasMezzanine.Should().BeFalse();
        m.RoomLayout.Should().Be("1 Bedroom");
        (m.GroundFloorMaterial, m.UpperFloorMaterial).Should().Be(("หินอ่อน", "ไม้"));
        m.Remark.Should().Be("หมายเหตุแบบ");
    }

    [Fact]
    public async Task A_house_model_decodes_its_floor_surfaces_like_a_buildings_floors()
    {
        var floors = (await LoadAsync("LB")).Models.Single().Floors;

        floors.Select(f => (f.FromFloor, f.ToFloor, f.FloorType, f.FloorStructure, f.FloorSurface)).Should().Equal(
            (1, 1, "ปกติ", "คอนกรีตเสริมเหล็ก", "กระเบื้อง"),
            (2, 3, "ปกติ", "ไม้เทียม", "ลามิเนต"));   // code 99 shows the free text
    }

    [Fact]
    public async Task The_house_model_block_prints_one_floor_row_a_line_per_surface_and_no_room_layout_row()
    {
        var model = new Reporting.Application.Models.AppraisalSummaryModel
        {
            BlockSection = new Reporting.Application.Models.Sections.BlockBookSection
            {
                Models = [new Reporting.Application.Models.Sections.BlockModelDetail
                {
                    Sequence = 1, ModelName = "Aria", RoomLayout = "ห้อง", Remark = "หมายเหตุแบบ",
                    Floors = [new Reporting.Application.Models.Sections.BuildingFloorRow { FromFloor = 1, ToFloor = 1, FloorType = "ปกติ", FloorStructure = "คอนกรีตเสริมเหล็ก", FloorSurface = "กระเบื้อง" },
                              new Reporting.Application.Models.Sections.BuildingFloorRow { FromFloor = 2, ToFloor = 3, FloorSurface = "ลามิเนต" }]
                }]
            }
        };

        var html = await new Reporting.Infrastructure.Rendering.ScribanTemplateRenderer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reporting.Infrastructure.Rendering.ScribanTemplateRenderer>.Instance)
            .RenderRawAsync("{{ include 'partials/book-funcs' }}{{ include 'partials/book-flow-block' }}", model, CancellationToken.None);

        html.Should().MatchRegex("<span class=\"v\">ชั้น 1 ปกติ พื้น คอนกรีตเสริมเหล็ก กระเบื้อง\\s+ชั้น 2 - 3 ลามิเนต</span>")
            .And.Contain("<span class=\"l\">หมายเหตุ</span><span class=\"c\">:</span><span class=\"v\">หมายเหตุแบบ</span>")
            .And.NotContain("พื้นห้องน้ำ").And.NotContain("<span class=\"l\">การแบ่งพื้นที่ใช้สอย</span>");
    }

    [Fact]
    public async Task The_project_land_and_a_condo_models_tower_are_decoded_for_the_subject_column()
    {
        var block = await LoadAsync("U");
        var land = block.Land!;

        (land.LandFill, land.RoadFrontage, land.RoadSurface, land.LandEntranceExit, land.PlotLocation, land.LandUse)
            .Should().Be(("ถมแล้ว", 45m, "ลาดยาง", "ทางสาธารณะ", "แปลงกลาง", "ที่อยู่อาศัย"));   // JSON arrays and bare codes alike

        var m = block.Models.Single();
        (m.BuildingStyle, m.TowerCondition, m.TowerBuildingAge, m.TowerBuildingForm)
            .Should().Be(("ดี", "ปานกลาง", 5, "Very Good"));
    }

    [Fact]
    public async Task A_model_is_named_by_its_trimmed_title_in_every_block_table_and_heading()
    {
        var model = new Reporting.Application.Models.AppraisalSummaryModel
        {
            BlockSection = new Reporting.Application.Models.Sections.BlockBookSection
            {
                Models =
                [
                    new Reporting.Application.Models.Sections.BlockModelDetail { Sequence = 1, ModelName = "Aria", ModelDescription = "   " },
                    new Reporting.Application.Models.Sections.BlockModelDetail { Sequence = 2, ModelName = " ", ModelDescription = "บ้านเดี่ยว" }
                ]
            }
        };
        var renderer = new Reporting.Infrastructure.Rendering.ScribanTemplateRenderer(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reporting.Infrastructure.Rendering.ScribanTemplateRenderer>.Instance);

        var html = await renderer.RenderRawAsync("{{ include 'partials/book-funcs' }}{{ include 'partials/book-flow-block' }}", model, CancellationToken.None);

        html.Should().Contain("<td>Aria</td>").And.Contain("<td>แบบที่ 2 (บ้านเดี่ยว)</td>")   // section 4 table and the section 5 table
            .And.Contain("<span>Aria</span>").And.Contain("<span>แบบที่ 2 (บ้านเดี่ยว)</span>")   // the model headings
            .And.NotContain("(   )").And.NotContain("( )");
    }

    [Fact]
    public async Task The_multi_model_analysis_remark_names_each_model_by_its_title()
    {
        var block = await LoadAsync("U", twoModels: true);

        block.Models.Select(m => m.Title).Should().Equal("1 Br.", "แบบที่ 2 (บ้านเดี่ยว)");
        block.AnalysisRemark.Should().Be("1 Br.: เหตุผลแรก\nแบบที่ 2 (บ้านเดี่ยว): เหตุผลสอง");   // book order, although the rows came back reversed
    }

    [Fact]
    public async Task A_single_remark_on_a_multi_model_book_is_prefixed_and_a_blank_one_is_skipped()
    {
        (await LoadAsync("U", twoModels: true, remarkTexts: [null, "เหตุผลเดียว"])).AnalysisRemark.Should().Be("แบบที่ 2 (บ้านเดี่ยว): เหตุผลเดียว");
        (await LoadAsync("U", twoModels: true, remarkTexts: ["   ", "เหตุผลสอง"])).AnalysisRemark.Should().Be("แบบที่ 2 (บ้านเดี่ยว): เหตุผลสอง");
        (await LoadAsync("U", twoModels: true, remarkTexts: ["  ", null])).AnalysisRemark.Should().BeNull();
    }

    [Fact]
    public async Task A_single_model_book_keeps_the_bare_remark()
        => (await LoadAsync("U", remarkTexts: ["  เหตุผล  "])).AnalysisRemark.Should().Be("เหตุผล");
}
