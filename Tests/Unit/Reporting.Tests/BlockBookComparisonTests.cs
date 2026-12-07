using System.Data;
using FluentAssertions;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers;
using Reporting.Application.Providers.Sections;
using Reporting.Tests.Infrastructure;

namespace Reporting.Tests;

/// <summary>A block appraisal is priced per model: the company letter's GPS / approaches come from the project and its models, and section 7 prints one comparison table set per model.</summary>
public class BlockBookComparisonTests
{
    // ── Letter: GPS + วิธีการประเมินมูลค่า ───────────────────────────────────────────

    [Fact]
    public void The_letter_lists_each_selected_approach_once_however_many_models_use_it()
    {
        var model = new AppraisalSummaryModel();
        string?[] types = [.. Enumerable.Repeat("Market", 9), "Cost"];

        BlockLetterFacts.Apply(model, 13.789799m, 100.511956m, types);

        model.Gps.Should().Be("N 13.789799 E 100.511956");
        model.PriceMethod.Should().Be("วิธีเปรียบเทียบราคาตลาด, วิธีคิดจากต้นทุน");
        model.ApproachMethodsText.Should().Be("วิธีเปรียบเทียบราคาตลาด (Market Approach) และวิธีคิดจากต้นทุน (Cost Approach)");
    }

    [Fact]
    public void A_project_with_no_coordinates_or_selected_approach_leaves_the_rows_empty_and_a_value_already_there_wins()
    {
        var empty = new AppraisalSummaryModel();
        BlockLetterFacts.Apply(empty, null, 100m, []);
        empty.Gps.Should().BeNull();
        empty.PriceMethod.Should().BeNull();
        empty.ApproachMethodsText.Should().BeNull();

        var filled = new AppraisalSummaryModel { Gps = "N 1.000000 E 2.000000", PriceMethod = "วิธีพิจารณาจากรายได้" };
        BlockLetterFacts.Apply(filled, 13m, 100m, ["Market"]);
        filled.Gps.Should().Be("N 1.000000 E 2.000000");
        filled.PriceMethod.Should().Be("วิธีพิจารณาจากรายได้");
    }

    // ── Section 7: the subject column of a model ──────────────────────────────────

    private static readonly BlockProjectDetail Project = new() { ProjectName = "วันเวลา", Facilities = "Pool", UnitForSaleCount = 1414 };

    private static readonly BlockLandDetail Land = new()
    {
        LandFill = "ถมแล้ว", RoadFrontage = 45m, RoadSurface = "คอนกรีต", LandEntranceExit = "ทางสาธารณะ", PlotLocation = "แปลงกลาง", LandUse = "ที่อยู่อาศัย"
    };

    private static readonly BlockModelDetail House = new()
    {
        ModelName = " Aria ", BuildingAge = 1, StandardUsableArea = 165m, StandardLandArea = 55m, NumberOfFloors = 2m, BuildingStyle = "ดี"
    };

    [Fact]
    public void A_house_model_reads_its_own_figures_and_the_project_and_the_project_land_for_the_rest()
    {
        var v = ComparisonSubject.ModelValues(Land, Project, isCondo: false, House);

        v["01"].Should().Be("ที่ดินพร้อมสิ่งปลูกสร้าง");
        v["02"].Should().Be("55.00 ตารางวา");
        v["09"].Should().Be("Aria");                     // the design name only: never "Aria (description)"
        ComparisonSubject.ModelValues(Land, Project, isCondo: false, new BlockModelDetail { Sequence = 3, ModelName = " ", ModelDescription = "บ้านเดี่ยว" })["09"]
            .Should().Be("แบบที่ 3");
        v["13"].Should().Be("1");
        v["14"].Should().Be("165.00");
        v["54"].Should().Be("ดี");                       // BuildingStyleType
        v["18"].Should().Be("วันเวลา");                  // project-level: every model of the project
        v["32"].Should().Be("Pool");
        (v["03"], v["05"], v["26"], v["27"], v["29"], v["52"]).Should()
            .Be(("ถมแล้ว", "45", "คอนกรีต", "ทางสาธารณะ", "ที่อยู่อาศัย", "แปลงกลาง"));
        v.Should().NotContainKeys("17", "40", "42", "50");   // codes the normal path does not fill stay out (block-only candidates)
        v["11"].Should().BeNull();                       // no source on a house model: prints "-"
    }

