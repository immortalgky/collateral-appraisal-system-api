using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>
/// The short form (ฉบับย่อ) of the appraisal book: sections 2-4 are swapped part by part for checkbox pages where a short partial exists,
/// and every other part (and the whole full-format book) prints exactly as before.
/// </summary>
public class BookShortFormTests
{
    private const string Flow = "{{ include 'partials/book-flow-main' }}";

    private static Task<string> RenderAsync(string template, AppraisalSummaryModel model) =>
        new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance).RenderRawAsync(template, model, CancellationToken.None);

    private static AppraisalSummaryModel Short(AppraisalSummaryModel m) => BookShortFormFixtures.Short(m);

    /// <summary>A short-form row: the label, then the value as one dotted line. Option groups print only what was selected, so this is also how a ticked option reads.</summary>
    private static string Row(string label, string value) => $"<div class=\"l\">{label}</div><div class=\"v\"><span class=\"f\"><span class=\"fill grow\">{value}</span></span></div>";

    /// <summary>The row that prints an empty dotted line (a blank value).</summary>
    private static string Blank(string label) => Row(label, "&nbsp;");

    // ── Land + building ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Short_land_building_book_prints_checkbox_pages_for_sections_2_to_4_under_the_same_headings()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));

        // the numbered headings and parts are the book's own; the sub-headings are grey bars, not 2.1 / 3.1 / 4.1
        string[] headings = ["<span>2.</span><span>ทำเลที่ตั้งทรัพย์สิน</span>", "<span>3.</span><span>เอกสารสิทธิ์</span>", "<span>4.</span><span>ทรัพย์สินที่ประเมินมูลค่า</span>", "<span>5.</span><span>การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า</span>"];
        headings.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        html.Should().Contain("<!-- PART: body s2 -->").And.Contain("<!-- PART: body s3 -->").And.Contain("<!-- PART: body s4 -->")
            .And.Contain("<div class=\"bar\">ที่ตั้งทรัพย์สินที่ประเมิน</div>").And.Contain("<div class=\"bar\">รายละเอียดเอกสารสิทธิ์ที่ดิน</div>").And.Contain("<div class=\"bar\">รายละเอียดที่ดิน</div>")
            .And.NotContain("<span>2.1</span>").And.NotContain("<span>3.1</span>").And.NotContain("<span>4.1</span>");
    }

    [Fact]
    public async Task A_group_prints_only_the_options_that_were_selected_as_one_value_with_no_boxes()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));

        html.Should().Contain(Row("ทรัพย์สินอยู่ในพื้นที่", "Location 02"))
            // a multi-select joins every stored code; 99 carries its stored other text
            .And.Contain(Row("การเดินทาง", "Transportation 01, Transportation 02")).And.Contain("อื่นๆ ย่านจำลอง")
            // the title-check result is one row across the lands
            .And.Contain(Row("ผลการตรวจสอบเอกสารสิทธิ์", "DocumentValidation 01"))
            // the options nobody selected are not printed, and there is no box markup at all
            .And.NotContain(">Location 01").And.NotContain(">Location 03").And.NotContain("Transportation 03")
            .And.NotContain("class=\"bx").And.NotContain("class=\"og\"");
    }

    [Fact]
    public async Task Yes_no_answers_print_only_the_chosen_label_and_an_empty_line_when_never_answered()
    {
        var answered = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));
        var unanswered = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(flood: null)));
        var yes = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(flood: true)));

        answered.Should().Contain(Row("ปัญหาน้ำท่วมขัง", "ไม่มี"));
        unanswered.Should().Contain(Blank("ปัญหาน้ำท่วมขัง"));
        yes.Should().Contain(Row("ปัญหาน้ำท่วมขัง", "มี"));
    }

    [Fact]
    public async Task A_selected_value_row_is_a_blank_for_the_outline_only_when_nothing_was_selected()
    {
        var unanswered = Short(BookShortFormFixtures.LandBuildingBook(flood: null)); unanswered.EmitPartKeys = true;
        var answered = Short(BookShortFormFixtures.LandBuildingBook()); answered.EmitPartKeys = true;
        var keyed = await RenderAsync(Flow, unanswered);

        keyed.Should().Contain("<!-- BLANK: ปัญหาน้ำท่วมขัง -->").And.NotContain("<!-- BLANK: ทรัพย์สินอยู่ในพื้นที่ -->");
        (await RenderAsync(Flow, answered)).Should().NotContain("<!-- BLANK: ปัญหาน้ำท่วมขัง -->");
    }

    [Fact]
    public async Task A_follow_up_row_is_not_printed_unless_the_answer_it_depends_on_is_yes()
    {
        var no = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(pollution: false)));
        var unanswered = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(pollution: null)));
        var yes = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(pollution: true)));

        // a pollution type is stored in every case: the parent answer wins
        no.Should().NotContain("ประเภทมลพิษ").And.Contain(Row("ปัญหาด้านมลพิษ", "ไม่มี"));
        unanswered.Should().NotContain("ประเภทมลพิษ");
        yes.Should().Contain(Row("ประเภทมลพิษ", "Pollution 02"));

        // the market-demand level and its text follow the same rule
        var m = BookShortFormFixtures.LandBuildingMachineBook();
        (await RenderAsync(Flow, Short(m))).Should().Contain("ระดับความต้องการของตลาด").And.Contain("สภาพความต้องการของตลาด");
        var off = BookShortFormFixtures.LandBuildingMachineBook();
        off.MachineSection = new MachineSection { MarketDemandAvailable = false, MarketDemand = "ไม่มีตลาด", MarketDemandLevel = StoredChoice.Of("02"), Machines = [] };
        (await RenderAsync(Flow, Short(off))).Should().Contain(Row("ความต้องการของตลาด", "ไม่มี")).And.NotContain("ระดับความต้องการของตลาด").And.NotContain("สภาพความต้องการของตลาด");
    }

    [Fact]
    public async Task A_flood_remark_follows_the_chosen_label_only_when_one_is_stored()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(flood: true, floodRemark: "ท่วมช่วงฝนตกหนัก")));
        var plain = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook(flood: true)));

        html.Should().Contain(Row("ปัญหาน้ำท่วมขัง", "มี — ท่วมช่วงฝนตกหนัก"));
        plain.Should().Contain(Row("ปัญหาน้ำท่วมขัง", "มี"));
    }

    [Fact]
    public async Task The_land_prints_four_boundary_rows_the_title_table_with_its_total_and_the_building_table()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));

        foreach (var dir in new[] { "ทิศเหนือ", "ทิศใต้", "ทิศตะวันออก", "ทิศตะวันตก" })
            html.Should().Contain($"<div class=\"l\">{dir}</div>");
        html.Should().Contain("<span class=\"fill\" style=\"min-width:16mm\">32.00</span>").And.Contain("ที่ดินเอกชน")
            .And.Contain("เนื้อที่รวมตามเอกสารสิทธิ์").And.Contain("หรือ 212.5 ตารางวา").And.Contain("รวมราคาประเมินราชการที่ดิน").And.Contain("3,825,000")
            .And.Contain("รวมสิ่งปลูกสร้าง ทรัพย์สินที่ประเมินมูลค่า").And.Contain("88/17");
    }

    [Fact]
    public async Task The_building_block_prints_width_and_length_apart_each_floor_and_the_selected_options_of_its_groups()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));

        html.Should().Contain("<span class=\"fl\">กว้าง</span><span class=\"fill\" style=\"min-width:16mm\">12.50</span>").And.Contain("<span class=\"fl\">ยาว</span><span class=\"fill\" style=\"min-width:16mm\">9.00</span>")
            .And.Contain("<div class=\"subhd\">ชั้น 1</div>").And.Contain(Row("ประเภทชั้น", "FloorType 01")).And.Contain(Row("วัสดุปูผิวพื้น", "FloorSurface 02"))
            .And.Contain(Row("สภาพอาคาร", "BuildingCondition 02")).And.Contain(Row("ประตู", "Door 01, Door 03")).And.NotContain("Door 02");
    }

    [Fact]
    public async Task Every_row_keeps_its_label_on_the_left_and_a_long_list_is_one_wrapping_value()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingBook()));

        html.Should().Contain("<div class=\"row \"><div class=\"l\">ผังเมือง (ประเภท)</div><div class=\"v\"><span class=\"f\"><span class=\"fill grow\">")
            .And.NotContain("row w");
    }

    [Fact]
    public async Task Several_lands_each_get_a_heading_and_the_deed_check_prints_every_result_found()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.TwoLandBook()));

        html.Should().Contain("<div class=\"vkh\"><span class=\"u\">ที่ดินรายการที่ 1</span>").And.Contain("<div class=\"vkh\"><span class=\"u\">ที่ดินรายการที่ 2</span>")
            .And.Contain("พิกัด ที่ดินรายการที่ 2")
            .And.Contain(Row("ผลการตรวจสอบเอกสารสิทธิ์", "DocumentValidation 01, DocumentValidation 02"));
    }

    // ── Condo ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Short_condo_book_prints_the_condo_pages_as_selected_values()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.CondoBook()));

        html.Should().Contain("<span>3.</span><span>หนังสือกรรมสิทธิ์ห้องชุด</span>")
            .And.Contain("<div class=\"bar\">รายละเอียดหนังสือกรรมสิทธิ์ห้องชุด</div>").And.Contain("<div class=\"bar\">อาคารชุด</div>").And.Contain("<div class=\"vkh\"><span class=\"u\">ห้องชุดที่ประเมิน</span></div>")
            .And.Contain(Row("ผลการตรวจสอบ", "DocumentValidation 02"))
            .And.Contain(Row("สิ่งอำนวยความสะดวก", "Facilities 01, Facilities 03"))
            .And.Contain("อื่นๆ หินขัดจำลอง").And.NotContain("Facilities 02")
            .And.Contain("1205").And.Contain("1,709,400").And.Contain("ซันไรส์ เรสซิเดนซ์")
            .And.NotContain("<span>2.1</span>").And.NotContain("<span>4.1</span>");
    }

    // ── Part by part ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_mixed_land_building_and_machine_book_prints_the_machinery_as_short_pages_after_the_buildings()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingMachineBook()));

        html.Should().Contain("<div class=\"bar\">รายละเอียดที่ดิน</div>").And.Contain("<div class=\"l\">สถานที่ตั้งเครื่องจักร</div>")
            .And.Contain("<div class=\"bar\">ลักษณะทั่วไปของเครื่องจักร</div>").And.Contain("<div class=\"bar\">รายละเอียดเครื่องจักรรายรายการ</div>")
            .And.Contain("เครื่องฉีด 160 ตัน").And.Contain("<div class=\"l\">ผู้ถือกรรมสิทธิ์</div>")
            // unnumbered like the other short pages, and no serial-number row
            .And.NotContain("<span>4.1</span>").And.NotContain("<span>4.n</span>").And.NotContain("หมายเลขเครื่อง");
        html.IndexOf("รายละเอียดที่ดิน", StringComparison.Ordinal).Should().BeLessThan(html.IndexOf("ลักษณะทั่วไปของเครื่องจักร", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_machines_condition_of_use_prints_only_the_stored_option()
    {
        var m = BookShortFormFixtures.LandBuildingMachineBook();
        var html = await RenderAsync(Flow, Short(m));
        m.MachineSection!.Machines[0].ShortRows["ConditionUse"].Items.Select(i => (i.Code, i.On)).Should().Equal(("01", false), ("02", true), ("03", false), ("99", false));
        html.Should().Contain(Row("สภาพการใช้งาน", "ConditionUse 02")).And.NotContain("ConditionUse 01").And.NotContain("ConditionUse 03");
    }

    [Fact]
    public async Task The_market_demand_level_prints_the_stored_level_and_its_text_a_labelled_row()
    {
        var html = await RenderAsync(Flow, Short(BookShortFormFixtures.LandBuildingMachineBook()));
        html.Should().Contain(Row("ระดับความต้องการของตลาด", "ปานกลาง"))
            .And.Contain("<div class=\"l\">สภาพความต้องการของตลาด</div><div class=\"v\"><div class=\"tx\">เป็นเครื่องจักรมาตรฐาน</div>");

        // 99 prints its stored text; a level nobody stored is an empty line
        var other = BookShortFormFixtures.LandBuildingMachineBook();
        other.MachineSection = new MachineSection { MarketDemandAvailable = true, MarketDemandLevel = StoredChoice.Of("99", "ขึ้นกับฤดูกาล"), Machines = [] };
        (await RenderAsync(Flow, Short(other))).Should().Contain(Row("ระดับความต้องการของตลาด", "อื่นๆ ขึ้นกับฤดูกาล"));
        var none = BookShortFormFixtures.LandBuildingMachineBook();
        none.MachineSection = new MachineSection { MarketDemandAvailable = true, Machines = [] };
        (await RenderAsync(Flow, Short(none))).Should().Contain(Blank("ระดับความต้องการของตลาด"));
    }

    [Fact]
    public async Task A_machine_only_book_prints_its_location_and_machinery_as_short_pages_numbered_as_the_full_book()
    {
        AppraisalSummaryModel Machine(string? format) => new()
        {
            BodyType = "machine", BookFormat = format,
            MachineSection = new MachineSection { MachineLocation = "เลขที่ 1", MarketDemandAvailable = true, Machines = [new MachineRow { Sequence = 1, Quantity = 1, MachineName = "เครื่องฉีด 160 ตัน", Choices = new Dictionary<string, StoredChoice> { ["ConditionUse"] = StoredChoice.Of("01") } }] }
        };
        var full = await RenderAsync(Flow, Machine(null));
        var html = await RenderAsync(Flow, Short(Machine(null)));

        html.Should().NotBe(full).And.Contain("<div class=\"bar\">ที่ตั้งทรัพย์สินที่ประเมิน</div>").And.Contain("<div class=\"bar\">รายละเอียดเครื่องจักรรายรายการ</div>")
            .And.Contain(Row("สภาพการใช้งาน", "ConditionUse 01"))
            // market demand: only the stored answer
            .And.Contain(Row("ความต้องการของตลาด", "มี"))
            // no title-document section: the numbers close up as in the full book (2 location, 3 properties)
            .And.Contain("<span>2.</span><span>ทำเลที่ตั้งทรัพย์สิน</span>").And.Contain("<span>3.</span><span>ทรัพย์สินที่ประเมินมูลค่า</span>").And.NotContain("เอกสารสิทธิ์");
        full.Should().NotContain("class=\"sf\"");
    }

    // ── Leases ────────────────────────────────────────────────────────────────────────

    private static LeaseAgreementBlock Lease(string no, string registered = "จดทะเบียน") => new()
    {
        LessorName = "บริษัท ให้เช่า จำกัด", LesseeName = "บริษัท เช่า จำกัด", ContractNo = no, LeaseRentFee = 1200000m, RentAdjust = 5m, GrowthText = "ทุก 3 ปี",
        RegistrationText = registered, PledgeableText = "ไม่ได้", LeaseStartDate = new DateTime(2017, 1, 1), LeaseEndDate = new DateTime(2046, 12, 31)
    };

    private static AppraisalSummaryModel LeaseBook(params LeaseAgreementBlock[] leases)
    {
        var m = BookShortFormFixtures.LandBuildingBook();
        m.GroupPropertyTypes = new Dictionary<int, IReadOnlyList<string>> { [1] = ["LSL"] };
        m.LeaseholdSections = [new LeaseholdSection { GroupNumber = 1, Leases = leases }];
        return m;
    }

    [Fact]
    public async Task A_book_with_a_lease_prints_the_short_pages_and_a_lease_sheet_at_the_end_of_section_4()
    {
        var html = await RenderAsync(Flow, Short(LeaseBook(Lease("LS-1"))));

        html.Should().Contain("class=\"sf\"").And.Contain("<div class=\"bar\">สัญญาเช่า</div>").And.Contain("LS-1").And.Contain("1,200,000.00")
            // one agreement: no "สัญญาเช่าที่ N" heading; registration and pledge print the stored answer only
            .And.NotContain("สัญญาเช่าที่ 1")
            .And.Contain(Row("การจดทะเบียนการเช่า", "จดทะเบียน")).And.Contain(Row("นำสิทธิการเช่าเป็นหลักประกัน", "ไม่ได้"))
            .And.NotContain("<span>4.2</span>");
        html.IndexOf("<div class=\"bar\">สัญญาเช่า</div>", StringComparison.Ordinal).Should().BeGreaterThan(html.IndexOf("อาคารสิ่งปลูกสร้าง", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Several_agreements_repeat_as_blocks_and_the_full_book_keeps_its_numbered_lease_section()
    {
        var html = await RenderAsync(Flow, Short(LeaseBook(Lease("LS-1"), Lease("LS-2", "ไม่จดทะเบียน"))));
        var full = await RenderAsync(Flow, LeaseBook(Lease("LS-1")));

        html.Should().Contain("สัญญาเช่าที่ 1").And.Contain("สัญญาเช่าที่ 2").And.Contain("LS-2").And.Contain(Row("การจดทะเบียนการเช่า", "ไม่จดทะเบียน"));
        full.Should().NotContain("class=\"sf\"").And.Contain("<span>สัญญาเช่า</span>");
    }

    [Fact]
    public async Task A_leasehold_condo_book_prints_the_condo_short_pages_with_no_lease_sheet()
    {
        var m = BookShortFormFixtures.CondoBook();
        m.GroupPropertyTypes = new Dictionary<int, IReadOnlyList<string>> { [1] = ["LSU"] };
        m.LeaseholdSections = [new LeaseholdSection { GroupNumber = 1, Leases = [Lease("LS-1")] }];
        var html = await RenderAsync(Flow, Short(m));

        html.Should().Contain("<div class=\"bar\">อาคารชุด</div>").And.NotContain("<div class=\"bar\">สัญญาเช่า</div>");
    }

    [Fact]
    public async Task A_mixed_land_building_and_condo_book_swaps_the_condo_sections_too_and_appends_the_condo_location_without_a_second_map()
    {
        var m = BookShortFormFixtures.LandBuildingBook();
        m.CondoSection = BookShortFormFixtures.Condo();
        var html = await RenderAsync(Flow, Short(m));

        html.Should().Contain("<div class=\"bar\">รายละเอียดเอกสารสิทธิ์ที่ดิน</div>").And.Contain("<div class=\"bar\">หนังสือกรรมสิทธิ์ห้องชุด</div>").And.Contain("<div class=\"bar\">อาคารชุด</div>")
            // the added condo location is a bar named after the condominium, then the condo rows
            .And.Contain("<div class=\"bar\">ที่ตั้งอาคารชุด · ซันไรส์ เรสซิเดนซ์</div>").And.Contain("<div class=\"l\">ตำแหน่งห้องชุด</div>")
            .And.NotContain("<span>2.6</span>");
    }

    // ── The full format never changes ─────────────────────────────────────────────────

    public static TheoryData<string> Books => new() { "lb", "condo", "lbm" };

    private static AppraisalSummaryModel Book(string name, string? format) => name switch
    {
        "lb" => BookShortFormFixtures.LandBuildingBook(format),
        "condo" => BookShortFormFixtures.CondoBook(format),
        _ => BookShortFormFixtures.LandBuildingMachineBook(format),
    };

    [Theory]
    [MemberData(nameof(Books))]
    public async Task A_book_in_the_full_format_renders_exactly_as_one_with_no_format_and_prints_no_short_markup(string name)
    {
        var unset = await RenderAsync(Flow, Book(name, null));
        var full = await RenderAsync(Flow, Book(name, "full"));

        full.Should().Be(unset);
        unset.Should().NotContain("class=\"sf\"");
    }

    [Fact]
    public async Task The_short_stylesheet_is_added_to_the_page_only_for_a_short_book()
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));
        var full = await RenderAsync(page, BookShortFormFixtures.LandBuildingBook("full"));
        var unset = await RenderAsync(page, BookShortFormFixtures.LandBuildingBook());
        var shortBook = await RenderAsync(page, Short(BookShortFormFixtures.LandBuildingBook()));

        full.Should().Be(unset).And.NotContain(".sf ");
        shortBook.Should().Contain(".sf .bar {").And.NotContain(".sf .bx");
    }
}