    [Fact]
    public void A_condo_model_reads_its_own_tower_first_and_has_no_land_area()
    {
        var model = new BlockModelDetail
        {
            ModelName = "1 Br.", StandardUsableArea = 46.8m, RoomLayout = "1 Bedroom", BuildingAge = 9,
            TowerCondition = "ปานกลาง", TowerBuildingAge = 5, TowerBuildingForm = "ดีมาก", TowerRoadSurface = "ลาดยาง"
        };

        var v = ComparisonSubject.ModelValues(Land, Project, isCondo: true, model);

        v["01"].Should().Be("ห้องชุด");
        v.Should().NotContainKey("02");
        v["11"].Should().Be("ปานกลาง");
        v["13"].Should().Be("5");                        // the tower's age wins over the model's own
        v["54"].Should().Be("ดีมาก");                    // the tower's building form
        v["26"].Should().Be("ลาดยาง");                   // the tower's road surface before the project land's
        v["14"].Should().Be("46.80");
        v["18"].Should().Be("วันเวลา");

        // a model with no tower falls back to the project, and a project with no land leaves the land factors out
        var bare = ComparisonSubject.ModelValues(null, Project, isCondo: true, new BlockModelDetail { ModelName = "PH" });
        bare["26"].Should().BeNull();
        bare["52"].Should().BeNull();
    }

    // ── Section 7: one section per model, numbered like the model's own grid ──────────

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var t = new DataTable();
        foreach (var (name, type) in columns) t.Columns.Add(name, type);
        return t;
    }

    [Fact]
    public async Task Each_model_gets_its_own_section_and_its_comparables_are_numbered_from_1_in_its_own_grid_order()
    {
        Guid modelA = Guid.NewGuid(), modelB = Guid.NewGuid(), noGrid = Guid.NewGuid();
        Guid methodA = Guid.NewGuid(), methodB = Guid.NewGuid();
        Guid c1 = Guid.NewGuid(), c2 = Guid.NewGuid(), c3 = Guid.NewGuid();

        // 1. the models' printed methods (PricingSubAnalysisLoader.LoadModelMethodsAsync)
        var methods = Table(("PropertyGroupId", typeof(Guid)), ("ApproachId", typeof(Guid)), ("ApproachType", typeof(string)), ("ApproachSelected", typeof(bool)),
            ("PricingMethodId", typeof(Guid)), ("MethodType", typeof(string)), ("MethodValue", typeof(decimal)), ("MethodSelected", typeof(bool)));
        methods.Rows.Add(modelA, Guid.NewGuid(), "Market", true, methodA, "WQS", 100m, true);
        methods.Rows.Add(modelB, Guid.NewGuid(), "Market", true, methodB, "WQS", 200m, true);
        // 2. the comparables each method links: model A grid = [c1, c2], model B grid = [c3, c2]
        var links = Table(("AnchorId", typeof(Guid)), ("MethodId", typeof(Guid)), ("MarketComparableId", typeof(Guid)), ("DisplaySequence", typeof(int)));
        links.Rows.Add(modelA, methodA, c1, 1); links.Rows.Add(modelA, methodA, c2, 2);
        links.Rows.Add(modelB, methodB, c3, 1); links.Rows.Add(modelB, methodB, c2, 2);
        // 3. the factors the WQS methods score
        var factors = Table(("MethodId", typeof(Guid)), ("FactorCode", typeof(string)), ("Label", typeof(string)), ("Seq", typeof(int)));
        factors.Rows.Add(methodA, "14", "พื้นที่ใช้สอย", 1); factors.Rows.Add(methodB, "14", "พื้นที่ใช้สอย", 1);
        // 4. the comparables
        var comparables = Table(("Id", typeof(Guid)), ("PropertyType", typeof(string)), ("OfferPrice", typeof(decimal)));
        comparables.Rows.Add(c1, "U", 1000m); comparables.Rows.Add(c2, "U", 2000m); comparables.Rows.Add(c3, "U", 3000m);
        // 5-7. factor values, parameter labels, photos: none
        var factorData = Table(("FactorId", typeof(Guid)), ("FactorCode", typeof(string)), ("FactorLabel", typeof(string)), ("DataType", typeof(string)),
            ("ParameterGroup", typeof(string)), ("MarketComparableId", typeof(Guid)), ("Value", typeof(string)));
        var parameters = Table(("Group", typeof(string)), ("Code", typeof(string)), ("Description", typeof(string)));
        var photos = Table(("MarketComparableId", typeof(Guid)), ("FilePath", typeof(string)));

        var f = new FakeSqlConnectionFactory();
        foreach (var t in new[] { methods, links, factors, comparables, factorData, parameters, photos }) f.EnqueueResult(t);

        var sections = await ComparisonSectionLoader.LoadForModelsAsync(
            f.GetOpenConnection(), [(modelA, "Monaco"), (noGrid, "Rio"), (modelB, "Riviera")], d => d,
            i => new Dictionary<string, string?> { ["14"] = $"subject {i}" }, CancellationToken.None);

        sections.Select(s => s.ModelName).Should().Equal("Monaco", "Riviera");   // "Rio" has no grid: no section
        sections[0].Tables.Single().ComparableHeaders.Should().Equal("ข้อมูล 1", "ข้อมูล 2");
        sections[1].Tables.Single().ComparableHeaders.Should().Equal("ข้อมูล 1", "ข้อมูล 2");
        sections[0].Tables.Single().FsdRows.Single(r => r.FactorCode == "14").SubjectValues.Should().Equal("subject 1");
        sections[1].Tables.Single().FsdRows.Single(r => r.FactorCode == "14").SubjectValues.Should().Equal("subject 3");   // the model's position in the book
        // model B's grid starts with c3 (3,000), then c2 (2,000): its table follows that order, not model A's
        sections[1].Tables.Single().FsdRows.Single(r => r.FactorName == "ราคาเสนอขาย").Values.Should().Equal("3,000", "2,000");
        sections[0].Tables.Single().FsdRows.Single(r => r.FactorName == "ราคาเสนอขาย").Values.Should().Equal("1,000", "2,000");
    }

    [Fact]
    public async Task A_project_whose_models_have_no_printed_grid_has_no_comparison_section()
    {
        var f = new FakeSqlConnectionFactory();
        f.EnqueueResult(Table(("PropertyGroupId", typeof(Guid))));
        (await ComparisonSectionLoader.LoadForModelsAsync(f.GetOpenConnection(), [(Guid.NewGuid(), "Monaco")], d => d, null, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public void The_section_7_heading_names_a_model_like_section_4_and_falls_back_to_its_position()
    {
        new BlockModelDetail { Sequence = 2, ModelName = " Aria ", ModelDescription = "บ้านเดี่ยว 2 ชั้น" }.Title.Should().Be("Aria (บ้านเดี่ยว 2 ชั้น)");
        new BlockModelDetail { Sequence = 3, ModelName = "Casa" }.Title.Should().Be("Casa");
        new BlockModelDetail { Sequence = 4, ModelName = "  " }.Title.Should().Be("แบบที่ 4");
    }

    [Fact]
    public async Task The_letter_reads_only_the_selected_approaches_from_the_db_the_coordinates_come_from_the_loaded_project()
    {
        var types = Table(("ApproachType", typeof(string)));
        types.Rows.Add("Market"); types.Rows.Add("Cost");
        var f = new FakeSqlConnectionFactory();
        f.EnqueueResult(types);

        (await BlockLetterFacts.LoadApproachTypesAsync(f.GetOpenConnection(), Guid.NewGuid(), CancellationToken.None)).Should().Equal("Market", "Cost");
        // only the analysis the book prices from: the newest one per model
        f.Commands.Should().ContainSingle().Which.Should().Contain("SELECT TOP 1 pa.Id").And.Contain("ORDER BY pa.CreatedAt DESC, pa.Id");
    }
}
